using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Synqra.AppendStorage;
using Synqra.BinarySerializer;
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

	/// <summary>The state store refuses to clear the cursors: the caller gets the store's own exception, and nothing is wiped.</summary>
	[Test]
	public async Task A_refused_force_resync_wipes_nothing()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var held = log.Count;
		remembered.Refuses = true;

		var refusal = await Assert.ThrowsAsync<IOException>(async () => await client.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync());

		await Assert.That(refusal).IsSameReferenceAs(remembered.Refusal);
		await Assert.That(log.Count).IsEqualTo(held);
		await client.Host.StopAsync();
	}

	/// <summary>After a refused try the page goes on syncing, its cursors are saved again, and the next try wipes and loses no edit.</summary>
	[Test]
	public async Task A_refused_force_resync_leaves_the_run_going_and_can_be_tried_again()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var replication = client.Host.Services.GetRequiredService<IEventReplicationService>();
		remembered.Refuses = true;
		await Assert.ThrowsAsync<IOException>(async () => await replication.ClearLocalStorageAsync());
		remembered.Refuses = false;

		var held = await ReadIdsAsync(log);
		client.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written while it is tried again" });
		await WaitUntilAsync(() => Task.FromResult(log.Count > held.Count), "the write is in the local log");
		var written = (await ReadIdsAsync(log)).Except(held).ToArray();
		nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "from another device" });
		await WaitUntilAsync(async () => (await ReadIdsAsync(nodeMaster.Events)).SetEquals(await ReadIdsAsync(log)), "both writes are exchanged");
		await WaitUntilAsync(() => Task.FromResult(remembered.Saved!.ServerWatermark == replication.ServerWatermark && remembered.Saved.LastEventIdFromMe != default), "the cursors are saved again");
		await Assert.That(client.StoreContext.IsOnline()).IsTrue();

		await WaitUntilAsync(async () =>
		{
			try
			{
				await replication.ClearLocalStorageAsync();
			}
			catch (InvalidOperationException ex)
			{
				EmergencyLog.Default.LogInformation(ex, "tried again: the write is not answered yet");
			}
			return log.Count == 0;
		}, "a later try wipes the log");
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid));
		await Assert.That((await ReadIdsAsync(nodeMaster.Events)).IsSupersetOf(written)).IsTrue().Because("the master holds the write");
		await client.Host.StopAsync();
	}

	/// <summary>The server is gone and the user writes on after a refused try: the next try, whose save lands, does not wipe the write.</summary>
	[Test]
	public async Task A_later_try_does_not_wipe_an_edit_the_server_has_not_answered()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var replication = client.Host.Services.GetRequiredService<IEventReplicationService>();
		remembered.Refuses = true;
		await Assert.ThrowsAsync<IOException>(async () => await replication.ClearLocalStorageAsync());
		remembered.Refuses = false;
		await nodeMaster.Host.StopAsync();
		await WaitUntilAsync(() => Task.FromResult(!client.StoreContext.IsOnline()), "the client is offline");
		var held = log.Count;
		client.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written offline" });
		await WaitUntilAsync(() => Task.FromResult(log.Count > held), "the write is in the local log");
		var written = log.Count;
		await Task.Delay(300); // the write's own notice to the replicator follows its append

		await Assert.ThrowsAsync<InvalidOperationException>(async () => await replication.ClearLocalStorageAsync());

		await Assert.That(log.Count).IsEqualTo(written);
		await client.Host.StopAsync();
	}

	/// <summary>The server refused the edit for good: that is an answer too, so it does not hold a later try back.</summary>
	[Test]
	public async Task An_edit_the_server_refused_does_not_hold_a_later_try_back()
	{
		var streamId = Guid.NewGuid();
		var guard = new SwitchedGuard();
		var nodeMaster = await StartMasterWithItemsAsync(streamId, guard);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var replication = client.Host.Services.GetRequiredService<IEventReplicationService>();
		remembered.Refuses = true;
		await Assert.ThrowsAsync<IOException>(async () => await replication.ClearLocalStorageAsync());
		remembered.Refuses = false;
		guard.Refuses = true;
		var held = log.Count;
		var refusals = 0;
		replication.EventSettled += verdict => Interlocked.Increment(ref refusals);
		client.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "refused by the server" });
		await WaitUntilAsync(() => Task.FromResult(log.Count > held && refusals == log.Count - held), "every event of the write is answered");
		await Task.Delay(300); // the write's own notice to the replicator may follow the answer

		await replication.ClearLocalStorageAsync();

		await Assert.That(log.Count).IsEqualTo(0);
		await client.Host.StopAsync();
	}

	/// <summary>The run goes on during the wipe: what arrives then moves no saved cursor, which would outlive the log.</summary>
	[Test]
	public async Task No_cursor_is_saved_while_the_log_is_wiped()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		log.Cleared = async () =>
		{
			nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "arrives during the wipe" });
			await WaitUntilAsync(() => Task.FromResult(log.Count > 0), "it arrives");
			await Task.Delay(300); // its cursor would be saved by now
		};

		await client.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();

		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid));
		await client.Host.StopAsync();
	}

	/// <summary>A save of the run is still under way when the resync starts, in a store that does not order its saves: it does not land last.</summary>
	[Test]
	public async Task A_save_under_way_does_not_put_the_old_cursors_back()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		remembered.Saving = async state =>
		{
			if (state.ServerWatermark != default)
			{
				underWay.TrySetResult();
				await release.Task;
			}
		};
		nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "its cursor is being saved" });
		await underWay.Task.WaitAsync(TimeSpan.FromMilliseconds(PropagationTimeoutMs));

		var resync = client.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();
		await Task.Delay(300); // a resync that does not wait for the save is over by now
		release.SetResult();
		await resync;
		await Task.Delay(300); // the late save, if any

		await Assert.That(log.Count).IsEqualTo(0);
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid));
		await client.Host.StopAsync();
	}

	/// <summary>An event arrives and one is written here while the cursors are being cleared: the next run holds the first, and the second is not wiped.</summary>
	[Test]
	public async Task Nothing_is_lost_that_comes_while_the_cursors_are_cleared()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var replication = client.Host.Services.GetRequiredService<IEventReplicationService>();
		var written = new HashSet<Guid>();
		remembered.Saving = async state =>
		{
			if (state.ServerWatermark == default)
			{
				remembered.Saving = null;
				var before = log.Count;
				nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "from another device" });
				await WaitUntilAsync(() => Task.FromResult(log.Count > before), "it arrives");
				before = log.Count;
				var known = await ReadIdsAsync(log);
				client.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written here" });
				await WaitUntilAsync(() => Task.FromResult(log.Count > before), "the write is in the local log");
				written.UnionWith((await ReadIdsAsync(log)).Except(known));
			}
		};

		await WaitUntilAsync(async () =>
		{
			try
			{
				await replication.ClearLocalStorageAsync();
			}
			catch (InvalidOperationException ex)
			{
				EmergencyLog.Default.LogInformation(ex, "tried again: the write is not answered yet");
			}
			return log.Count == 0;
		}, "the resync wipes the log");
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid));
		var held = await ReadIdsAsync(nodeMaster.Events);
		await Assert.That(written).IsNotEmpty();
		await Assert.That(held.IsSupersetOf(written)).IsTrue().Because("the write reached the master before the wipe");

		client = await RestartClientAsync(client, nodeMaster, streamId, log, remembered);
		await WaitUntilAsync(async () => (await ReadIdsAsync(log)).SetEquals(held), "the next run holds everything");
		await client.Host.StopAsync();
	}

	/// <summary>The log's own wipe fails: the page goes on syncing, and the next try wipes.</summary>
	[Test]
	public async Task A_failed_wipe_leaves_the_run_going_and_can_be_tried_again()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog { Clearing = () => throw new IOException("the wipe failed"), };
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var replication = client.Host.Services.GetRequiredService<IEventReplicationService>();
		await Assert.ThrowsAsync<IOException>(async () => await replication.ClearLocalStorageAsync());

		nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "from another device" });
		await WaitUntilAsync(async () => (await ReadIdsAsync(nodeMaster.Events)).SetEquals(await ReadIdsAsync(log)), "the client takes it");
		log.Clearing = null;
		await replication.ClearLocalStorageAsync();

		await Assert.That(log.Count).IsEqualTo(0);
		await client.Host.StopAsync();
	}

	/// <summary>
	/// The state store, apart from the log, refuses the resync's save, and the user writes on: before the reload, or after it while the
	/// store still refuses. Over a wiped log that write would let the next run resume from the old cursors, past items it does not hold.
	/// </summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task A_local_write_after_a_refused_force_resync_hides_nothing(bool afterReload)
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var client = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		remembered.Refuses = true;
		try
		{
			await client.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();
		}
		catch (IOException ex) when (ex == remembered.Refusal)
		{
			// Expected: A_refused_force_resync_wipes_nothing covers it; this test is about what the runs after it hold.
		}
		if (afterReload)
		{
			client = await RestartClientAsync(client, nodeMaster, streamId, log, remembered);
		}

		var before = log.Count;
		client.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written on" });
		await WaitUntilAsync(() => Task.FromResult(log.Count > before), "the write is in the local log");
		await StopClientAsync(client, log);
		remembered.Refuses = false;
		client = await StartClientAsync(nodeMaster, streamId, log, remembered);

		await WaitUntilAsync(async () => (await ReadIdsAsync(nodeMaster.Events)).SetEquals(await ReadIdsAsync(log)), "the client and the master hold the same events");
		await client.Host.StopAsync();
	}

	/// <summary>A crash between the two steps leaves the log with cleared cursors, never old cursors over a wiped log.</summary>
	[Test]
	public async Task A_force_resync_clears_the_saved_cursors_before_the_log()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var first = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		Guid? watermarkAtWipe = null;
		log.Clearing = () => watermarkAtWipe = remembered.Saved!.ServerWatermark;

		await first.Host.Services.GetRequiredService<IEventReplicationService>().ClearLocalStorageAsync();

		await Assert.That(watermarkAtWipe).IsEqualTo(default(Guid));
		await first.Host.StopAsync();
	}

	/// <summary>
	/// A log that cannot be listed at start is never wiped: it may hold edits the master never got. The run ends with the storage's
	/// own exception chained, the log and the saved cursors as they were; a later start over the log, readable again, goes on from them.
	/// </summary>
	[Test]
	public async Task A_log_that_cannot_be_listed_ends_the_run_and_keeps_the_log_and_the_cursors()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = await StartMasterWithItemsAsync(streamId);
		var log = new ClearableLog();
		var remembered = new RememberingStateStore();
		var first = await StartClientHoldingStreamAsync(nodeMaster, streamId, log, remembered);
		var held = log.Count;
		var cursors = remembered.Saved!;
		await StopClientAsync(first, log);
		var wiped = false;
		log.Clearing = () => wiped = true;
		log.IdsUnreadable = true;
		var saved = false;
		remembered.Saving = _ =>
		{
			saved = true;
			return Task.CompletedTask;
		};

		var second = await StartClientAsync(nodeMaster, streamId, log, remembered);
		var run = (EventReplicationService)second.Host.Services.GetRequiredService<IEventReplicationService>();
		var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await run.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)));

		await Assert.That(failure!.InnerException).IsTypeOf<InvalidDataException>().Because("the storage's own exception is chained, not retold");
		await Assert.That(wiped).IsFalse();
		await Assert.That(log.Count).IsEqualTo(held);
		await Assert.That(saved).IsFalse().Because("the saved cursors are not touched");
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(cursors.ServerWatermark);
		await StopClientAsync(second, log);
		remembered.Saving = null;

		log.IdsUnreadable = false;
		var third = await StartClientAsync(nodeMaster, streamId, log, remembered);
		nodeMaster.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "added while the client was down" });
		var now = await CountAsync(nodeMaster.Events);
		await WaitUntilAsync(() => Task.FromResult(log.Count == now), "a later start goes on from the kept log and cursors");
		await Assert.That(now).IsGreaterThan(held);
		await Assert.That(wiped).IsFalse();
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

	async Task<SynqraTestNode> StartMasterWithItemsAsync(Guid streamId, IInboundEventGuard? guard = null)
	{
		var master = new SynqraTestNode(streamId, builder =>
		{
			if (guard is not null)
			{
				builder.Services.AddSingleton(guard);
			}
		}, masterHost: true, useRealEndpoint: true);
		await master.Started;
		for (var i = 0; i < 4; i++)
		{
			master.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"task {i}" });
		}
		return master;
	}

	async Task<SynqraTestNode> StartClientHoldingStreamAsync(SynqraTestNode master, Guid streamId, ClearableLog log, RememberingStateStore states)
	{
		var client = await StartClientAsync(master, streamId, log, states);
		var held = await CountAsync(master.Events);
		await WaitUntilAsync(() => Task.FromResult(log.Count == held && states.Saved is { } saved && saved.ServerWatermark != default), "the client holds the stream");
		return client;
	}

	async Task<SynqraTestNode> RestartClientAsync(SynqraTestNode client, SynqraTestNode master, Guid streamId, ClearableLog log, RememberingStateStore states)
	{
		await StopClientAsync(client, log);
		return await StartClientAsync(master, streamId, log, states);
	}

	async Task StopClientAsync(SynqraTestNode client, ClearableLog log)
	{
		await client.Host.StopAsync();
		log.ReadBack(client.Host.Services.GetRequiredService<ISbxSerializerFactory>().CreateSerializer());
	}

	async Task<HashSet<Guid>> ReadIdsAsync(IAppendStorage<Event, (Guid, Guid)> log)
	{
		var ids = new HashSet<Guid>();
		await foreach (var ev in log.GetAllAsync())
		{
			ids.Add(ev.EventId);
		}
		return ids;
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

	/// <summary>Refuses every event of a peer once switched on.</summary>
	sealed class SwitchedGuard : IInboundEventGuard
	{
		public bool Refuses { get; set; }

		public ValueTask<string?> RefuseAsync(Event ev, CancellationToken cancellationToken = default) => ValueTask.FromResult(Refuses ? "refused" : null);
	}

	/// <summary>The host's state store, in memory: what a client saved is what its next run loads.</summary>
	sealed class RememberingStateStore : IEventReplicationStateStore
	{
		public EventReplicationState? Saved { get; private set; }

		/// <summary>Whether a save fails, as another tab's write of the same record makes it.</summary>
		public bool Refuses { get; set; }

		public int Refused { get; private set; }

		public IOException Refusal { get; } = new("the key is taken");

		/// <summary>Runs before each save takes effect; the store neither orders its saves nor minds a cancellation.</summary>
		public Func<EventReplicationState, Task>? Saving { get; set; }

		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(Saved is null ? null : Copy(Saved));

		public async Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			if (Refuses)
			{
				Refused++;
				throw Refusal;
			}
			var copy = Copy(state);
			if (Saving is { } saving)
			{
				await saving(copy);
			}
			Saved = copy;
		}

		EventReplicationState Copy(EventReplicationState state) => new() { MyNodeId = state.MyNodeId, LastEventIdFromMe = state.LastEventIdFromMe, ServerWatermark = state.ServerWatermark };
	}

	/// <summary>A client's local log in memory that can be wiped, as the browser's IndexedDB one can.</summary>
	sealed class ClearableLog : DurableLog, IClearableAppendStorage, IEventIdIndex
	{
		/// <summary>Whether the replicator's read of the log at start fails, as over a damaged record.</summary>
		public bool IdsUnreadable { get; set; }

		public async IAsyncEnumerable<Guid> EnumerateEventIdsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			if (IdsUnreadable)
			{
				throw new InvalidDataException("a record cannot be read");
			}
			await foreach (var ev in GetAllAsync(default, cancellationToken))
			{
				yield return ev.EventId;
			}
		}

		/// <summary>Replaces each event with what a store on disk gives the next run: its own copy, not the last run's objects.</summary>
		public void ReadBack(ISbxSerializer serializer)
		{
			var buffer = new byte[64 * 1024];
			lock (Events)
			{
				foreach (var (key, ev) in Events.ToArray())
				{
					var end = 0;
					serializer.Serialize<Event>(buffer, ref end, ev);
					var start = 0;
					var copy = serializer.Deserialize<Event>(buffer.AsSpan(0, end), ref start);
					copy.StreamId = key.Item1;
					copy.SequenceId = key.Item2;
					Events[key] = copy;
				}
			}
		}

		public Action? Clearing { get; set; }

		/// <summary>Runs once the events are gone, before the wipe returns.</summary>
		public Func<Task>? Cleared { get; set; }

		public async Task ClearAllAsync(CancellationToken cancellationToken = default)
		{
			Clearing?.Invoke();
			lock (Events)
			{
				Events.Clear();
			}
			if (Cleared is not null)
			{
				await Cleared();
			}
		}
	}

	/// <summary>A log keyed like a client's, in memory, with no way to wipe it.</summary>
	class DurableLog : IAppendStorage<Event, (Guid, Guid)>
	{
		protected SortedDictionary<(Guid, Guid), Event> Events { get; } = new(Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)));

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
