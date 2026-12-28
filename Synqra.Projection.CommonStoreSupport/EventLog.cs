using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
public abstract class EventLog : IEventLog, ICommittedEventSource, IEventWatermarks, IEventLookup, IEventIdIndex, IClearableAppendStorage, IPeerAppendStorage, ISharedAppendStorage, IEventStreamIndex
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

	// Under _gate. A clear under way: this holder's own appends wait until it is over, but for the snapshot that refills the log.
	TaskCompletionSource? _clearing;
	// Under _gate. The appends under way, and who waits for the last of them.
	int _appending;
	TaskCompletionSource? _drained;
	// Under _gate. The appends waiting for the clear, and until when they do (Environment.TickCount64).
	int _waiting;
	long _heldUntil;
	// Under _gate. A Force Resync emptied the log: this holder writes nothing more.
	bool _over;
	readonly object _gate = new object();

	/// <summary>
	/// The storage's clear. A storage no other page or process shares has no other holder: it is cleared here, as the only one. This
	/// holder's own appends to a shared one wait from here until the refill is over: none lands unseen between the safety check and the
	/// clear, or ahead of the snapshot. Those under way are stored before the check. One that still waits 2 s after
	/// the clear should have been over (<see cref="HoldLimit"/>) fails: not stored, and its caller hears so. One clear at a time: a second is busy.
	/// </summary>
	public Task<ClearOutcome> ClearAloneAsync(ClearRequest request, CancellationToken cancellationToken = default)
		=> _inner is ISharedAppendStorage shared ? ClearSharedAsync(shared, request, cancellationToken) : ClearUnsharedAsync(request, cancellationToken);

	/// <summary>How long a clear may take once the other holders let go: the check, the clear and the refill together.</summary>
	internal TimeSpan HoldLimit { get; set; } = TimeSpan.FromSeconds(15);

	async Task<ClearOutcome> ClearSharedAsync(ISharedAppendStorage shared, ClearRequest request, CancellationToken cancellationToken)
	{
		var outcome = ClearOutcome.Busy;
		var clearing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var most = request.Wait + HoldLimit;
		bool first;
		lock (_gate)
		{
			first = _clearing is null && !_over;
			if (first)
			{
				_clearing = clearing;
				_heldUntil = Environment.TickCount64 + (long)most.TotalMilliseconds + 2_000; // past the clear's own limit: one given up lets them in
			}
		}
		if (first)
		{
			using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			limit.CancelAfter(most);
			var emptied = false;
			var bounded = request with
			{
				IsSafe = ct => IsSafeOnceDrainedAsync(request, ct),
				Refill = ct =>
				{
					emptied = true;
					return RefillAsync(request, ct);
				},
			};
			try
			{
				outcome = await shared.ClearAloneAsync(bounded, limit.Token);
			}
			catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
			{
				// Tolerable: given up as for a busy page, or emptied with its refill given up, and the log goes on from there.
				EmergencyLog.Default.LogWarning(ex, $"EventLog: a clear took over {most.TotalSeconds:F1} s and was given up, {(emptied ? "the log emptied" : "nothing cleared")}.");
				outcome = emptied ? ClearOutcome.Cleared : ClearOutcome.Busy;
			}
			finally
			{
				lock (_gate)
				{
					_clearing = null;
				}
				clearing.TrySetResult();
			}
		}
		return outcome;
	}

	async Task<bool> IsSafeOnceDrainedAsync(ClearRequest request, CancellationToken cancellationToken)
	{
		var drained = Task.CompletedTask;
		lock (_gate)
		{
			if (_appending > 0)
			{
				_drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				drained = _drained.Task;
			}
		}
		await drained.WaitAsync(cancellationToken);
		var safe = await request.IsSafe(cancellationToken);
		if (request.EndsHolder)
		{
			lock (_gate)
			{
				safe = safe && _waiting == 0; // it is not in the log for the check to see
			}
		}
		return safe;
	}

	/// <summary>The log is empty now. A holder that ends with it writes nothing more: an edit would come first in the new log, before the state it edits.</summary>
	Task<bool> RefillAsync(ClearRequest request, CancellationToken cancellationToken)
	{
		if (request.EndsHolder)
		{
			lock (_gate)
			{
				_over = true;
			}
		}
		return request.Refill(cancellationToken);
	}

	/// <summary>Runs an append once no clear is under way; the snapshot that refills a cleared log does not wait.</summary>
	async Task AppendOutsideClearAsync(bool refills, Func<Task> append, CancellationToken cancellationToken)
	{
		var entered = false;
		while (!entered)
		{
			Task? clearing = null;
			var left = TimeSpan.Zero;
			lock (_gate)
			{
				if (_over)
				{
					throw new InvalidOperationException("The event was not stored: this page cleared its local log, and writes nothing more before it reloads.");
				}
				entered = _clearing is null || refills;
				if (entered)
				{
					_appending++;
				}
				else
				{
					_waiting++;
					clearing = _clearing!.Task;
					left = TimeSpan.FromMilliseconds(Math.Max(0, _heldUntil - Environment.TickCount64));
				}
			}
			if (clearing is not null)
			{
				await WaitForClearAsync(clearing, left, cancellationToken);
			}
		}
		try
		{
			await append();
		}
		finally
		{
			lock (_gate)
			{
				if (--_appending == 0)
				{
					_drained?.TrySetResult();
				}
			}
		}
	}

	async Task WaitForClearAsync(Task clearing, TimeSpan left, CancellationToken cancellationToken)
	{
		try
		{
			await clearing.WaitAsync(left, cancellationToken);
		}
		catch (TimeoutException ex)
		{
			throw new TimeoutException("The event was not stored: a clear of the local log has held it back too long.", ex);
		}
		finally
		{
			lock (_gate)
			{
				_waiting--;
			}
		}
	}

	/// <summary>By the storage's keys when it can tell; otherwise from its events. One that drops the stream on read holds one stream, told as empty.</summary>
	async IAsyncEnumerable<Guid> IEventStreamIndex.EnumerateStreamIdsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
	{
		var streams = _inner is IEventStreamIndex index
			? index.EnumerateStreamIdsAsync(cancellationToken)
			: _inner.GetAllAsync(default, cancellationToken).Select(ev => ev.StreamId).Distinct();
		await foreach (var stream in streams)
		{
			yield return stream;
		}
	}

	async Task<ClearOutcome> ClearUnsharedAsync(ClearRequest request, CancellationToken cancellationToken)
	{
		ClearOutcome outcome;
		if (await request.IsSafe(cancellationToken))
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

	/// <summary>The storage's own request when another holder wants to clear it; otherwise never raised.</summary>
	public event Func<YieldRequest, Task>? YieldRequested
	{
		add
		{
			if (_inner is ISharedAppendStorage shared)
			{
				shared.YieldRequested += value;
			}
		}
		remove
		{
			if (_inner is ISharedAppendStorage shared)
			{
				shared.YieldRequested -= value;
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

	public Task AppendAsync(Event item, CancellationToken cancellationToken = default)
		=> AppendAsync(item, null, cancellationToken);

	Task AppendAsync(Event item, AppendProgress? progress, CancellationToken cancellationToken)
		=> AppendOutsideClearAsync(item is StreamSnapshotEvent, () => AppendOneAsync(item, progress, cancellationToken), cancellationToken);

	async Task AppendOneAsync(Event item, AppendProgress? progress, CancellationToken cancellationToken)
	{
		RequireStream(item);
		await SeedAsync(item.StreamId, cancellationToken);
		Event[] batch = [item];
		await AppendStampedAsync(item.StreamId, batch, [Stamp(item, _sequencer)], progress, () => _inner.AppendAsync(item, cancellationToken));
	}

	public Task AppendBatchAsync(IEnumerable<Event> items, CancellationToken cancellationToken = default)
		=> AppendBatchAsync(items, null, cancellationToken);

	Task IEventLog.AppendBatchAsync(IEnumerable<Event> items, AppendProgress progress, CancellationToken cancellationToken)
		=> AppendBatchAsync(items, progress, cancellationToken);

	/// <summary>Appends, and marks <paramref name="progress"/> as stored before any listener hears of the events.</summary>
	async Task AppendBatchAsync(IEnumerable<Event> items, AppendProgress? progress, CancellationToken cancellationToken)
	{
		var batch = items as IReadOnlyList<Event> ?? items.ToArray(); // stamped before and resolved after the insert: two passes
		if (batch.Count == 1)
		{
			await AppendAsync(batch[0], progress, cancellationToken);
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
			await AppendOutsideClearAsync(refills: false, () => AppendRunAsync(streamId, batch, progress, cancellationToken), cancellationToken);
		}
		else if (progress is not null)
		{
			progress.IsStored = true; // no events: nothing is left unstored
		}
	}

	async Task AppendRunAsync(Guid streamId, IReadOnlyList<Event> batch, AppendProgress? progress, CancellationToken cancellationToken)
	{
		await SeedAsync(streamId, cancellationToken);
		var stamps = new Guid[batch.Count];
		for (var i = 0; i < batch.Count; i++)
		{
			stamps[i] = Stamp(batch[i], _sequencer);
		}
		await AppendStampedAsync(streamId, batch, stamps, progress, () => _inner.AppendBatchAsync(batch, cancellationToken));
	}

	/// <summary>Runs the insert and marks the append stored before the listeners run; its stamps are resolved whatever happens, committed only when it returned.</summary>
	async Task AppendStampedAsync(Guid streamId, IEnumerable<Event> batch, Guid[] stamps, AppendProgress? progress, Func<Task> insert)
	{
		var committed = false;
		try
		{
			await insert();
			committed = true;
			if (progress is not null)
			{
				progress.IsStored = true;
			}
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
