using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Synqra;
using Synqra.BlobStorage;

namespace Synqra.BlobStorage.IndexedDb;

// One store of one Synqra stream when pinned. The IndexedDB database name carries the stream id and the store name, so a
// different user re-logging into the same browser reads/writes physically separate databases and never mixes with the
// previous user's acknowledged event copy. Which stream this instance serves is fixed at construction by an optional
// StreamPin (a security boundary, see StreamPin): a pin means single-tenant, physically isolated storage (database name
// {db}-{streamId:N}-{store}); no pin means the multitenant database {db}-{store} (every stream in it, told apart by
// Event.StreamId above this layer), exactly like the durable File/Mongo event stores. Instance-per-stream when pinned: to
// switch streams on re-login, dispose this (which closes its database) and create the next stream's storage.
//
// A store has its database to itself, so the database's version is the store's upgrade flag: the metadata record
// ".upgrade/N" is not kept as a record, it reads "done" once the version is above N, and writing "done" raises the version.
internal class IndexedDbBlobStorage<TKey> :
	  ITailAppendBlobStorage<TKey>
	, IJsonMirrorBlobStorage<TKey>
	, IClearableBlobStorage
	, IUniqueTagIndex
	, IPeerAppendBlobStorage
	, ISharedBlobStorage
	where TKey : notnull, IComparable<TKey>
{
	private readonly IndexedDbJsInterop _indexedDbInterop;
	private readonly string _storeName;
	private readonly Func<TKey, string> _getKeyFromItem;
	private readonly Func<string, TKey> _getKeyFromText;
	private readonly IndexedDbBlobStorageOptions _options;
	private readonly string _databaseName;
	// The stream a pinned instance serves is known at construction, so only opening the database is
	// deferred: the storage graph is built early (host start), but the first read/write happens once
	// the app is interactive. See InitializeAsync.
	private Task? _opening;

	// The database, opened by the first call. An open that failed is tried again by the next call: the script gives up on a
	// database another page holds for too long, and that must not leave this storage broken until the page is reloaded.
	private Task Opened
	{
		get
		{
			var opening = _opening;
			if (opening is null || opening.IsFaulted || opening.IsCanceled)
			{
				_opening = opening = AsyncInvoker.InvokeAsync(InitializeAsync());
			}
			return opening;
		}
	}

	// The path each metadata key was made from, kept until its record is written: it goes beside the blob as its JSON.
	private readonly System.Collections.Concurrent.ConcurrentDictionary<TKey, string> _metadataPaths = new();

	// What the page's script calls when another tab appended to this store.
	private readonly DotNetObjectReference<IndexedDbPeerAppendListener> _peerAppendListener;

	// What the page's script calls when another page asks to clear the database, and once this page has it again.
	private readonly DotNetObjectReference<IndexedDbSharedListener> _sharedListener;

	// This page let go for another page's clear: completes once it has the database again, true when it was cleared.
	private TaskCompletionSource<bool>? _yielded;

	/// <inheritdoc />
	public event Func<YieldRequest, Task>? YieldRequested;

	/// <inheritdoc />
	public event Action? PeerAppended;

	public bool WantsJsonMirror => _options.PopulateDebugJson;

	/// <inheritdoc />
	/// <remarks>The wait runs in the page's script, which the token does not reach; the safety check and the refill take it.</remarks>
	public async Task<ClearOutcome> ClearAloneAsync(ClearRequest request, CancellationToken cancellationToken = default)
	{
		await Opened;
		var outcome = ClearOutcome.Busy;
		var handle = await _indexedDbInterop.AcquireAloneAsync(_databaseName, _options.ObjectStoreName, (int)Math.Ceiling(request.Wait.TotalMilliseconds));
		if (handle is not null)
		{
			try
			{
				if (!await request.IsSafe(cancellationToken))
				{
					outcome = ClearOutcome.NotSafe;
				}
				else if (await _indexedDbInterop.ClearAloneAsync(_databaseName, _options.ObjectStoreName, _storeName, handle)) // false: given up on freeze
				{
					outcome = ClearOutcome.Cleared;
					await request.Refill(cancellationToken);
				}
			}
			finally
			{
				await _indexedDbInterop.ReleaseAloneAsync(_databaseName, handle);
			}
		}
		return outcome;
	}

	/// <summary>Another page asks to clear the database: every handler answers in turn. True when one declined.</summary>
	async Task<bool> AnswerYieldAsync()
	{
		var fresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var wasReset = Interlocked.CompareExchange(ref _yielded, fresh, null) ?? fresh; // asked again before it was back: one answer for both
		var request = new YieldRequest(wasReset.Task);
		var letsGo = false;
		try
		{
			foreach (var handler in YieldRequested?.GetInvocationList().Cast<Func<YieldRequest, Task>>() ?? [])
			{
				await handler(request);
			}
			letsGo = !request.IsDeclined;
		}
		finally
		{
			if (!letsGo) // declined, or a handler failed, perhaps after another one ended its run: that one hears it has the database still
			{
				CompleteYield(false);
			}
		}
		return !letsGo;
	}

	/// <summary>This page has the database again; cleared meanwhile, it writes nothing more. A reset found on coming back from a freeze is told as a request already answered.</summary>
	void CompleteYield(bool wasReset)
	{
		var yielded = Interlocked.Exchange(ref _yielded, null);
		if (yielded is not null)
		{
			yielded.TrySetResult(wasReset);
		}
		else if (wasReset)
		{
			_ = AsyncInvoker.InvokeAsync(TellResetAsync()); // failures are logged there
		}
	}

	async Task TellResetAsync()
	{
		var request = new YieldRequest(Task.FromResult(true));
		foreach (var handler in YieldRequested?.GetInvocationList().Cast<Func<YieldRequest, Task>>() ?? [])
		{
			await handler(request);
		}
	}

	public IndexedDbBlobStorage(
		  IndexedDbJsInterop jsInterop
		, string storeName
		, Func<TKey, string> getKeyFromItem
		, Func<string, TKey> getKeyFromText
		, IndexedDbBlobStorageOptions options
		, StreamPin? streamPin
		)
	{
		_indexedDbInterop = jsInterop;
		_storeName = storeName;
		_getKeyFromItem = getKeyFromItem;
		_getKeyFromText = getKeyFromText;
		_options = options;
		_databaseName = ComposeDatabaseName(options.DatabaseName, streamPin, storeName);
		_peerAppendListener = DotNetObjectReference.Create(new IndexedDbPeerAppendListener(() => PeerAppended?.Invoke()));
		_sharedListener = DotNetObjectReference.Create(new IndexedDbSharedListener(AnswerYieldAsync, CompleteYield));
	}

	// A stream_id is a security boundary: the database name that physically isolates one stream's records from another's
	// derives directly from it. No pin keeps the base name (the multitenant store, whose records are told apart by
	// Event.StreamId one layer up). The store name ends it: a database holds one store.
	internal static string ComposeDatabaseName(string baseName, StreamPin? streamPin, string storeName)
		=> streamPin is null ? $"{baseName}-{storeName}" : $"{baseName}-{streamPin.StreamId:N}-{storeName}";

	// The database every store of a stream shared before each store had its own.
	internal static string ComposeSharedDatabaseName(string baseName, StreamPin? streamPin)
		=> streamPin is null ? baseName : $"{baseName}-{streamPin.StreamId:N}";

	private async Task InitializeAsync()
	{
		await _indexedDbInterop.InitializeAsync(_databaseName, _options.ObjectStoreName);
		await _indexedDbInterop.ListenForPeerAppendsAsync(_databaseName, _storeName, _peerAppendListener);
		await _indexedDbInterop.ListenForYieldRequestsAsync(_databaseName, _options.ObjectStoreName, _sharedListener);
	}

	public async ValueTask<byte[]> ReadBlobAsync(TKey key, CancellationToken cancellationToken = default)
	{
		await Opened;
		var blob = await FindUpgradeMarkAsync(key) ?? await _indexedDbInterop.GetBlobAsync(_databaseName, _options.ObjectStoreName, _storeName, _getKeyFromItem(key));
		if (blob is null)
		{
			throw new KeyNotFoundException("Blob is not found for key " + key);
		}

		return blob;
	}

	public async ValueTask<byte[]?> FindBlobAsync(TKey key, CancellationToken cancellationToken = default)
	{
		await Opened;
		return await FindUpgradeMarkAsync(key) ?? await _indexedDbInterop.GetBlobAsync(_databaseName, _options.ObjectStoreName, _storeName, _getKeyFromItem(key));
	}

	// ".upgrade/N" is the database's own version here, not a record: N is done once the version is above N.
	private const string UpgradePrefix = ".upgrade/";

	IBlobStorage<TKey> Metadata => this;

	// Metadata keys exist for the two key shapes metadata is filed under; keyed otherwise, the store holds only records.
	private readonly bool _holdsMetadata = typeof(TKey) == typeof(Guid) || typeof(TKey) == typeof(ValueTuple<Guid, Guid>);

	// "done" for the key of an upgrade the database's version says is done; null for every other key.
	async ValueTask<byte[]?> FindUpgradeMarkAsync(TKey key)
	{
		byte[]? mark = null;
		if (_holdsMetadata && Metadata.IsMetadataKey(key))
		{
			var version = await _indexedDbInterop.GetVersionAsync(_databaseName, _options.ObjectStoreName);
			for (var upgrade = 1; upgrade < version && mark is null; upgrade++)
			{
				if (Equals(key, Metadata.CreateMetadataKey(UpgradePrefix + upgrade.ToString(System.Globalization.CultureInfo.InvariantCulture))))
				{
					mark = new BlobStorageMetadataCopy(ulong.MaxValue, "done"u8).ToBytes(); // the record's current copy, whatever else is kept
				}
			}
		}
		return mark;
	}

	public void RememberMetadataPath(TKey key, string path)
	{
		_metadataPaths[key] = path;
	}

	// A metadata record shows its path in the record's JSON, so DevTools reads ".schemas/0" beside a key that says nothing.
	public async ValueTask WriteBlobAsync(TKey key, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default)
	{
		await Opened;
		_metadataPaths.TryGetValue(key, out var path);
		// Either copy of the record (the second is kept under the path with "~" after it).
		if (path is not null
			&& path.StartsWith(UpgradePrefix, StringComparison.Ordinal)
			&& int.TryParse(path.AsSpan(UpgradePrefix.Length).TrimEnd('~'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var upgrade)
			&& new BlobStorageMetadataCopy(blob.Span) is { IsValid: true } copy
			&& copy.Payload.AsSpan().SequenceEqual("done"u8)
			)
		{
			// The upgrade is done: the database's version says so from now on, and the note of its progress goes.
			var version = await _indexedDbInterop.RaiseVersionAsync(_databaseName, _options.ObjectStoreName, upgrade + 1);
			EmergencyLog.Default.Stage($"indexeddb {_storeName}: upgrade {upgrade} is done, the database is at version {version}");
			await _indexedDbInterop.DeleteAsync(_databaseName, _options.ObjectStoreName, _storeName, _getKeyFromItem(key));
		}
		else
		{
			var json = path is not null ? "{\"metadata\":\"" + System.Text.Json.JsonEncodedText.Encode(path) + "\"}" : null;
			await _indexedDbInterop.AddBlobAsync(_databaseName, _options.ObjectStoreName, _storeName, _getKeyFromItem(key), blob, json);
		}
	}

	public async ValueTask WriteBlobAsync(TKey key, ReadOnlyMemory<byte> blob, string json, CancellationToken cancellationToken = default)
	{
		await Opened;
		await _indexedDbInterop.AddBlobAsync(_databaseName, _options.ObjectStoreName, _storeName, _getKeyFromItem(key), blob, json);
	}

	public async ValueTask<TKey> ReadTailAsync(Guid? partition = null, CancellationToken cancellationToken = default)
	{
		await Opened;
		var tail = await _indexedDbInterop.GetTailKeyAsync(_databaseName, _options.ObjectStoreName, _storeName, PartitionTextOf(partition));
		return tail is null ? default! : _getKeyFromText(tail);
	}

	// Every tab of the browser shares this database: the tag check, the check of the partition's tail and the write run in one IndexedDB
	// transaction (see appendAtTail), so tabs agree on one order and one copy without talking to each other. Once it is in, the
	// other tabs are told (PeerAppended there).
	public async ValueTask<TailAppendResult> AppendAtTailAsync(TKey key, ReadOnlyMemory<byte> blob, string? json, string uniqueTag, TKey expectedTail, CancellationToken cancellationToken = default)
	{
		await Opened;
		var expectedTailText = Equals(expectedTail, default(TKey)) ? null : _getKeyFromItem(expectedTail);
		// The tail checked is the key's own partition's.
		var partitionText = key is ValueTuple<Guid, Guid> filed ? PartitionTextOf(filed.Item1) : null;
		var outcome = await _indexedDbInterop.AppendAtTailAsync(_databaseName, _options.ObjectStoreName, _storeName, _getKeyFromItem(key), blob, json, uniqueTag, expectedTailText, partitionText);
		return ReadOutcome(outcome);
	}

	// One transaction for the run: the tail is checked once, each tag on its own (see appendBatchAtTail).
	public async ValueTask<IReadOnlyList<TailAppendResult>> AppendBatchAtTailAsync(IReadOnlyList<TailAppendRecord<TKey>> records, TKey expectedTail, CancellationToken cancellationToken = default)
	{
		IReadOnlyList<TailAppendResult> results = [];
		if (records.Count > 0)
		{
			await Opened;
			var expectedTailText = Equals(expectedTail, default(TKey)) ? null : _getKeyFromItem(expectedTail);
			var partitionText = records[0].Key is ValueTuple<Guid, Guid> filed ? PartitionTextOf(filed.Item1) : null;
			var outcomes = await _indexedDbInterop.AppendBatchAtTailAsync(
				  _databaseName
				, _options.ObjectStoreName
				, _storeName
				, records.Select(x => _getKeyFromItem(x.Key)).ToArray()
				, records.Select(x => x.Blob.ToArray()).ToArray()
				, records.Select(x => x.Json).ToArray()
				, records.Select(x => x.UniqueTag).ToArray()
				, expectedTailText
				, partitionText
				);
			results = outcomes is ["tailMoved"]
				? records.Select(_ => TailAppendResult.TailMoved).ToArray()
				: outcomes.Select(ReadOutcome).ToArray();
		}
		return results;
	}

	TailAppendResult ReadOutcome(string outcome) => outcome switch
	{
		"appended" => TailAppendResult.Appended,
		"duplicate" => TailAppendResult.Duplicate,
		"tailMoved" => TailAppendResult.TailMoved,
		_ => throw new InvalidOperationException($"IndexedDB appendAtTail returned an unknown outcome '{outcome}'."),
	};

	public async ValueTask DeleteBlobAsync(TKey key, CancellationToken cancellationToken = default)
	{
		await Opened;
		await _indexedDbInterop.DeleteAsync(_databaseName, _options.ObjectStoreName, _storeName, _getKeyFromItem(key));
	}

	public async IAsyncEnumerable<TKey> EnumerateKeysAsync(Guid? partition = null, TKey? after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		await Opened;
		var partitionText = PartitionTextOf(partition);
		var (currentFrom, fromExclusive) = StartOf(partitionText, after);
		const int pageSize = 1024;
		var more = true;
		while (more && !cancellationToken.IsCancellationRequested)
		{
			var page = (await _indexedDbInterop.GetKeysAsync(_databaseName, _options.ObjectStoreName, _storeName, currentFrom, fromExclusive, pageSize)).ToArray();
			var count = 0;
			foreach (var keyText in page.TakeWhile(x => partitionText is null || x.StartsWith(partitionText, StringComparison.Ordinal)))
			{
				count++;
				currentFrom = keyText;
				yield return _getKeyFromText(keyText);
			}
			fromExclusive = true; // every later page continues after its last key
			more = count > 0 && count == page.Length;
		}
	}

	public async IAsyncEnumerable<(TKey Key, byte[] Blob)> EnumerateBlobsAsync(Guid? partition = null, TKey? after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		await Opened;
		var partitionText = PartitionTextOf(partition);
		var (currentFrom, fromExclusive) = StartOf(partitionText, after);
		const int pageSize = 512;
		var more = true;
		var pages = 0;
		var records = 0;
		long bytes = 0;
		long waited = 0;
		while (more && !cancellationToken.IsCancellationRequested)
		{
			var asked = Stopwatch.GetTimestamp();
			var packed = await _indexedDbInterop.GetBlobsPageAsync(_databaseName, _options.ObjectStoreName, _storeName, currentFrom, fromExclusive, pageSize);
			waited += Stopwatch.GetTimestamp() - asked;
			pages++;
			bytes += packed.Length;
			var count = 0;
			var inPartition = true;
			foreach (var (keyText, blob) in Unpack(packed))
			{
				inPartition = inPartition && (partitionText is null || keyText.StartsWith(partitionText, StringComparison.Ordinal));
				if (inPartition)
				{
					count++;
					currentFrom = keyText;
					yield return (_getKeyFromText(keyText), blob);
				}
			}
			records += count;
			fromExclusive = true;
			more = inPartition && count == pageSize;
		}
		if (EmergencyLog.Default.IsStaging())
		{
			EmergencyLog.Default.Stage($"indexeddb {_storeName}: {records} records, {pages} pages, {bytes / 1024} KB, waited {Stopwatch.GetElapsedTime(0, waited).TotalMilliseconds:F0} ms");
		}
	}

	/// <summary>The key text every key of the partition starts with; null for the whole store.</summary>
	string? PartitionTextOf(Guid? partition)
	{
		if (partition is not null && typeof(TKey) != typeof((Guid, Guid)))
		{
			throw new NotSupportedException($"{GetType().Name} keys of {typeof(TKey).Name} have no partition; only (Guid, Guid) keys do.");
		}
		return partition?.ToString("N");
	}

	/// <summary>Where a read starts: after the cursor when it lies past the partition's start, else at the partition's start (inclusive), else at the store's.</summary>
	(string? From, bool Exclusive) StartOf(string? partitionText, TKey? after)
	{
		var afterText = after is null || Equals(after, default(TKey)) ? null : _getKeyFromItem(after);
		return afterText is not null && (partitionText is null || string.CompareOrdinal(afterText, partitionText) > 0)
			? (afterText, true)
			: (partitionText, false);
	}

	/// <summary>The records of one getBlobsPage buffer.</summary>
	IEnumerable<(string Key, byte[] Blob)> Unpack(byte[] packed)
	{
		var at = 0;
		while (at < packed.Length)
		{
			var keyLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(at, 4));
			var key = System.Text.Encoding.UTF8.GetString(packed, at + 4, keyLength);
			at += 4 + keyLength;
			var blobLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(at, 4));
			var blob = packed.AsSpan(at + 4, blobLength).ToArray();
			at += 4 + blobLength;
			yield return (key, blob);
		}
	}

	/// <summary>The store's unique tags, a page of keys per transaction; the module keeps them under "{store}#tag".</summary>
	public async IAsyncEnumerable<string> EnumerateTagsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		await Opened;
		const int pageSize = 4096;
		var tagStore = _storeName + "#tag";
		string? currentFrom = null;
		var more = true;
		while (more && !cancellationToken.IsCancellationRequested)
		{
			var page = await _indexedDbInterop.GetKeyPageAsync(_databaseName, _options.ObjectStoreName, tagStore, currentFrom, currentFrom is not null, pageSize);
			foreach (var tag in page)
			{
				yield return tag;
			}
			more = page.Length == pageSize;
			if (page.Length > 0)
			{
				currentFrom = page[^1];
			}
		}
	}

	// Wipes every record for this store within this stream's database only (the store name
	// partitions blob kinds within the per-stream database). Used by resync recovery.
	public async Task ClearAllAsync(CancellationToken cancellationToken = default)
	{
		await Opened;
		await _indexedDbInterop.ClearStoreAsync(_databaseName, _options.ObjectStoreName, _storeName);
	}

	public void Dispose()
	{
		_peerAppendListener.Dispose();
		_sharedListener.Dispose();
	}

	// Closing the stream's database is the graceful-stop half of a re-login switch: release this
	// stream's connection before the next stream's storage opens its own database. Sibling stores
	// sharing the same stream (same database, different object store) are not a concern today —
	// only the Event append log uses this — so a close here is a clean per-stream teardown.
	public async ValueTask DisposeAsync()
	{
		_peerAppendListener.Dispose();
		_sharedListener.Dispose();
		var opening = _opening; // never used: no database was ever opened, so there is nothing to close
		if (opening is not null)
		{
			try
			{
				await opening;
			}
			catch (Exception ex)
			{
				// Tolerable: its caller heard of the failure. The open is not tried again here; what the script holds of it is let go below.
				EmergencyLog.Default.LogWarning(ex, $"indexeddb {_storeName}: closed after an open that failed.");
			}
			await _indexedDbInterop.CloseDatabaseAsync(_databaseName);
		}
	}
}
