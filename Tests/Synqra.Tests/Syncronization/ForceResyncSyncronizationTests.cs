using Microsoft.Extensions.DependencyInjection;
using Synqra.AppendStorage;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>
/// A Force Resync empties the client's local log and its cursors, so the next start replays the whole stream. It used to
/// keep the log (the event log the client holds did not pass the wipe on to its storage) and, while the page ran on, to
/// persist a server watermark again: the reload resumed near the tail and a hole in the log was never filled (WI 487).
/// </summary>
internal class ForceResyncSyncronizationTests : BaseTest
{
	const int PropagationTimeoutMs = 30_000;

	[Test]
	public async Task A_force_resync_empties_the_local_log_and_its_cursors()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true);
		await nodeMaster.Started;
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(remembered);
		}) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "before the resync" });
		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastEventIdFromMe != default), "the write is acknowledged");

		await nodeA.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();

		await Assert.That(log.Count).IsEqualTo(0).Because("the local log is wiped, not only the cursors");
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid));
		await Assert.That(remembered.Saved!.LastEventIdFromMe).IsEqualTo(default(Guid));
	}

	/// <summary>The state store refuses the last save (another tab wrote the record): the log is wiped already, so the resync goes on.</summary>
	[Test]
	public async Task A_force_resync_whose_last_save_is_refused_still_succeeds()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true);
		await nodeMaster.Started;
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(remembered);
		}) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "before the resync" });
		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastEventIdFromMe != default), "the write is acknowledged");
		remembered.Refuses = true;

		await nodeA.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();

		await Assert.That(log.Count).IsEqualTo(0);
		await Assert.That(remembered.Refused).IsGreaterThan(0).Because("the last save was tried");
	}

	/// <summary>
	/// The state store is apart from the log and refuses the resync's last save, so the old cursors stay. The next run stores the first
	/// event and ends before any save of its own lands. The run after that takes the whole stream: it does not resume from the old cursors.
	/// </summary>
	[Test]
	public async Task Cursors_a_refused_resync_left_are_not_resumed_from_later()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var first = await StartClientAsync(nodeMaster, streamId, log, remembered);
		await WaitForOnlineAsync(first);
		for (var i = 0; i < 4; i++)
		{
			nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"task {i}" });
		}
		var held = await CountAsync(nodeMaster.Events);
		await WaitUntilAsync(() => Task.FromResult(log.Count == held && remembered.Saved?.ServerWatermark != default), "the first run holds the stream");
		remembered.Refuses = true;
		await first.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();
		await first.Host.StopAsync();
		await Assert.That(remembered.Saved!.ServerWatermark).IsNotEqualTo(default(Guid)).Because("the old cursors stayed");

		remembered.Refuses = false;
		remembered.RefusesCursors = true;
		log.Capacity = 1;
		var second = await StartClientAsync(nodeMaster, streamId, log, remembered);
		await WaitUntilAsync(() => Task.FromResult(log.Count == 1), "the second run stores the first event only");
		await second.Host.StopAsync();

		remembered.RefusesCursors = false;
		log.Capacity = int.MaxValue;
		var third = await StartClientAsync(nodeMaster, streamId, log, remembered);
		await WaitUntilAsync(() => Task.FromResult(log.Count == held), "the third run holds the whole stream");
		await third.Host.StopAsync();
	}

	/// <summary>While the store refuses to let go of the old cursors, the run takes no event; once it does, the run goes on by itself.</summary>
	[Test]
	public async Task A_run_on_an_empty_log_takes_nothing_before_the_old_cursors_are_cleared()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "held by the master" });
		var held = await CountAsync(nodeMaster.Events);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		await remembered.SaveAsync(streamId, new EventReplicationState { ServerWatermark = Guid.CreateVersion7(), LastEventIdFromMe = Guid.CreateVersion7() });
		remembered.Refuses = true;
		var client = await StartClientAsync(nodeMaster, streamId, log, remembered);

		await WaitUntilAsync(() => Task.FromResult(remembered.Refused > 1), "the save is tried again");
		await Assert.That(log.Count).IsEqualTo(0).Because("no event is taken over the old cursors");
		remembered.Refuses = false;
		await WaitUntilAsync(() => Task.FromResult(log.Count == held), "the run goes on once they are cleared");
		await client.Host.StopAsync();
	}

	async Task<SynqraTestNode> StartClientAsync(SynqraTestNode master, Guid streamId, ClearableLog log, IEventReplicationStateStore states)
	{
		var node = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton(states);
		}) { Port = master.Port, HelloKind = ReplicationHelloKind.SubscribeTo, RequestSnapshot = false, };
		await node.Started;
		return node;
	}

	[Test]
	public async Task Nothing_received_after_a_force_resync_is_stored()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true);
		await nodeMaster.Started;
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(remembered);
		}) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		var nodeB = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);

		await nodeA.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();
		nodeB.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written while A reloads" });
		await WaitUntilAsync(async () => await CountAsync(nodeMaster.Events) > 0, "B's write reaches the master");
		await Task.Delay(1000); // a push to A would have landed by now

		await Assert.That(log.Count).IsEqualTo(0).Because("the run ended with the wipe: the next start replays the stream");
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid)).Because("no watermark is persisted after the wipe");
	}

	[Test]
	public async Task A_log_passes_the_wipe_on_to_its_storage()
	{
		var stored = new ClearableLog();
		var log = new ClientEventLog(stored, new EventSequencer(Microsoft.Extensions.Options.Options.Create(new EventSequencerOptions())));
		var streamId = Guid.NewGuid();
		await log.AppendAsync(new ObjectDeletedEvent { EventId = Guid.CreateVersion7(), CommandId = Guid.NewGuid(), StreamId = streamId, TargetId = Guid.NewGuid(), TargetTypeId = Guid.NewGuid(), CollectionId = Guid.NewGuid() });

		var clearable = (object)log as IClearableAppendStorage;
		await Assert.That(clearable).IsNotNull().Because("the log a client holds must pass a wipe on");
		await clearable!.ClearAllAsync();

		await Assert.That(stored.Count).IsEqualTo(0);
	}

	[Test]
	public async Task A_log_over_a_durable_store_refuses_the_wipe()
	{
		var log = new ServerEventLog(new DurableLog(), new EventSequencer(Microsoft.Extensions.Options.Options.Create(new EventSequencerOptions())));

		var clearable = (object)log as IClearableAppendStorage;
		await Assert.That(clearable).IsNotNull();
		await Assert.ThrowsAsync<NotSupportedException>(async () => await clearable!.ClearAllAsync());
	}

	async Task<int> CountAsync(IEventLog log)
	{
		var count = 0;
		await foreach (var _ in log.GetAllAsync())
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

	async Task WaitForOnlineAsync(SynqraTestNode node)
	{
		var sw = Stopwatch.StartNew();
		while (!node.StoreContext.IsOnline())
		{
			if (sw.ElapsedMilliseconds > PropagationTimeoutMs && !Debugger.IsAttached)
			{
				throw new TimeoutException("Node did not come online within 30s");
			}
			await Task.Delay(100);
		}
	}

	/// <summary>The host's state store, in memory: what a client saved is what its next run loads.</summary>
	sealed class RememberingStateStore : IEventReplicationStateStore
	{
		public EventReplicationState? Saved { get; private set; }

		/// <summary>Whether a save fails, as another tab's write of the same record makes it.</summary>
		public bool Refuses { get; set; }

		/// <summary>Whether a save that names a place in the stream fails, while one that clears the cursors lands.</summary>
		public bool RefusesCursors { get; set; }

		public int Refused { get; private set; }

		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(Saved is null ? null : Copy(Saved));

		public Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			if (Refuses || RefusesCursors && (state.ServerWatermark != default || state.LastEventIdFromMe != default))
			{
				Refused++;
				throw new InvalidOperationException("the key is taken");
			}
			Saved = Copy(state);
			return Task.CompletedTask;
		}

		EventReplicationState Copy(EventReplicationState state) => new() { MyNodeId = state.MyNodeId, LastEventIdFromMe = state.LastEventIdFromMe, ServerWatermark = state.ServerWatermark };
	}

	/// <summary>A client's local log in memory that can be wiped, as the browser's IndexedDB one can.</summary>
	sealed class ClearableLog : DurableLog, IClearableAppendStorage
	{
		public Task ClearAllAsync(CancellationToken cancellationToken = default)
		{
			lock (Events)
			{
				Events.Clear();
			}
			return Task.CompletedTask;
		}
	}

	/// <summary>A log keyed like a client's, in memory, with no way to wipe it.</summary>
	class DurableLog : IAppendStorage<Event, (Guid, Guid)>
	{
		protected SortedDictionary<(Guid, Guid), Event> Events { get; } = new(Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)));

		/// <summary>An append past this many events fails, as in a run that is cut short.</summary>
		public int Capacity { get; set; } = int.MaxValue;

		public int Count
		{
			get
			{
				lock (Events)
				{
					return Events.Count;
				}
			}
		}

		public Task AppendAsync(Event item, CancellationToken cancellationToken = default)
		{
			lock (Events)
			{
				if (Events.Count >= Capacity)
				{
					throw new IOException("the log is full");
				}
				Events.Add((item.StreamId, item.SequenceId), item);
			}
			return Task.CompletedTask;
		}

		public Task<Event> GetAsync((Guid, Guid) key, CancellationToken cancellationToken = default)
		{
			lock (Events)
			{
				return Task.FromResult(Events[key]);
			}
		}

		public async IAsyncEnumerable<Event> GetAllAsync((Guid, Guid) from = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			List<Event> after;
			lock (Events)
			{
				after = [.. Events.Where(e => from == default || Events.Comparer.Compare(e.Key, from) > 0).Select(e => e.Value)];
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
}
