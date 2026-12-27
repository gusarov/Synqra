using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Synqra.BinarySerializer;
using Synqra.AppendStorage;
using Synqra.BlobStorage;

namespace Synqra.AppendStorage.BlobStorage;

/// <summary>
/// SBX records in a blob storage. Every record starts with the SBX data header (<see cref="SbxFrames"/>), so a later build reads
/// it at the schema versions it was written with, never at its own latest. Told to keep schema records, it has the blob
/// storage keep this build's once, as its metadata (<see cref="BlobStorageMetadataExtensions.ClaimSchemaSlotAsync"/>),
/// and a record is a pointer frame (one byte of header); the schema record of a slot is read when the first record pointing at
/// it is. Otherwise a record carries the versions of the types it uses inline. The blob storages
/// stay bytes and keys, and a metadata key is never read as a record. A record this build cannot read fails with
/// <see cref="SbxDeserializationException"/>: it is never skipped, and what it means is the host's to decide.
/// <para>
/// A store written before the data header is upgraded when it is first opened (the metadata record ".upgrade/1" says it was):
/// every record is stamped, in place, with the slot of this build's schemas. That is right only while this build's models are
/// the ones the records were written with, so the build that brings the header must open each store before any model changes:
/// a hard upgrade. It needs a storage that overwrites a key; a cache that cannot is given a new store name instead. The
/// upgrade is one writer's at a time: it is done under the storage's metadata lock, which expires, so a writer that died is
/// waited out and its work carried on by the next.
/// </para>
/// </summary>
public class BlobAppendStorage<T, TKey> : IAppendStorage<T, TKey>, IClearableAppendStorage
	where T : class
	where TKey : notnull, IComparable<TKey>
{
	private const int InitialHeapBufferSize = 64 * 1024;

	private readonly IBlobStorage<TKey> _blobStorage;
	private readonly IJsonMirrorBlobStorage<TKey>? _jsonMirrorBlobStorage;
	private readonly ISbxSerializer _serializer;
	private readonly ISbxSerializer _deserializer;
	// Null for a serializer other than SbxSerializer: its records stay unframed, as they always were.
	private readonly SbxFrames? _frames;
	private protected SbxFrames? Frames => _frames;
	// Whether schema records are kept as the blob storage's metadata: records are then pointer frames.
	private readonly bool _keepsSchemaRecords;
	private readonly SemaphoreSlim _schemasGate = new SemaphoreSlim(1, 1);
	private uint? _slot;
	// Metadata keys exist for the two key shapes a blob storage files metadata under; a storage keyed otherwise holds only records.
	private readonly bool _holdsMetadata = typeof(TKey) == typeof(Guid) || typeof(TKey) == typeof(ValueTuple<Guid, Guid>);
	// ".upgrade/1": "done" once every record carries the data header, or "at {index} {length}" while record {index}, {length}
	// bytes long before its stamp, is being stamped.
	private const string UpgradePath = ".upgrade/1";
	private readonly SemaphoreSlim _upgradeGate = new SemaphoreSlim(1, 1);
	private bool _upgraded;
	private readonly Func<T, TKey> _getKeyFromItem;
	private readonly JsonSerializerOptions? _jsonMirrorOptions;
	private readonly ConcurrentDictionary<TKey, WeakReference> _attachedObjectsById = new();

	public BlobAppendStorage(
		  IBlobStorage<TKey> blobStorage
		, ISbxSerializerFactory serializerFactory
		, Func<T, TKey> getKeyFromItem
		, JsonSerializerOptions? jsonMirrorOptions = null
		, bool keepSchemaRecords = false
		)
	{
		_blobStorage = blobStorage;
		_jsonMirrorBlobStorage = blobStorage as IJsonMirrorBlobStorage<TKey>;
		_serializer = serializerFactory.CreateSerializer();
		_deserializer = serializerFactory.CreateSerializer();
		_keepsSchemaRecords = _serializer is SbxSerializer && keepSchemaRecords;
		_frames = _serializer is SbxSerializer ? new SbxFrames(serializerFactory, _keepsSchemaRecords ? ResolveSchemaAsync : null) : null;
		_getKeyFromItem = getKeyFromItem;
		_jsonMirrorOptions = jsonMirrorOptions;
	}

	public Task<string> TestAsync(string input) => Task.FromResult(input);

	public virtual async Task AppendAsync(T item, CancellationToken cancellationToken = default)
	{
		await PrepareAsync(cancellationToken);
		var key = _getKeyFromItem(item);
		var record = Serialize(item);
		if (_blobStorage.SupportsSyncOperations)
		{
			_blobStorage.WriteBlob(key, record);
		}
		else
		{
			await WriteBlobAsync(key, record, item, cancellationToken);
		}
		Attach(item);
	}

	public virtual async Task AppendBatchAsync(IEnumerable<T> items, CancellationToken cancellationToken = default)
	{
		foreach (var item in items)
		{
			await AppendAsync(item, cancellationToken);
		}
	}

	public async Task<T> GetAsync(TKey key, CancellationToken cancellationToken = default)
	{
		if (TryGetAttachedObject(key, out var attached))
		{
			return attached;
		}

		await UpgradeAsync(cancellationToken);
		var blob = await _blobStorage.ReadBlobAsync(key, cancellationToken);
		var item = await DeserializeAsync(key, blob, cancellationToken);
		Attach(key, item);
		return item;
	}

	// Keys and blobs come together: a cold browser log of 14k events opened in minutes when read one blob at a time.
	public async IAsyncEnumerable<T> GetAllAsync(TKey? from = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		var read = 0;
		var deserialized = 0;
		long deserializing = 0;
		await UpgradeAsync(cancellationToken);
		var (partition, after) = RangeOf(from);
		await foreach (var (key, blob) in _blobStorage.EnumerateBlobsAsync(partition, after, cancellationToken))
		{
			if (_holdsMetadata && _blobStorage.IsMetadataKey(key))
			{
				continue; // the storage's metadata (a schema record, the ".system" page), not a record
			}
			read++;
			if (TryGetAttachedObject(key, out var attached))
			{
				yield return attached;
			}
			else
			{
				var started = Stopwatch.GetTimestamp();
				var item = await DeserializeAsync(key, blob, cancellationToken);
				Attach(key, item);
				deserializing += Stopwatch.GetTimestamp() - started;
				deserialized++;
				yield return item;
			}
		}
		if (EmergencyLog.Default.IsStaging())
		{
			EmergencyLog.Default.Stage($"append storage {typeof(T).Name}: {read} read, {deserialized} deserialized in {Stopwatch.GetElapsedTime(0, deserializing).TotalMilliseconds:F0} ms");
		}
	}

	// A two-part from reads its first GUID's partition, after from when its second part is set; any other from is a cursor.
	private (Guid? Partition, TKey? After) RangeOf(TKey? from)
	{
		(Guid? Partition, TKey? After) range = (null, from);
		if (from is ValueTuple<Guid, Guid> pair && pair != default)
		{
			range = (pair.Item1, pair.Item2 == Guid.Empty ? default : from);
		}
		return range;
	}

	public Task FlushAsync(CancellationToken cancellationToken = default)
	{
		return Task.CompletedTask;
	}

	public async Task ClearAllAsync(CancellationToken cancellationToken = default)
	{
		if (_blobStorage is not IClearableBlobStorage clearable)
		{
			throw new NotSupportedException($"{_blobStorage.GetType().Name} does not support clearing — only implementations of IClearableBlobStorage do.");
		}
		await clearable.ClearAllAsync(cancellationToken);
		ForgetStored();
	}

	/// <summary>The store was emptied, here or by the blob store itself: nothing kept of what it held is served or pointed at again.</summary>
	protected void ForgetStored()
	{
		// The attached-objects cache would otherwise keep serving these same in-memory
		// instances back out of GetAllAsync/GetAsync even though the backing store is empty.
		_attachedObjectsById.Clear();
		_slot = null; // the schema records went with the log: the next write has this build's kept again
	}

	public void Dispose()
	{
		_blobStorage.Dispose();
	}

	public ValueTask DisposeAsync()
	{
		return _blobStorage.DisposeAsync();
	}

	/// <summary>
	/// SBX (<paramref name="sbxData"/>) is the value GetAsync/GetAllAsync read back — always
	/// written. When the underlying blob storage also implements
	/// <see cref="IJsonMirrorBlobStorage{TKey}"/> (currently only IndexedDb) and wants one,
	/// a JSON rendering of the same item is written into the SAME record alongside it — not
	/// a second store/key — purely for human inspection.
	/// </summary>
	private async Task WriteBlobAsync(TKey key, ReadOnlyMemory<byte> sbxData, T item, CancellationToken cancellationToken)
	{
		if (_jsonMirrorBlobStorage is { WantsJsonMirror: true })
		{
			var json = JsonSerializer.Serialize(item, item.GetType(), _jsonMirrorOptions);
			await _jsonMirrorBlobStorage.WriteBlobAsync(key, sbxData, json, cancellationToken);
		}
		else
		{
			await _blobStorage.WriteBlobAsync(key, sbxData, cancellationToken);
		}
	}

	private async ValueTask<T> DeserializeAsync(TKey key, byte[] blob, CancellationToken cancellationToken)
	{
		T item;
		if (_frames is not null)
		{
			item = await _frames.ReadAsync<T>(blob, key.ToString() ?? "?", cancellationToken);
		}
		else
		{
			_deserializer.Reset();
			int pos = 0;
			item = _deserializer.Deserialize<T>(blob, ref pos);
		}
		return item;
	}

	#region Upgrade

	/// <summary>Before a write: the store is upgraded if it has to be, and this build's schemas are registered.</summary>
	protected async Task PrepareAsync(CancellationToken cancellationToken)
	{
		await UpgradeAsync(cancellationToken);
		await RegisterSchemasAsync(cancellationToken);
	}

	/// <summary>
	/// Before the first read or write. A store whose ".upgrade/1" record says "done" is left alone. An empty one is marked done.
	/// One that holds records from before the data header has each stamped with this build's slot, in key order, then is marked
	/// done. Stamping is done under the storage's metadata lock: another writer's upgrade is waited for, and one whose writer
	/// died goes on from the record it was at. A storage that keeps no schema records has no slot to stamp with and no
	/// metadata at all: it is not upgraded, and a record from before the header fails when read.
	/// </summary>
	protected async Task UpgradeAsync(CancellationToken cancellationToken)
	{
		if (_frames is not null && _keepsSchemaRecords && !_upgraded)
		{
			await _upgradeGate.WaitAsync(cancellationToken);
			try
			{
				while (!_upgraded)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (await ReadUpgradeStateAsync(cancellationToken) == "done")
					{
						EmergencyLog.Default.Stage($"upgrade: the store is done already");
						_upgraded = true;
					}
					else
					{
						var keys = new List<TKey>();
						await foreach (var key in _blobStorage.EnumerateKeysAsync(cancellationToken: cancellationToken))
						{
							if (!_blobStorage.IsMetadataKey(key))
							{
								keys.Add(key);
							}
						}
						if (keys.Count == 0)
						{
							await using var hold = await _blobStorage.LockMetadataAsync(cancellationToken);
							if (await ReadUpgradeStateAsync(cancellationToken) != "done")
							{
								await MarkUpgradedAsync(cancellationToken);
								EmergencyLog.Default.Stage($"upgrade: the empty store is marked done");
							}
							else
							{
								EmergencyLog.Default.Stage($"upgrade: another writer marked the store done first");
							}
							_upgraded = true;
						}
						else
						{
							await RegisterSchemasAsync(cancellationToken); // before the lock: claiming a slot takes it too
							await using var hold = await _blobStorage.LockMetadataAsync(cancellationToken);
							var state = await ReadUpgradeStateAsync(cancellationToken); // as the last holder left it
							if (state != "done" && await StampRecordsAsync(keys, state, hold, cancellationToken))
							{
								await MarkUpgradedAsync(cancellationToken);
							}
						}
					}
				}
			}
			finally
			{
				_upgradeGate.Release();
			}
		}
	}

	async Task<string> ReadUpgradeStateAsync(CancellationToken cancellationToken)
		=> System.Text.Encoding.ASCII.GetString(await _blobStorage.ReadMetadataAsync(UpgradePath, cancellationToken) ?? []);

	// Stamps every record from the one the interrupted upgrade was at. That one is stamped already when it is longer than noted.
	// The hold is kept while stamping; false when it ran out first (this writer stalled): the store is looked at again.
	async Task<bool> StampRecordsAsync(List<TKey> keys, string state, BlobStorageMetadataLock<TKey> hold, CancellationToken cancellationToken)
	{
		var at = state.Split(' ') is ["at", var index, var length] ? (Index: int.Parse(index, System.Globalization.CultureInfo.InvariantCulture), Length: int.Parse(length, System.Globalization.CultureInfo.InvariantCulture)) : (Index: 0, Length: -1);
		var i = at.Index;
		while (hold.IsHeld && i < keys.Count)
		{
			await hold.KeepAsync(cancellationToken);
			var blob = await _blobStorage.ReadBlobAsync(keys[i], cancellationToken);
			var stamped = i == at.Index && at.Length >= 0 && blob.Length != at.Length
				|| _frames!.HasHeader(blob) // written with the header already, by an engine that leaves no upgrade mark (inline frames)
				;
			if (!stamped)
			{
				await _blobStorage.WriteMetadataAsync(UpgradePath, System.Text.Encoding.ASCII.GetBytes(FormattableString.Invariant($"at {i} {blob.Length}")), cancellationToken);
				await _blobStorage.WriteBlobAsync(keys[i], _frames!.StampPointer(blob, _slot!.Value), cancellationToken);
			}
			i++;
		}
		var finished = i == keys.Count;
		if (finished)
		{
			EmergencyLog.Default.LogWarning($"append storage {typeof(T).Name}: upgraded {keys.Count - at.Index} records written before the SBX data header; each now points at schema slot {_slot}.");
		}
		else
		{
			EmergencyLog.Default.LogWarning($"append storage {typeof(T).Name}: the metadata lock ran out at record {i} of {keys.Count}; the store is looked at again.");
		}
		return finished;
	}

	// Another writer sharing the store may mark it first; a storage that refuses the second write is read again.
	async Task MarkUpgradedAsync(CancellationToken cancellationToken)
	{
		Exception? refused = null;
		try
		{
			await _blobStorage.WriteMetadataAsync(UpgradePath, "done"u8.ToArray(), cancellationToken);
		}
		catch (Exception ex)
		{
			refused = ex;
		}
		if (refused is not null)
		{
			var held = System.Text.Encoding.ASCII.GetString(await _blobStorage.ReadMetadataAsync(UpgradePath, cancellationToken) ?? []);
			if (held != "done")
			{
				throw new InvalidOperationException($"The store could not be marked as upgraded ({UpgradePath} holds \"{held}\").", refused);
			}
			EmergencyLog.Default.LogInformation(refused, $"append storage {typeof(T).Name}: another writer marked the store as upgraded first.");
		}
	}

	#endregion

	#region Schema records

	/// <summary>
	/// Has the blob storage keep this build's schema record before its first record points at it. The storage answers with the
	/// slot: the one already holding the same record (every tab of one build, and every build with unchanged models, shares
	/// it), else the next free one.
	/// </summary>
	protected async Task RegisterSchemasAsync(CancellationToken cancellationToken)
	{
		if (_keepsSchemaRecords && _slot is null)
		{
			await _schemasGate.WaitAsync(cancellationToken);
			try
			{
				_slot ??= await _blobStorage.ClaimSchemaSlotAsync(_frames!.SchemaRecord, cancellationToken);
			}
			finally
			{
				_schemasGate.Release();
			}
		}
	}

	// The schema record a pointer frame names, asked for by the frames when its slot is first met.
	ValueTask<byte[]?> ResolveSchemaAsync(uint slot, CancellationToken cancellationToken)
		=> _blobStorage.ReadSchemaAsync(slot, cancellationToken);

	#endregion

	/// <summary>
	/// The item's record: what <see cref="GetAsync"/> and <see cref="GetAllAsync"/> read back. Register the schemas first
	/// (<see cref="RegisterSchemasAsync"/>).
	/// </summary>
	protected byte[] Serialize(T item)
	{
		return _frames is null ? SerializeUnframed(item)
			: _slot is { } slot ? _frames.WritePointerFrame(item, slot)
			: !_keepsSchemaRecords ? _frames.WriteInlineFrame(item)
			: throw new InvalidOperationException("The schemas are not registered yet: a pointer frame needs its slot.");
	}

	private byte[] SerializeUnframed(T item)
	{
		_serializer.Reset();
		var frame = _serializer.SerializeFrame(item, ArrayPool<byte>.Shared.Rent(InitialHeapBufferSize), ArrayPool<byte>.Shared);
		try
		{
			return frame.ToArray();
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(frame.Array!);
		}
	}

	/// <summary>The JSON rendering stored beside the SBX bytes, when the blob storage wants one; otherwise null.</summary>
	protected string? JsonMirrorOf(T item)
		=> _jsonMirrorBlobStorage is { WantsJsonMirror: true } ? JsonSerializer.Serialize(item, item.GetType(), _jsonMirrorOptions) : null;

	/// <summary>Keeps a written item for <see cref="GetAsync"/> and <see cref="GetAllAsync"/> to hand back without reading it again.</summary>
	protected void Attach(T item)
	{
		Attach(_getKeyFromItem(item), item);
	}

	private void Attach(TKey key, T item)
	{
		EventuallyMaintain();
		_attachedObjectsById[key] = new WeakReference(item);
	}

	private bool TryGetAttachedObject(TKey key, out T item)
	{
		EventuallyMaintain();
		if (_attachedObjectsById.TryGetValue(key, out var weakReference) && weakReference.Target is T attached)
		{
			item = attached;
			return true;
		}

		item = null!;
		return false;
	}

	private void EventuallyMaintain()
	{
		if (Random.Shared.Next(1024) == 0)
		{
			foreach (var deadKey in _attachedObjectsById.Where(x => !x.Value.IsAlive).Select(x => x.Key))
			{
				_attachedObjectsById.TryRemove(deadKey, out _);
			}
		}
	}
}
