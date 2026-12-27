using System.Text.Json;
using Microsoft.Extensions.Logging;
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
public class BlobEventStorage : BlobAppendStorage<Event, (Guid Stream, Guid Sequence)>, IEventSequenceTail, IEventIdIndex, IPeerAppendStorage, IMetadataStorage, ISharedAppendStorage, IEventStreamIndex
{
	readonly IBlobStorage<(Guid Stream, Guid Sequence)> _blobStorage;
	readonly ITailAppendBlobStorage<(Guid Stream, Guid Sequence)>? _tailAppend;
	readonly IUniqueTagIndex? _tags;
	readonly IPeerAppendBlobStorage? _peers;
	readonly ISharedBlobStorage? _shared;
	readonly GuidExtensions.Generator _stamps = GuidExtensions.CreateGenerator();

	public BlobEventStorage(IBlobStorage<(Guid Stream, Guid Sequence)> blobStorage, ISbxSerializerFactory serializerFactory, JsonSerializerOptions? jsonMirrorOptions = null)
		: base(blobStorage, serializerFactory, ev => (ev.StreamId, ev.SequenceId), jsonMirrorOptions, keepSchemaRecords: true) // schema records are the store's metadata: under the empty stream, before every event, in no stream
	{
		_blobStorage = blobStorage;
		_tailAppend = blobStorage as ITailAppendBlobStorage<(Guid Stream, Guid Sequence)>;
		_tags = _tailAppend as IUniqueTagIndex;
		_peers = blobStorage as IPeerAppendBlobStorage;
		_shared = blobStorage as ISharedBlobStorage;
	}

	/// <summary>
	/// The blob store's clear; what this layer keeps of the log goes with it. A blob store no other page or process shares has no other
	/// holder: it is cleared here, as the only one.
	/// </summary>
	public async Task<ClearOutcome> ClearAloneAsync(ClearRequest request, CancellationToken cancellationToken = default)
	{
		ClearOutcome outcome;
		if (_shared is not null)
		{
			outcome = await _shared.ClearAloneAsync(request with { Refill = ct => RefillAsync(request, ct) }, cancellationToken);
		}
		else if (await request.IsSafe(cancellationToken))
		{
			await ClearAllAsync(cancellationToken);
			outcome = ClearOutcome.Cleared;
			await request.Refill(cancellationToken);
		}
		else
		{
			outcome = ClearOutcome.NotSafe;
		}
		return outcome;
	}

	/// <summary>Runs after the blob store's clear: nothing kept of the old log is served or pointed at by the refill.</summary>
	Task<bool> RefillAsync(ClearRequest request, CancellationToken cancellationToken)
	{
		ForgetStored();
		return request.Refill(cancellationToken);
	}

	/// <summary>The blob store's own request when another holder wants to clear it; otherwise never raised.</summary>
	public event Func<YieldRequest, Task>? YieldRequested
	{
		add
		{
			if (_shared is not null)
			{
				_shared.YieldRequested += value;
			}
		}
		remove
		{
			if (_shared is not null)
			{
				_shared.YieldRequested -= value;
			}
		}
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

	/// <summary>One key read for each stream: keys sort by stream, so the next stream's first key follows the last one this stream can have.</summary>
	async IAsyncEnumerable<Guid> IEventStreamIndex.EnumerateStreamIdsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
	{
		(Guid Stream, Guid Sequence) after = default;
		var more = true;
		while (more)
		{
			more = false;
			await foreach (var key in _blobStorage.EnumerateKeysAsync(null, after, cancellationToken).Take(1))
			{
				more = true;
				after = (key.Stream, Guid.AllBitsSet);
				if (!_blobStorage.IsMetadataKey(key))
				{
					yield return key.Stream;
				}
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

	// Metadata goes in inline frames: each names its own versions, so it is read whatever becomes of the log's schema records.
	public async ValueTask<T?> ReadMetadataAsync<T>(string path, CancellationToken cancellationToken = default)
		where T : class
	{
		T? value = null;
		var frames = RequireFrames();
		var stored = await _blobStorage.ReadMetadataAsync(path, cancellationToken);
		if (stored is not null)
		{
			try
			{
				value = await frames.ReadAsync<T>(stored, path, cancellationToken);
			}
			catch (SbxDeserializationException ex)
			{
				// Tolerable: metadata is what its owner can do without (IMetadataStorage), and the next write replaces it.
				EmergencyLog.Default.LogWarning(ex, $"event storage: the metadata record {path} cannot be read by this build; going on without it.");
			}
		}
		return value;
	}

	public async ValueTask WriteMetadataAsync<T>(string path, T value, CancellationToken cancellationToken = default)
		where T : class
	{
		await _blobStorage.WriteMetadataAsync(path, RequireFrames().WriteInlineFrame(value), cancellationToken);
	}

	SbxFrames RequireFrames()
		=> Frames ?? throw new NotSupportedException("Metadata records need SbxSerializer: another serializer's records do not name the versions they were written with.");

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
