using Microsoft.Extensions.DependencyInjection;
using Synqra.AppendStorage;

namespace Synqra;

/// <summary>
/// An event log over a storage keyed by <c>(StreamId, SequenceId)</c>: every append stamps the event's
/// <see cref="Event.SequenceId"/> as its position in this log, under the stream's <see cref="EventSequencer"/>, then
/// reports the commit through <see cref="EventsCommitted"/> under the stream's lock, so a subscriber reading
/// <see cref="ReadWatermark"/> gets the watermark of that very commit. The two logs differ only in how they stamp:
/// <see cref="ServerEventLog"/> keeps a client's proposal (commit order), <see cref="ClientEventLog"/> takes the next
/// local stamp (arrival order). A stamp from another log is never kept: one log, one clock.
/// </summary>
public abstract class EventLog : IEventLog, ICommittedEventSource, IEventWatermarks, IEventLookup, IEventIdIndex, IClearableAppendStorage, IPeerAppendStorage, ITruncatableAppendStorage<(Guid Stream, Guid Sequence)>, ITailAppendStorage<Event, (Guid Stream, Guid Sequence)>, IEventLogCompaction
{
	readonly IAppendStorage<Event, (Guid Stream, Guid Sequence)> _inner;
	readonly EventSequencer _sequencer;

	protected EventLog(IAppendStorage<Event, (Guid Stream, Guid Sequence)> inner, EventSequencer sequencer)
	{
		_inner = inner;
		_sequencer = sequencer;
	}

	public event Action<IEnumerable<Event>>? EventsCommitted;

	/// <summary>The storage's own signal when several writers share it (browser tabs over one log); otherwise never raised.</summary>
	public event Action? PeerAppended
	{
		add
		{
			if (_inner is IPeerAppendStorage shared)
			{
				shared.PeerAppended += value;
			}
		}
		remove
		{
			if (_inner is IPeerAppendStorage shared)
			{
				shared.PeerAppended -= value;
			}
		}
	}

	public Guid ReadWatermark(Guid streamId) => _sequencer.ReadWatermark(streamId);

	/// <summary>Seeds the stream from the log's tail first: a process that has not written it yet still hands out a real position.</summary>
	public async ValueTask<Guid> ReadWatermarkAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		await SeedAsync(streamId, cancellationToken);
		return ReadWatermark(streamId);
	}

	/// <summary>The storage's own index when it keeps one; otherwise every event is read.</summary>
	public async IAsyncEnumerable<Guid> EnumerateEventIdsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		if (_inner is IEventIdIndex index)
		{
			await foreach (var id in index.EnumerateEventIdsAsync(cancellationToken))
			{
				yield return id;
			}
		}
		else
		{
			await foreach (var ev in _inner.GetAllAsync(default, cancellationToken))
			{
				yield return ev.EventId;
			}
		}
	}

	/// <summary>By the storage's identity index when it has one; a scan of the stream otherwise (in-memory and file logs are small).</summary>
	public async Task<bool> ContainsAsync(Guid streamId, Guid eventId, CancellationToken cancellationToken = default)
	{
		bool contains;
		if (_inner is IEventLookup lookup)
		{
			contains = await lookup.ContainsAsync(streamId, eventId, cancellationToken);
		}
		else
		{
			contains = false;
			await foreach (var ev in ReadStreamAsync(streamId, default, cancellationToken))
			{
				if (ev.EventId == eventId)
				{
					contains = true;
				}
			}
		}
		return contains;
	}

	/// <summary>Stamps <paramref name="item"/>'s sequence for this log and returns it.</summary>
	protected abstract Guid Stamp(Event item, EventSequencer sequencer);

	public async Task AppendAsync(Event item, CancellationToken cancellationToken = default)
	{
		RequireStream(item);
		await SeedAsync(item.StreamId, cancellationToken);
		Event[] batch = [item];
		await AppendStampedAsync(item.StreamId, batch, [Stamp(item, _sequencer)], async () =>
		{
			await _inner.AppendAsync(item, cancellationToken);
			return true;
		});
	}

	public async Task AppendBatchAsync(IEnumerable<Event> items, CancellationToken cancellationToken = default)
	{
		var batch = items as IReadOnlyList<Event> ?? items.ToArray(); // stamped before and resolved after the insert: two passes
		if (batch.Count == 1)
		{
			await AppendAsync(batch[0], cancellationToken);
		}
		else if (batch.Count > 1)
		{
			var streamId = batch[0].StreamId; // a batch is one command's events: one stream
			foreach (var item in batch)
			{
				RequireStream(item);
				if (item.StreamId != streamId)
				{
					throw new InvalidOperationException("EventLog: a batch must belong to one stream.");
				}
			}
			await SeedAsync(streamId, cancellationToken);
			var stamps = new Guid[batch.Count];
			for (var i = 0; i < batch.Count; i++)
			{
				stamps[i] = Stamp(batch[i], _sequencer);
			}
			await AppendStampedAsync(streamId, batch, stamps, async () =>
			{
				await _inner.AppendBatchAsync(batch, cancellationToken);
				return true;
			});
		}
	}

	public bool CanAppendAtTail => _inner is ITailAppendStorage<Event, (Guid Stream, Guid Sequence)> { CanAppendAtTail: true, };

	/// <summary>Stamped as <see cref="AppendAsync"/> stamps, stored only while <paramref name="expectedTail"/> is still the stream's last record.</summary>
	public async Task<bool> AppendAtTailAsync(Event item, (Guid Stream, Guid Sequence) expectedTail, CancellationToken cancellationToken = default)
	{
		var tails = _inner as ITailAppendStorage<Event, (Guid Stream, Guid Sequence)> ?? throw new NotSupportedException($"{_inner.GetType().Name} cannot append at an expected tail.");
		RequireStream(item);
		await SeedAsync(item.StreamId, cancellationToken);
		var appended = false;
		await AppendStampedAsync(item.StreamId, [item], [Stamp(item, _sequencer)], async () =>
		{
			appended = await tails.AppendAtTailAsync(item, expectedTail, cancellationToken);
			return appended;
		});
		return appended;
	}

	/// <summary>Runs the insert; its stamps are resolved whatever happens, committed only when it stored them.</summary>
	async Task AppendStampedAsync(Guid streamId, IReadOnlyList<Event> batch, Guid[] stamps, Func<Task<bool>> insert)
	{
		var committed = false;
		try
		{
			committed = await insert();
		}
		finally
		{
			_sequencer.Resolve(streamId, stamps, committed, () => EventsCommitted?.Invoke(batch));
		}
	}

	/// <summary>The key is (stream, sequence): an event without its stream would be filed outside every stream.</summary>
	void RequireStream(Event item)
	{
		if (item.StreamId == default)
		{
			throw new InvalidOperationException($"Event {item.EventId} has no StreamId: an event log files every event under its stream.");
		}
	}

	async Task SeedAsync(Guid streamId, CancellationToken cancellationToken)
	{
		if (!_sequencer.IsSeeded(streamId))
		{
			var tail = default(Guid);
			if (_inner is IEventSequenceTail tails)
			{
				tail = await tails.LastSequenceAsync(streamId, cancellationToken);
			}
			else
			{
				await foreach (var ev in ReadStreamAsync(streamId, default, cancellationToken))
				{
					if (ev.SequenceId.CompareBigEndian(tail) > 0)
					{
						tail = ev.SequenceId;
					}
				}
			}
			_sequencer.Seed(streamId, tail);
		}
	}

	/// <summary>One stream after a cursor: bounded by the storage when it can (<see cref="IEventStreamReader"/>), else the key range stopped at the next stream.</summary>
	public IAsyncEnumerable<Event> ReadStreamAsync(Guid streamId, Guid after = default, CancellationToken cancellationToken = default)
		=> _inner is IEventStreamReader reader ? reader.ReadStreamAsync(streamId, after, cancellationToken) : ReadKeyRangeAsync(streamId, after, cancellationToken);

	/// <summary>One object's events: through the storage's index when it has one (<see cref="IEventTargetReader"/>), else filtered from its stream.</summary>
	public IAsyncEnumerable<Event> ReadTargetAsync(Guid streamId, Guid targetId, Guid after = default, CancellationToken cancellationToken = default)
		=> _inner is IEventTargetReader reader ? reader.ReadTargetAsync(streamId, targetId, after, cancellationToken) : FilterTargetAsync(streamId, targetId, after, cancellationToken);

	async IAsyncEnumerable<Event> FilterTargetAsync(Guid streamId, Guid targetId, Guid after, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
	{
		await foreach (var ev in ReadStreamAsync(streamId, after, cancellationToken))
		{
			if (ev is SingleObjectEvent single && single.TargetId == targetId)
			{
				yield return ev;
			}
		}
	}

	// Safe without a bound: the in-memory storage deserializes nothing, and SBX/JSON-lines storages hold one stream each.
	async IAsyncEnumerable<Event> ReadKeyRangeAsync(Guid streamId, Guid after, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
	{
		var inStream = true;
		await using var events = _inner.GetAllAsync((streamId, after), cancellationToken).GetAsyncEnumerator(cancellationToken);
		while (inStream && await events.MoveNextAsync())
		{
			var ev = events.Current;
			inStream = ev.StreamId == default || ev.StreamId == streamId; // a store that drops the stream on read (SBX, JSON lines) holds one stream
			if (inStream)
			{
				yield return ev;
			}
		}
	}

	public Task<Event> GetAsync((Guid Stream, Guid Sequence) key, CancellationToken cancellationToken = default) => _inner.GetAsync(key, cancellationToken);

	public IAsyncEnumerable<Event> GetAllAsync((Guid Stream, Guid Sequence) from = default, CancellationToken cancellationToken = default) => _inner.GetAllAsync(from, cancellationToken);

	public Task FlushAsync(CancellationToken cancellationToken = default) => _inner.FlushAsync(cancellationToken);

	/// <summary>
	/// Wipes the storage under this log. A log is what a replication client holds, so it must pass the wipe on: it did not,
	/// and a browser's Force Resync kept its whole log, holes included (WI 487). A storage that cannot be wiped says so.
	/// </summary>
	public Task ClearAllAsync(CancellationToken cancellationToken = default)
		=> _inner is IClearableAppendStorage clearable
			? clearable.ClearAllAsync(cancellationToken)
			: throw new NotSupportedException($"{_inner.GetType().Name} cannot be cleared: it is a durable store, not a client's local copy.");

	public bool CanTruncate => _inner is ITruncatableAppendStorage<(Guid Stream, Guid Sequence)> { CanTruncate: true, };

	// The cut replication offered per stream, until the keeper has folded past it; and the snapshots a projection could not fold.
	readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid> _cuts = new();
	readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Stream, Guid Sequence), bool> _withdrawn = new();

	/// <summary>A log compacts when it drops records and stores a snapshot only while its tail is the one the snapshot was asked from.</summary>
	public bool CanCompact => CanTruncate && CanAppendAtTail;

	public void OfferCut(Guid streamId, Guid sequence)
	{
		if (!_withdrawn.ContainsKey((streamId, sequence)))
		{
			_cuts[streamId] = sequence;
		}
	}

	public void WithdrawCut(Guid streamId, Guid sequence)
	{
		_withdrawn[(streamId, sequence)] = true;
		_cuts.TryRemove(new KeyValuePair<Guid, Guid>(streamId, sequence));
	}

	/// <summary>The cut stays offered until its records are gone: a delete that fails is tried again by the next fold.</summary>
	public async Task<bool> CompactFoldedAsync(Guid streamId, Guid foldedTo, CancellationToken cancellationToken = default)
	{
		var compacted = false;
		if (_cuts.TryGetValue(streamId, out var cut) && foldedTo.CompareBigEndian(cut) >= 0)
		{
			await DeleteBeforeAsync((streamId, cut), cancellationToken);
			compacted = _cuts.TryRemove(new KeyValuePair<Guid, Guid>(streamId, cut));
		}
		return compacted;
	}

	public Task DeleteBeforeAsync((Guid Stream, Guid Sequence) before, CancellationToken cancellationToken = default)
		=> _inner is ITruncatableAppendStorage<(Guid Stream, Guid Sequence)> truncatable
			? truncatable.DeleteBeforeAsync(before, cancellationToken)
			: throw new NotSupportedException($"{_inner.GetType().Name} cannot drop records: the log is not compacted.");

	public void Dispose() => _inner.Dispose();

	public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>
/// The server's log: commit order. A client's own EventId is its proposal, kept when it follows the stream and is not
/// too far ahead of the clock, fast-forwarded otherwise. An event that already carries a stamp is a retry of this log's
/// own append (a projection transaction retried): tracked, not stamped again. The replication endpoint clears an inbound
/// event's stamp first, so a client's local stamp never reaches here as a retry.
/// </summary>
public sealed class ServerEventLog : EventLog
{
	public ServerEventLog([FromKeyedServices] IAppendStorage<Event, (Guid Stream, Guid Sequence)> inner, [FromKeyedServices] EventSequencer sequencer)
		: base(inner, sequencer)
	{
	}

	protected override Guid Stamp(Event item, EventSequencer sequencer)
	{
		if (item.SequenceId == default)
		{
			item.SequenceId = sequencer.Stamp(item.StreamId, item.EventId);
		}
		else
		{
			sequencer.Track(item.StreamId, item.SequenceId);
		}
		return item.SequenceId;
	}
}

/// <summary>
/// A client's local log: arrival order. Every event, its own or one received from the server, takes the next local
/// stamp, so a catch-up from a cursor sees everything that arrived after it, whoever wrote it and whatever its id.
/// </summary>
public sealed class ClientEventLog : EventLog
{
	public ClientEventLog([FromKeyedServices] IAppendStorage<Event, (Guid Stream, Guid Sequence)> inner, [FromKeyedServices] EventSequencer sequencer)
		: base(inner, sequencer)
	{
	}

	protected override Guid Stamp(Event item, EventSequencer sequencer)
	{
		item.SequenceId = sequencer.Stamp(item.StreamId, default);
		return item.SequenceId;
	}
}
