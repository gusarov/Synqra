using Synqra.AppendStorage;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>
/// A connecting client used to get nothing but future events (see
/// SynqraReplicationEndpointExtensions.cs's own remarks) — a brand-new device, a cleared
/// browser, or a second browser for the same account saw none of a stream's existing history.
/// These pin the fix: the master now replays a stream's full backlog (via the client's HELLO
/// cursor) to any (re)connecting client, keyed by what that specific client has already seen.
/// </summary>
internal class BacklogReplaySyncronizationTests : BaseTest
{
	// Matches the 30s online-wait budget (see WaitForOnlineAsync): under docker CPU contention a
	// node can spend most of that budget just connecting, so a tighter propagation window
	// occasionally lapses under load even though no event is dropped. Polling exits on first
	// success, so the happy path never waits the full budget.
	const int PropagationTimeoutMs = 30_000;

	[Test]
	public async Task Should_replay_existing_history_to_a_client_that_connects_after_the_data_already_exists()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true);
		await nodeMaster.Started;

		// Node A writes data and syncs it to the master BEFORE node C ever exists — the
		// scenario the old protocol silently failed: a client's history predates the
		// connecting client by definition, since it never even existed yet.
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		var collectionA = nodeA.StoreContext.GetCollection<SampleTaskModel>();
		var task = new SampleTaskModel { Subject = "Pre-existing task" };
		collectionA.Add(task);

		// Confirm it actually reached the master's own durable store before node C connects —
		// otherwise this test would pass by accident (a live-broadcast race, not a real
		// backlog replay).
		var sw = Stopwatch.StartNew();
		while (!await MasterHasEventForAsync(nodeMaster) && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		await Assert.That(await MasterHasEventForAsync(nodeMaster)).IsTrue();

		// Node C has never connected before — a cold ServerWatermark cursor, exactly
		// like a brand-new device or a cleared browser.
		var nodeC = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeC.Started;
		await WaitForOnlineAsync(nodeC);

		var collectionC = nodeC.StoreContext.GetCollection<SampleTaskModel>();
		sw = Stopwatch.StartNew();
		while (collectionC.Count < 1 && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		await Assert.That(collectionC).HasCount(1);
		await Assert.That(collectionC.First().Subject).IsEqualTo("Pre-existing task");
	}

#if NET10_0_OR_GREATER
	/// <summary>
	/// A client is caught up once the master answers its probe, which it reads only after the backlog: by then the log holds the
	/// whole stream. The HELLO's SubscriptionState, which comes before the backlog, never was such a mark.
	/// </summary>
	[Test]
	public async Task Should_report_caught_up_only_after_the_backlog_is_in()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		var collectionA = nodeA.StoreContext.GetCollection<SampleTaskModel>();
		for (var i = 0; i < 20; i++)
		{
			collectionA.Add(new SampleTaskModel { Subject = $"task {i}" });
		}
		await WaitUntilAsync(async () => await CountWhenSettledAsync(nodeMaster) >= 20, "A's writes reach the master");
		var total = await CountWhenSettledAsync(nodeMaster);

		var nodeC = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeC.Started;
		IEventReplicationService replicationC = nodeC.Host.Services.GetRequiredService<EventReplicationService>();
		var framesWhenCaughtUp = -1L;
		replicationC.StatusChanged += () =>
		{
			if (replicationC.IsCaughtUp)
			{
				framesWhenCaughtUp = replicationC.ConnectionFrames;
			}
		};
		await WaitUntilAsync(() => Task.FromResult(replicationC.IsCaughtUp), "C is caught up");
		var heldWhenCaughtUp = await CountEventsAsync(nodeC); // the reader stores what it read before it handles the CaughtUp

		await Assert.That(framesWhenCaughtUp).IsEqualTo(total);
		await Assert.That(heldWhenCaughtUp).IsEqualTo(total);
		await Assert.That(replicationC.ServerWatermark).IsNotEqualTo(Guid.Empty);
	}

	/// <summary>
	/// A cold client that asks for a snapshot (HELLO kind 4) from a master that serves none is declined and gets the ordinary
	/// backlog, the same history a kind 3 client gets (plans/snapshot.md §1).
	/// </summary>
	[Test]
	public async Task Should_decline_a_snapshot_and_replay_the_backlog_instead()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "before the cold client" });
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) > 0, "the write reaches the master");

		var nodeC = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port, HelloKind = ReplicationHelloKind.SubscribeToSnapshot };
		await nodeC.Started;
		await WaitForOnlineAsync(nodeC);
		var collectionC = nodeC.StoreContext.GetCollection<SampleTaskModel>();
		await WaitUntilAsync(() => Task.FromResult(collectionC.Count == 1), "C holds the task from the backlog");

		await Assert.That(collectionC.First().Subject).IsEqualTo("before the cold client");
	}

	// Only the real endpoint (net10) sends watermarks; on older targets the test node falls back to a master that does not.
	/// <summary>
	/// A client that remembers the server's watermark (docs/model.md §9) resumes with the delta: on its next run, with its
	/// own log and state, the history it holds is not sent again, only what the stream committed after it.
	/// </summary>
	[Test]
	public async Task Should_resume_from_the_remembered_watermark_with_the_delta_only()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "first" });
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) > 0, "the first write reaches the master");

		// C syncs the whole stream, remembers where it got to, and its run ends.
		var remembered = new RecordingStateStore();
		var nodeC = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeC.Started;
		await WaitForOnlineAsync(nodeC);
		await WaitUntilAsync(() => Task.FromResult(nodeC.StoreContext.GetCollection<SampleTaskModel>().Count == 1), "C holds the first task");
		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.ServerWatermark != default), "C persisted a watermark");
		var logC = await EndRunAsync(nodeC);
		var afterC = await CountEventsAsync(nodeMaster);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "second" });
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) > afterC, "the second write reaches the master");
		var delta = await CountWhenSettledAsync(nodeMaster) - afterC; // the write is two events: counted once both have landed

		// D is C's next run: C's log and C's state. It holds both tasks and was sent only the second write's events.
		var nodeD = NextRun(nodeMaster, streamId, logC, remembered.Saved);
		await nodeD.Started;
		await WaitForOnlineAsync(nodeD);
		var collectionD = nodeD.StoreContext.GetCollection<SampleTaskModel>();
		await WaitUntilAsync(() => Task.FromResult(collectionD.Count == 2), "D holds both tasks");
		await Task.Delay(500); // nothing more may follow

		await Assert.That(collectionD.Select(t => t.Subject)).IsEquivalentTo(["first", "second"]);
		await Assert.That(FramesReceived(nodeD)).IsEqualTo(delta);
	}

	/// <summary>
	/// The watermark names an event the client already holds, so the resume starts after it: with the watermark on the
	/// first task's own event, the frames sent are exactly the events after it.
	/// </summary>
	[Test]
	public async Task Should_resume_after_the_watermark_not_at_it()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "first" });
		await WaitUntilAsync(async () => await FirstSequenceOfAsync<ComponentAddedEvent>(nodeMaster) != default, "the first task's event reaches the master");
		var atFirstTask = await FirstSequenceOfAsync<ComponentAddedEvent>(nodeMaster);

		var nodeC = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeC.Started;
		await WaitForOnlineAsync(nodeC);
		await WaitUntilAsync(() => Task.FromResult(nodeC.StoreContext.GetCollection<SampleTaskModel>().Count == 1), "C holds the first task");
		var logC = await EndRunAsync(nodeC);

		var afterC = await CountEventsAsync(nodeMaster);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "second" });
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) > afterC, "the second write reaches the master");
		await CountWhenSettledAsync(nodeMaster); // the write is two events: both land before they are counted
		var afterWatermark = 0;
		await foreach (var ev in nodeMaster.Events.ReadStreamAsync(streamId))
		{
			if (ev.SequenceId.CompareBigEndian(atFirstTask) > 0)
			{
				afterWatermark++;
			}
		}

		var nodeD = NextRun(nodeMaster, streamId, logC, new EventReplicationState { ServerWatermark = atFirstTask });
		await nodeD.Started;
		await WaitForOnlineAsync(nodeD);
		await WaitUntilAsync(() => Task.FromResult(nodeD.StoreContext.GetCollection<SampleTaskModel>().Count == 2), "D holds both tasks");
		await Task.Delay(500); // nothing more may follow

		await Assert.That(FramesReceived(nodeD)).IsEqualTo(afterWatermark);
	}

	/// <summary>
	/// A client whose run ends in the middle of a backlog replay resumes where it stopped, never past events it has not
	/// received. Prod 2026-10-22: every backlog frame carried the watermark taken at connect, the browser persisted it on
	/// the first frame, a reload mid-replay then asked for the delta after the tail, and the events in between (47 nodes
	/// written through the MCP connector) never came again.
	/// </summary>
	/// <summary>
	/// A backlog is stored in runs: an append per event (two IndexedDB transactions each in a browser) held a warm tab to ~140 events a
	/// second on prod, six minutes for a 50k-event backlog (Quotaly WI 525). Every event still lands, once.
	/// </summary>
	[Test]
	public async Task Should_store_a_backlog_in_runs_not_one_event_at_a_time()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		var collectionA = nodeA.StoreContext.GetCollection<SampleTaskModel>();
		for (var i = 0; i < 150; i++)
		{
			collectionA.Add(new SampleTaskModel { Subject = $"task {i}" });
		}
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) >= 300, "A's writes reach the master");
		var total = await CountWhenSettledAsync(nodeMaster);

		var log = new RecordingLog();
		var nodeC = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log)) { Port = nodeMaster.Port };
		await nodeC.Started;
		IEventReplicationService replicationC = nodeC.Host.Services.GetRequiredService<EventReplicationService>();
		await WaitUntilAsync(() => Task.FromResult(replicationC.IsCaughtUp), "C is caught up");

		await Assert.That(log.Count).IsEqualTo(total);
		await Assert.That(log.Writes).IsLessThanOrEqualTo(total / 10).Because($"{total} events in {log.Writes} writes");
	}

	/// <summary>A client's log in memory that counts its writes: one per append, one per batch.</summary>
	sealed class RecordingLog : IAppendStorage<Event, (Guid, Guid)>
	{
		readonly SortedDictionary<(Guid, Guid), Event> _events = new(Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)));

		public int Writes { get; private set; }

		public int Count
		{
			get
			{
				lock (_events)
				{
					return _events.Count;
				}
			}
		}

		public Task AppendAsync(Event item, CancellationToken cancellationToken = default)
		{
			Writes++;
			Add(item);
			return Task.CompletedTask;
		}

		public Task AppendBatchAsync(IEnumerable<Event> items, CancellationToken cancellationToken = default)
		{
			Writes++;
			foreach (var item in items)
			{
				Add(item);
			}
			return Task.CompletedTask;
		}

		void Add(Event item)
		{
			lock (_events)
			{
				_events.Add((item.StreamId, item.SequenceId), item);
			}
		}

		public Task<Event> GetAsync((Guid, Guid) key, CancellationToken cancellationToken = default)
		{
			lock (_events)
			{
				return Task.FromResult(_events[key]);
			}
		}

		public async IAsyncEnumerable<Event> GetAllAsync((Guid, Guid) from = default, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			List<Event> after;
			lock (_events)
			{
				after = [.. _events.Where(e => from == default || _events.Comparer.Compare(e.Key, from) > 0).Select(e => e.Value)];
			}
			foreach (var ev in after)
			{
				await Task.Yield();
				yield return ev;
			}
		}

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	[Test]
	public async Task Should_resume_an_interrupted_replay_without_a_hole()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		for (var i = 0; i < 20; i++)
		{
			nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"task {i}" });
		}
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) >= 20, "the writes reach the master");
		var total = await CountWhenSettledAsync(nodeMaster);

		// C's run ends once a watermark is persisted: the state stops there, while the log may run on past it until the stop.
		// Runs of five: the whole backlog would otherwise be stored as one run before the first save.
		var interrupted = new InterruptingStateStore();
		var nodeC = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(interrupted)) { Port = nodeMaster.Port, ReceivedRunLimit = 5, };
		await nodeC.Started;
		await interrupted.FirstWatermarkSave.Task.WaitAsync(TimeSpan.FromMilliseconds(PropagationTimeoutMs));
		var logC = await EndRunAsync(nodeC);
		var watermark = interrupted.Saved!.ServerWatermark;
		var afterWatermark = 0;
		await foreach (var ev in nodeMaster.Events.ReadStreamAsync(streamId))
		{
			if (ev.SequenceId.CompareBigEndian(watermark) > 0)
			{
				afterWatermark++;
			}
		}
		await Assert.That(afterWatermark).IsGreaterThan(0).Because("the run ended mid-replay");

		// D is C's next run: C's log and C's state. It must end up with the whole stream, sent what follows the persisted watermark only.
		var nodeD = NextRun(nodeMaster, streamId, logC, interrupted.Saved);
		await nodeD.Started;
		await WaitForOnlineAsync(nodeD);
		await WaitUntilAsync(async () => await CountEventsAsync(nodeD) == total, "D holds every event of the stream");
		await Task.Delay(500); // nothing more may follow

		await Assert.That(FramesReceived(nodeD)).IsEqualTo(afterWatermark);
	}

	/// <summary>The master's event count once two reads half a second apart agree: the writes in flight have landed.</summary>
	async Task<int> CountWhenSettledAsync(SynqraTestNode master)
	{
		var count = await CountEventsAsync(master);
		var settled = false;
		while (!settled)
		{
			await Task.Delay(500);
			var again = await CountEventsAsync(master);
			settled = again == count;
			count = again;
		}
		return count;
	}

	/// <summary>
	/// Records like <see cref="RecordingStateStore"/> up to the first save that carries a server watermark, then persists nothing more and
	/// holds every save until the run is cancelled. Any task may save first: the send loop's save carries the watermark the reader just stored.
	/// </summary>
	sealed class InterruptingStateStore : IEventReplicationStateStore
	{
		public TaskCompletionSource FirstWatermarkSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public EventReplicationState? Saved { get; private set; }

		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult<EventReplicationState?>(null);

		public async Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			lock (FirstWatermarkSave)
			{
				if (!FirstWatermarkSave.Task.IsCompleted)
				{
					Saved = new() { MyNodeId = state.MyNodeId, LastEventIdFromMe = state.LastEventIdFromMe, ServerWatermark = state.ServerWatermark };
					if (state.ServerWatermark != default)
					{
						FirstWatermarkSave.TrySetResult();
					}
				}
			}
			if (FirstWatermarkSave.Task.IsCompleted)
			{
				// Held on the run's own token: the stop that ends the run releases it. A hold that ignored it kept the host's stop
				// waiting out its 30 s shutdown timeout, since the service now awaits its reader.
				await Task.Delay(Timeout.Infinite, cancellationToken);
			}
		}
	}

	const string LogFileKey = "Storage:JsonLinesStorage:FileName";

	/// <summary>Stops a client node and returns where its local log is, for its next run.</summary>
	async Task<string> EndRunAsync(SynqraTestNode node)
	{
		var logFile = node.Host.Services.GetRequiredService<IConfiguration>()[LogFileKey] ?? throw new InvalidOperationException("The node has no JSON-lines log file.");
		await node.Host.StopAsync();
		await ((IAsyncDisposable)node.Host).DisposeAsync(); // closes the log file, as a closed tab would
		return logFile;
	}

	/// <summary>A client node's next run: the previous run's log file, read afresh, and its replication state.</summary>
	SynqraTestNode NextRun(SynqraTestNode master, Guid streamId, string logFile, EventReplicationState? state)
		=> new(streamId, builder =>
		{
			builder.Configuration[LogFileKey] = logFile;
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(state));
		}) { Port = master.Port };

	long FramesReceived(SynqraTestNode node) => node.Host.Services.GetRequiredService<EventReplicationService>().FramesReceived;

	async Task<Guid> FirstSequenceOfAsync<TEvent>(SynqraTestNode master)
		where TEvent : Event
	{
		var sequence = Guid.Empty;
		await foreach (var ev in master.Events.GetAllAsync())
		{
			if (sequence == Guid.Empty && ev is TEvent)
			{
				sequence = ev.SequenceId;
			}
		}
		return sequence;
	}
#endif

	async Task<int> CountEventsAsync(SynqraTestNode master)
	{
		var count = 0;
		await foreach (var _ in master.Events.GetAllAsync())
		{
			count++;
		}
		return count;
	}

	async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
	{
		var sw = Stopwatch.StartNew();
		while (!await condition() && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		await Assert.That(await condition()).IsTrue().Because($"timed out waiting until {what}");
	}

	/// <summary>The host's state store, in memory: what a client saved is what its next run loads.</summary>
	sealed class RecordingStateStore(EventReplicationState? remembered = null) : IEventReplicationStateStore
	{
		public EventReplicationState? Saved { get; private set; } = remembered;

		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(Saved is null ? null : Copy(Saved));

		public Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			Saved = Copy(state);
			return Task.CompletedTask;
		}

		EventReplicationState Copy(EventReplicationState state) => new() { MyNodeId = state.MyNodeId, LastEventIdFromMe = state.LastEventIdFromMe, ServerWatermark = state.ServerWatermark };
	}

	static async Task<bool> MasterHasEventForAsync(SynqraTestNode master)
	{
		await foreach (var _ in master.Events.GetAllAsync())
		{
			return true;
		}
		return false;
	}

	static async Task WaitForOnlineAsync(SynqraTestNode node)
	{
		var sw = Stopwatch.StartNew();
		while (!node.StoreContext.IsOnline())
		{
			if (sw.ElapsedMilliseconds > 30_000 && !Debugger.IsAttached)
			{
				throw new TimeoutException("Node did not come online within 30s");
			}
			await Task.Delay(100);
		}
	}
}
