using System.Text.Json;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;

namespace Synqra.AppendStorage.BlobStorage;

/// <summary>
/// The event layer over <see cref="BlobAppendStorage{T, TKey}"/>: an event log's records, keyed by (stream, sequence).
/// When the blob store can append at its tail atomically (<see cref="ITailAppendBlobStorage{TKey}"/>: IndexedDB, which
/// every tab of a browser shares), each append stamps the next sequence after the store's tail and lands at most once per
/// <see cref="Event.EventId"/>, checked and written in one transaction. Tabs sharing the store then agree on one arrival
/// order and keep one copy of each event without talking to each other. Over any other blob store it appends as the base.
/// </summary>
public class BlobEventStorage : BlobAppendStorage<Event, (Guid Stream, Guid Sequence)>, IEventSequenceTail, IEventIdIndex, IPeerAppendStorage, IStreamEraser, IErasedStreams
{
	readonly IBlobStorage<(Guid Stream, Guid Sequence)> _blobs;
	// What this process read or wrote of a tombstone: one master serves a stream (docs/model.md §9).
	readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _erased = new();
	readonly ITailAppendBlobStorage<(Guid Stream, Guid Sequence)>? _tailAppend;
	readonly IUniqueTagIndex? _tags;
	readonly IPeerAppendBlobStorage? _peers;
	readonly GuidExtensions.Generator _stamps = GuidExtensions.CreateGenerator();

	public BlobEventStorage(IBlobStorage<(Guid Stream, Guid Sequence)> blobStorage, ISbxSerializerFactory serializerFactory, JsonSerializerOptions? jsonMirrorOptions = null)
		: base(blobStorage, serializerFactory, ev => (ev.StreamId, ev.SequenceId), jsonMirrorOptions, keepSchemaRecords: true) // schema records are the store's metadata: under the empty stream, before every event, in no stream
	{
		_blobs = blobStorage;
		_tailAppend = blobStorage as ITailAppendBlobStorage<(Guid Stream, Guid Sequence)>;
		_tags = _tailAppend as IUniqueTagIndex;
		_peers = blobStorage as IPeerAppendBlobStorage;
	}

	/// <summary>The blob store's own signal when several writers share it (tabs over one IndexedDB); otherwise never raised.</summary>
	public event Action? PeerAppended
	{
		add
		{
			if (_peers is not null)
			{
				_peers.PeerAppended += value;
			}
		}
		remove
		{
			if (_peers is not null)
			{
				_peers.PeerAppended -= value;
			}
		}
	}

	/// <summary>
	/// Over a tail-append store: stamps <see cref="Event.SequenceId"/> after the store's tail (whatever the caller proposed)
	/// and appends it there; when another writer moved the tail first, stamps again after the new one. An event whose
	/// EventId is stored already is not written again.
	/// </summary>
	public override async Task AppendAsync(Event item, CancellationToken cancellationToken = default)
	{
		if (_tailAppend is null)
		{
			await base.AppendAsync(item, cancellationToken);
		}
		else
		{
			await PrepareAsync(cancellationToken);
			var outcome = TailAppendResult.TailMoved;
			var attempts = 0;
			while (outcome == TailAppendResult.TailMoved)
			{
				if (++attempts > 1)
				{
					EmergencyLog.Default.Stage($"log: the tail moved under event {item.EventId}, attempt {attempts}");
				}
				var tail = await _tailAppend.ReadTailAsync(item.StreamId, cancellationToken);
				_stamps.CreateVersion7OrApprove(tail.Sequence); // the clock follows the stream's tail, whichever writer put it there
				item.SequenceId = _stamps.CreateVersion7();
				outcome = await _tailAppend.AppendAtTailAsync((item.StreamId, item.SequenceId), Serialize(item), JsonMirrorOf(item), item.EventId.ToString("N"), tail, cancellationToken);
			}
			if (outcome == TailAppendResult.Appended)
			{
				Attach(item);
			}
		}
	}

	/// <summary>
	/// Over a tail-append store: the run is stamped after the store's tail in its order and written in one call (one IndexedDB
	/// transaction), where <see cref="AppendAsync"/> per event took two round trips each; what another writer's moved tail left
	/// unwritten is stamped again after the new tail. An event whose EventId is stored already is not written again. The run is
	/// one stream's.
	/// </summary>
	public override async Task AppendBatchAsync(IEnumerable<Event> items, CancellationToken cancellationToken = default)
	{
		if (_tailAppend is null)
		{
			await base.AppendBatchAsync(items, cancellationToken);
		}
		else
		{
			await PrepareAsync(cancellationToken);
			var pending = items as IReadOnlyList<Event> ?? items.ToArray();
			var attempts = 0;
			while (pending.Count > 0)
			{
				if (++attempts > 1)
				{
					EmergencyLog.Default.Stage($"log: the tail moved under a run of {pending.Count} events, attempt {attempts}");
				}
				var streamId = pending[0].StreamId;
				var tail = await _tailAppend.ReadTailAsync(streamId, cancellationToken);
				_stamps.CreateVersion7OrApprove(tail.Sequence); // the clock follows the stream's tail, whichever writer put it there
				var records = new TailAppendRecord<(Guid Stream, Guid Sequence)>[pending.Count];
				for (var i = 0; i < pending.Count; i++)
				{
					var item = pending[i];
					if (item.StreamId != streamId)
					{
						throw new InvalidOperationException($"BlobEventStorage: a run appended at the tail is one stream's; event {item.EventId} is {item.StreamId}'s, not {streamId}'s.");
					}
					item.SequenceId = _stamps.CreateVersion7();
					records[i] = new((item.StreamId, item.SequenceId), Serialize(item), JsonMirrorOf(item), item.EventId.ToString("N"));
				}
				var results = await _tailAppend.AppendBatchAtTailAsync(records, tail, cancellationToken);
				var moved = new List<Event>();
				for (var i = 0; i < pending.Count; i++)
				{
					if (results[i] == TailAppendResult.Appended)
					{
						Attach(pending[i]);
					}
					else if (results[i] == TailAppendResult.TailMoved)
					{
						moved.Add(pending[i]);
					}
				}
				pending = moved;
			}
		}
	}

	/// <summary>
	/// The EventIds held: over a tail-append store they are its unique tags, read by key alone (one event's tag is its
	/// EventId); otherwise every event is read.
	/// </summary>
	public async IAsyncEnumerable<Guid> EnumerateEventIdsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		if (_tags is not null)
		{
			await foreach (var tag in _tags.EnumerateTagsAsync(cancellationToken))
			{
				yield return Guid.ParseExact(tag, "N");
			}
		}
		else
		{
			await foreach (var ev in GetAllAsync(default, cancellationToken))
			{
				yield return ev.EventId;
			}
		}
	}

	/// <summary>The stream's last sequence: one read of the stream's tail when the store can tell; otherwise a scan of the stream.</summary>
	public async Task<Guid> LastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		var last = default(Guid);
		if (_tailAppend is not null)
		{
			last = (await _tailAppend.ReadTailAsync(streamId, cancellationToken)).Sequence; // the stream's own tail
		}
		else
		{
			last = await ScanLastSequenceAsync(streamId, cancellationToken);
		}
		return last;
	}

	/// <summary>
	/// Deletes every blob of the stream's partition. A tail-append store (a browser's IndexedDB, shared by its tabs) keeps unique tags
	/// beside its blobs and is a client's copy: it is wiped whole (<see cref="BlobAppendStorage{T, TKey}.ClearAllAsync"/>), never one stream.
	/// </summary>
	public async Task EraseStreamAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		if (_tailAppend is not null)
		{
			throw new NotSupportedException($"{_blobs.GetType().Name} is a client's shared log: it is wiped whole, not one stream at a time.");
		}
		var keys = new List<(Guid Stream, Guid Sequence)>();
		await foreach (var key in _blobs.EnumerateKeysAsync(streamId, default, cancellationToken))
		{
			keys.Add(key);
		}
		foreach (var key in keys)
		{
			await _blobs.DeleteBlobAsync(key, cancellationToken);
		}
	}

	/// <summary>The tombstone is a metadata record of the storage, <c>.erased/{stream}</c>: the id and the time, nothing of the stream.</summary>
	public async Task<bool> IsErasedAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		if (!_erased.TryGetValue(streamId, out var erased))
		{
			var stored = await _blobs.ReadMetadataAsync(BuildTombstonePath(streamId), cancellationToken) is not null;
			erased = _erased.AddOrUpdate(streamId, stored, (_, marked) => marked || stored); // a mark made meanwhile wins
		}
		return erased;
	}

	public async Task MarkErasedAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		_erased[streamId] = true; // refused in this process from now on, before the record lands
		if (await _blobs.ReadMetadataAsync(BuildTombstonePath(streamId), cancellationToken) is null)
		{
			await _blobs.WriteMetadataAsync(BuildTombstonePath(streamId), System.Text.Encoding.UTF8.GetBytes(DateTime.UtcNow.ToString("O")), cancellationToken);
		}
	}

	string BuildTombstonePath(Guid streamId) => $".erased/{streamId:N}";

	async Task<Guid> ScanLastSequenceAsync(Guid streamId, CancellationToken cancellationToken)
	{
		var last = default(Guid);
		await foreach (var ev in GetAllAsync((streamId, default), cancellationToken))
		{
			if (ev.StreamId == streamId && ev.SequenceId.CompareBigEndian(last) > 0)
			{
				last = ev.SequenceId;
			}
		}
		return last;
	}
}
