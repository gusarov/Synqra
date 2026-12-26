using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Synqra.AppendStorage;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using System.Diagnostics;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>
/// A client's outbound cursor (LastEventIdFromMe) moves only when the master acknowledges an event, and whatever is
/// still unacknowledged is offered on connect without waiting for a new local write. Prod 2026-10-20: a browser wrote
/// 104 events into a socket whose server side had already died, marked them sent, and never offered them again.
/// </summary>
internal class OutboundCursorSyncronizationTests : BaseTest
{
	const int PropagationTimeoutMs = 30_000;
	const string LogFileKey = "Storage:JsonLinesStorage:FileName";

	[Test]
	public async Task The_cursor_moves_on_the_masters_acknowledgement()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true);
		await nodeMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "acknowledged" });

		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) > 0, "the write reaches the master");
		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastEventIdFromMe != default), "the cursor moves once the master acknowledges");
	}

	[Test]
	public async Task The_cursor_stays_when_the_master_does_not_acknowledge()
	{
		var streamId = Guid.NewGuid();
		var dyingMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, acknowledgeInbound: false);
		await dyingMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = dyingMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "stranded" });
		await Task.Delay(2000); // the frame is written and nothing comes back

		await Assert.That(await CountEventsAsync(dyingMaster)).IsEqualTo(0);
		await Assert.That(remembered.Saved?.LastEventIdFromMe ?? default).IsEqualTo(default(Guid)).Because("an event the master never acknowledged is not sent");
	}

	[Test]
	public async Task Unacknowledged_events_are_offered_on_connect_without_a_new_write()
	{
		var streamId = Guid.NewGuid();
		// A's first run writes into a dying master: its log holds the events, its cursor says none were acknowledged.
		var dyingMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, acknowledgeInbound: false);
		await dyingMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = dyingMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written while the master was dying" });
		await Task.Delay(1000);
		var logA = await EndRunAsync(nodeA);
		await Assert.That(await CountEventsAsync(dyingMaster)).IsEqualTo(0);

		// A's next run connects to a healthy master and writes nothing: the stranded events arrive on connect alone.
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeB = new SynqraTestNode(streamId, builder =>
		{
			builder.Configuration[LogFileKey] = logA;
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(remembered.Saved));
		}) { Port = nodeMaster.Port };
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);

		// Every event of A's first run is now in the master's log: nothing B wrote, since B wrote nothing.
		var stranded = await EventIdsAsync(nodeB.Events);
		await Assert.That(stranded.Count).IsGreaterThan(0);
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeMaster.Events)).IsSupersetOf(stranded), "the stranded events reach the healthy master with no new write");
	}

	/// <summary>The master stores slowly, so its answer comes after the client's send pass has saved the state: the answer is saved on its own.</summary>
	[Test]
	public async Task An_acknowledgement_after_the_send_pass_is_saved()
	{
		var streamId = Guid.NewGuid();
		var slow = new SlowLog();
		var nodeMaster = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(slow), masterHost: true); // it answers and echoes nothing: an echo would start a send pass, which saves too
		await nodeMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		var lastSettled = default(Guid);
		nodeA.Host.Services.GetRequiredService<EventReplicationService>().EventSettled += verdict => lastSettled = verdict.EventId;
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "answered late" });
		var written = default(Guid);
		await foreach (var ev in nodeA.Events.GetAllAsync())
		{
			written = ev.EventId;
		}
		await WaitUntilAsync(() => Task.FromResult(lastSettled == written), "the master answers the last event");
		await Task.Delay(1000); // no further send pass comes: nothing is written and the heartbeat is not due
		await Assert.That(remembered.Saved?.LastEventIdFromMe).IsEqualTo(written);
	}

	/// <summary>
	/// A client whose every event the master acknowledged reads none of its log on the next connect. Counted, not timed: a browser
	/// that lost the cursor's place walked its whole log (131,000 events, ~6 s) on every load, beside the page's own replay.
	/// </summary>
	[Test]
	public async Task A_reconnect_with_everything_acknowledged_examines_no_event()
	{
		const int Written = 50;
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port, HelloKind = ReplicationHelloKind.SubscribeTo, };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		for (var i = 0; i < Written; i++)
		{
			nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"acknowledged {i}" });
		}
		var written = await EventIdsAsync(nodeA.Events);
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeMaster.Events)).IsSupersetOf(written), "the master holds every write");
		var lastWritten = await nodeA.Events.GetAllAsync().LastAsync();
		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastSequenceFromMe == lastWritten.SequenceId), "the cursor reaches the last write");
		var logA = await EndRunAsync(nodeA);

		var nodeB = new SynqraTestNode(streamId, builder =>
		{
			builder.Configuration[LogFileKey] = logA;
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(remembered.Saved));
		}) { Port = nodeMaster.Port, HelloKind = ReplicationHelloKind.SubscribeTo, }; // names its stream, as a browser does: the loop reads from its place
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);
		await Task.Delay(1000); // the send loop's pass on connect

		var replication = nodeB.Host.Services.GetRequiredService<EventReplicationService>();
		await Assert.That(replication.EventsExamined).IsEqualTo(0).Because($"everything in the log ({written.Count} events) was acknowledged");
		await Assert.That(replication.FramesSent).IsEqualTo(0);
	}

	/// <summary>
	/// An event the master's log already holds is acknowledged, not applied again: after a restart the master's in-memory
	/// set is empty, and prod 2026-10-22 applied such re-offers to the projection, which refused them (a facet in a slot
	/// already filled), so the client's cursor never moved and it offered them on every connect, forever.
	/// </summary>
	[Test]
	public async Task The_cursor_moves_for_an_event_the_masters_log_already_holds()
	{
		var streamId = Guid.NewGuid();
		var firstMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await firstMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = firstMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "held by the master" });
		var written = await EventIdsAsync(nodeA.Events);
		await WaitUntilAsync(async () => (await EventIdsAsync(firstMaster.Events)).IsSupersetOf(written), "the first master holds every event A wrote");
		var logA = await EndRunAsync(nodeA);
		var held = new List<Event>();
		await foreach (var ev in firstMaster.Events.GetAllAsync())
		{
			held.Add(ev);
		}

		// The master restarts: the same stored log, nothing in memory (its storage is filled below the log, so no commit is
		// reported and nothing is marked known), and a projection that refuses every apply since the state these events
		// produced is there already.
		var refusing = new RefusingProjection();
		var restartedMaster = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IProjection>(refusing), masterHost: true, useRealEndpoint: true);
		await restartedMaster.Started;
		var storedLog = restartedMaster.Host.Services.GetRequiredService<IAppendStorage<Event, (Guid, Guid)>>();
		var tail = default(Guid);
		foreach (var ev in held)
		{
			await storedLog.AppendAsync(ev);
			tail = ev.SequenceId.CompareBigEndian(tail) > 0 ? ev.SequenceId : tail;
		}

		// A's next run lost the acknowledgement (a cold outbound cursor) but holds the tail: no backlog comes down, and every event goes up again.
		var offeredAgain = new RecordingStateStore(new EventReplicationState { MyNodeId = remembered.Saved!.MyNodeId, ServerWatermark = tail, LastEventIdFromMe = default });
		var nodeB = new SynqraTestNode(streamId, builder =>
		{
			builder.Configuration[LogFileKey] = logA;
			builder.Services.AddSingleton<IEventReplicationStateStore>(offeredAgain);
		}) { Port = restartedMaster.Port };
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);
		var lastOffered = default(Guid);
		await foreach (var ev in nodeB.Events.GetAllAsync())
		{
			lastOffered = ev.EventId;
		}

		await WaitUntilAsync(() => Task.FromResult(offeredAgain.Saved?.LastEventIdFromMe == lastOffered), "the restarted master acknowledges what its log already holds");
		await Assert.That(refusing.Applied).IsEqualTo(0).Because("an event the log holds is never applied again");
	}

	/// <summary>
	/// An event the master's projection refuses will never be in its log: the master says so (EventRejected) and the
	/// client's cursor moves past it, so it is not offered again on every connect (prod 2026-10-22: ~100 refused applies
	/// per connect under the broadcast gate).
	/// </summary>
	[Test]
	public async Task The_cursor_moves_past_an_event_the_master_refuses()
	{
		var streamId = Guid.NewGuid();
		var refusing = new RefusingProjection();
		var nodeMaster = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IProjection>(refusing), masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "refused by the master" });
		var lastWritten = default(Guid);
		await foreach (var ev in nodeA.Events.GetAllAsync())
		{
			lastWritten = ev.EventId;
		}

		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastEventIdFromMe == lastWritten), "the cursor moves past what the master refused");
		await Assert.That(refusing.Applied).IsGreaterThan(0).Because("the master tried and refused");
		await Assert.That(await CountEventsAsync(nodeMaster)).IsEqualTo(0).Because("a refused event is not in the master's log");
	}

	/// <summary>
	/// The master marked a peer's event seen before its log stored it: a store that failed left the event unacknowledged, and the
	/// resend was acknowledged as a duplicate, never stored. Now the failed store ends the connection, the resend is stored, and
	/// the projection that already applied it is not asked again (a real one refuses a repeat: a facet in a filled slot).
	/// </summary>
	[Test]
	public async Task A_resend_after_a_failed_store_is_stored_exactly_once()
	{
		var streamId = Guid.NewGuid();
		var failingOnce = new FailingOnceLog();
		var onceOnly = new OnceOnlyProjection();
		var nodeMaster = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(failingOnce);
			builder.Services.AddSingleton<IProjection>(onceOnly);
		}, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "the first store fails" });
		var written = new List<Guid>();
		await foreach (var ev in nodeA.Events.GetAllAsync())
		{
			written.Add(ev.EventId);
		}

		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastEventIdFromMe == written[^1]), "the master acknowledges every event A wrote");
		await Assert.That(failingOnce.Failures).IsEqualTo(1).Because("the master's first store failed");
		var stored = await EventIdCountsAsync(nodeMaster.Events);
		foreach (var id in written)
		{
			await Assert.That(stored.GetValueOrDefault(id)).IsEqualTo(1).Because($"event {id} is stored exactly once");
		}
		await Assert.That(onceOnly.Repeats).IsEqualTo(0).Because("an event applied before its store failed is not applied again");
	}

	/// <summary>
	/// A guard that judges an event by the state it would change (Quotaly's DecisionAnswerGuard refuses an answer to a decision already
	/// answered) sees, on a resend after a failed store, the state that event itself applied. Asked again it refuses, the client undoes a
	/// change the master keeps, and the log never holds it. The resend is stored as it is, without the guards.
	/// </summary>
	[Test]
	public async Task A_resend_after_a_failed_store_is_not_asked_of_the_guards_again()
	{
		var streamId = Guid.NewGuid();
		var failingOnce = new FailingOnceLog();
		var onceOnly = new OnceOnlyProjection();
		var guard = new AppliedStateGuard(onceOnly);
		var nodeMaster = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(failingOnce);
			builder.Services.AddSingleton<IProjection>(onceOnly);
			builder.Services.AddSingleton<IInboundEventGuard>(guard);
		}, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);

		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "guarded, the first store fails" });
		var written = new List<Guid>();
		await foreach (var ev in nodeA.Events.GetAllAsync())
		{
			written.Add(ev.EventId);
		}

		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastEventIdFromMe == written[^1]), "the master answers every event A wrote");
		await Assert.That(failingOnce.Failures).IsEqualTo(1).Because("the master's first store failed");
		var stored = await EventIdCountsAsync(nodeMaster.Events);
		foreach (var id in written)
		{
			await Assert.That(stored.GetValueOrDefault(id)).IsEqualTo(1).Because($"event {id} is stored exactly once, never refused on its resend");
		}
		await Assert.That(guard.Refusals).IsEqualTo(0).Because("the resend of an applied event is not asked of the guards again");
	}

	/// <summary>An event the master holds is acknowledged when it comes again, never stored or applied twice.</summary>
	[Test]
	public async Task A_resend_of_a_stored_event_is_acknowledged_not_stored_again()
	{
		var streamId = Guid.NewGuid();
		var onceOnly = new OnceOnlyProjection();
		var nodeMaster = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IProjection>(onceOnly), masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "sent twice" });
		var written = await EventIdsAsync(nodeA.Events);
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeMaster.Events)).IsSupersetOf(written), "the master holds every event A wrote");
		var logA = await EndRunAsync(nodeA);
		var tail = default(Guid);
		await foreach (var ev in nodeMaster.Events.GetAllAsync())
		{
			tail = ev.SequenceId.CompareBigEndian(tail) > 0 ? ev.SequenceId : tail;
		}

		// A's next run lost the acknowledgement (a cold outbound cursor) but holds the tail: no backlog comes down, and every event goes up again.
		var offeredAgain = new RecordingStateStore(new EventReplicationState { MyNodeId = remembered.Saved!.MyNodeId, ServerWatermark = tail, LastEventIdFromMe = default });
		var nodeB = new SynqraTestNode(streamId, builder =>
		{
			builder.Configuration[LogFileKey] = logA;
			builder.Services.AddSingleton<IEventReplicationStateStore>(offeredAgain);
		}) { Port = nodeMaster.Port };
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);
		var lastOffered = default(Guid);
		await foreach (var ev in nodeB.Events.GetAllAsync())
		{
			lastOffered = ev.EventId;
		}

		await WaitUntilAsync(() => Task.FromResult(offeredAgain.Saved?.LastEventIdFromMe == lastOffered), "the master acknowledges the resend");
		await Assert.That(Replication(nodeB).FramesSent).IsGreaterThan(0).Because("B offered A's events again");
		var stored = await EventIdCountsAsync(nodeMaster.Events);
		foreach (var id in written)
		{
			await Assert.That(stored.GetValueOrDefault(id)).IsEqualTo(1).Because($"event {id} is stored once, its resend deduplicated");
		}
		await Assert.That(onceOnly.Repeats).IsEqualTo(0).Because("a resend of a stored event is not applied again");
	}

	[Test]
	public async Task A_client_does_not_echo_what_the_master_sent_it()
	{
		// Prod 2026-10-22: after a Force Resync the browser's cursor was empty, so it sent its whole received history back,
		// one frame and one ack per event, and the page stopped responding while it did.
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		for (var i = 0; i < 5; i++)
		{
			nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"history {i}" });
		}
		var history = await EventIdsAsync(nodeA.Events);
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeMaster.Events)).IsSupersetOf(history), "A's history reaches the master");

		var nodeB = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeB.Events)).IsSupersetOf(history), "the history reaches B");
		await Task.Delay(1000); // a send loop that echoes would have done so by now

		await Assert.That(Replication(nodeB).FramesSent).IsEqualTo(0).Because("B received the history; it must not send it back");
		nodeB.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "B's own write" });
		var own = (await EventIdsAsync(nodeB.Events)).Except(history).ToHashSet();
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeMaster.Events)).IsSupersetOf(own), "B's own write reaches the master");
		// The master may store a frame before B's send returns and counts it: wait for the count, then for anything more.
		await WaitUntilAsync(() => Task.FromResult(Replication(nodeB).FramesSent >= own.Count), "B counts the frames it sent");
		await Task.Delay(1000);
		await Assert.That(Replication(nodeB).FramesSent).IsEqualTo(own.Count).Because("only B's own events are sent");
	}

	[Test]
	public async Task A_client_does_not_echo_on_its_next_run_what_the_master_sent_it()
	{
		// pr1246 2026-10-27: 5326 events written over REST came down to an open page that wrote nothing, so its cursor never
		// passed them; the next page load sent them all back, and its warm load took 23 s instead of 1.5.
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		var remembered = new RecordingStateStore();
		var nodeB = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IEventReplicationStateStore>(remembered)) { Port = nodeMaster.Port };
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);

		for (var i = 0; i < 5; i++)
		{
			nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"written elsewhere {i}" });
		}
		var history = await EventIdsAsync(nodeA.Events);
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeB.Events)).IsSupersetOf(history), "the history reaches B while it is open");
		await Task.Delay(1000); // the cursor is saved as it moves
		var logB = await EndRunAsync(nodeB);

		var nextRun = new SynqraTestNode(streamId, builder =>
		{
			builder.Configuration[LogFileKey] = logB;
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(remembered.Saved));
		}) { Port = nodeMaster.Port };
		await nextRun.Started;
		await WaitForOnlineAsync(nextRun);
		await Task.Delay(1000); // a send loop that echoes would have done so by now

		await Assert.That(Replication(nextRun).FramesSent).IsEqualTo(0).Because("B's last run received the history; the next one must not send it back");
	}

	[Test]
	public async Task A_cursor_missing_from_the_log_does_not_stop_sending()
	{
		// The handoff of 2026-10-22: a kept state naming an event the local log no longer holds made the send loop skip
		// forever, so the owner's browser connected and sent nothing.
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var nodeA = new SynqraTestNode(streamId, builder => { }) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "first run" });
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeMaster.Events)).IsSupersetOf(await EventIdsAsync(nodeA.Events)), "A's first run reaches the master");
		var logA = await EndRunAsync(nodeA);

		var lost = new EventReplicationState { MyNodeId = Guid.NewGuid(), LastEventIdFromMe = Guid.NewGuid() }; // not in A's log
		var nodeB = new SynqraTestNode(streamId, builder =>
		{
			builder.Configuration[LogFileKey] = logA;
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(lost));
		}) { Port = nodeMaster.Port };
		await nodeB.Started;
		await WaitForOnlineAsync(nodeB);
		var before = await EventIdsAsync(nodeB.Events);

		nodeB.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written under a lost cursor" });
		var own = (await EventIdsAsync(nodeB.Events)).Except(before).ToHashSet();
		await Assert.That(own.Count).IsGreaterThan(0);
		await WaitUntilAsync(async () => (await EventIdsAsync(nodeMaster.Events)).IsSupersetOf(own), "the write reaches the master despite the lost cursor");
	}

	EventReplicationService Replication(SynqraTestNode node) => node.Host.Services.GetRequiredService<EventReplicationService>();

	/// <summary>
	/// A local write wakes the send loop, which used to read the whole local log again to find what follows the last sent
	/// event: seconds per click on a large stream (WI 487). After its first pass a run reads only what follows.
	/// </summary>
	[Test]
	public async Task A_local_write_reads_only_what_follows_the_last_sent_event()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true);
		await nodeMaster.Started;
		var log = new CountingLog();
		var nodeA = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log)) { Port = nodeMaster.Port };
		await nodeA.Started;
		await WaitForOnlineAsync(nodeA);
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "first" });
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) > 0, "the first write reaches the master");
		var afterFirst = await CountEventsAsync(nodeMaster);
		var fullReads = log.FullReads;

		for (var i = 0; i < 3; i++)
		{
			nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"more {i}" });
		}
		await WaitUntilAsync(async () => await CountEventsAsync(nodeMaster) >= afterFirst * 4, "the later writes reach the master");

		await Assert.That(log.FullReads).IsEqualTo(fullReads).Because("later writes read only what follows the last sent event");
	}

	/// <summary>
	/// A new connection offered again what follows the acknowledged event by reading the whole local log to find it: on a large
	/// browser log every connect cost a second full IndexedDB read and deserialization beside the page's own fold (2026-12-21:
	/// 100k events, 21.6 s waited, 14 s deserialized). It now reads from the acknowledged event's place in the log.
	/// </summary>
	[Test]
	public async Task A_reconnect_reads_only_what_follows_the_acknowledged_event()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true) { AnswersCatchUp = false }; // never caught up: A cuts and connects again every second
		await nodeMaster.Started;
		var log = new CountingLog();
		var remembered = new RecordingStateStore();
		var nodeA = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(remembered);
		}) { Port = nodeMaster.Port, CatchUpTimeout = TimeSpan.FromSeconds(1) };
		await nodeA.Started;
		nodeA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "acknowledged" });
		await WaitUntilAsync(() => Task.FromResult(remembered.Saved?.LastSequenceFromMe != default), "the master acknowledges, and the cursor knows its place in the log");
		var connections = nodeMaster.Connections;
		var fullReads = log.FullReads;

		await WaitUntilAsync(() => Task.FromResult(nodeMaster.Connections >= connections + 2), "A connects again, twice");

		await Assert.That(log.FullReads).IsEqualTo(fullReads).Because("a new connection reads only what follows the acknowledged event");
		var acknowledged = (await ReadEventsInOrderAsync(log)).Last();
		await Assert.That(remembered.Saved!.LastEventIdFromMe).IsEqualTo(acknowledged.EventId);
		await Assert.That(remembered.Saved.LastSequenceFromMe).IsEqualTo(acknowledged.SequenceId).Because("the next run starts there too");
	}

	async Task<List<Event>> ReadEventsInOrderAsync(CountingLog log)
	{
		var events = new List<Event>();
		await foreach (var ev in log.GetAllAsync())
		{
			events.Add(ev);
		}
		return events;
	}

	/// <summary>An in-memory local log, keyed like a client's, that counts reads from the start.</summary>
	sealed class CountingLog : IAppendStorage<Event, (Guid, Guid)>
	{
		readonly SortedDictionary<(Guid, Guid), Event> _events = new(Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)));

		public int FullReads { get; private set; }

		public Task AppendAsync(Event item, CancellationToken cancellationToken = default)
		{
			lock (_events)
			{
				_events.Add((item.StreamId, item.SequenceId), item);
			}
			return Task.CompletedTask;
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
				if (from == default)
				{
					FullReads++;
				}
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

	/// <summary>A master's log that takes its time to store.</summary>
	sealed class SlowLog : IAppendStorage<Event, (Guid, Guid)>
	{
		readonly CountingLog _inner = new();

		public async Task AppendAsync(Event item, CancellationToken cancellationToken = default)
		{
			await Task.Delay(300, cancellationToken);
			await _inner.AppendAsync(item, cancellationToken);
		}

		public Task<Event> GetAsync((Guid, Guid) key, CancellationToken cancellationToken = default) => _inner.GetAsync(key, cancellationToken);

		public IAsyncEnumerable<Event> GetAllAsync((Guid, Guid) from = default, CancellationToken cancellationToken = default) => _inner.GetAllAsync(from, cancellationToken);

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	/// <summary>A master's in-memory log whose first append fails, as a store whose write did not go through.</summary>
	sealed class FailingOnceLog : IAppendStorage<Event, (Guid, Guid)>
	{
		readonly SortedDictionary<(Guid, Guid), Event> _events = new(Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)));

		public int Failures { get; private set; }

		public Task AppendAsync(Event item, CancellationToken cancellationToken = default)
		{
			lock (_events)
			{
				if (Failures == 0)
				{
					Failures++;
					throw new IOException($"The store of event {item.EventId} failed.");
				}
				_events.Add((item.StreamId, item.SequenceId), item);
			}
			return Task.CompletedTask;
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

	/// <summary>A projection that refuses an event it applied before, as the Mongo projection refuses a facet for a filled slot.</summary>
	sealed class OnceOnlyProjection : IProjection
	{
		readonly HashSet<Guid> _applied = [];

		public int Repeats { get; private set; }

		public bool HasApplied(Guid eventId)
		{
			lock (_applied)
			{
				return _applied.Contains(eventId);
			}
		}

		Task Apply(Event ev)
		{
			lock (_applied)
			{
				if (!_applied.Add(ev.EventId))
				{
					Repeats++;
					throw new InvalidOperationException($"{ev.GetType().Name} {ev.EventId} was applied twice.");
				}
			}
			return Task.CompletedTask;
		}

		// IEventVisitor<EventVisitorContext>
		public Task BeforeVisitAsync(Event ev, EventVisitorContext ctx) => Task.CompletedTask;
		public Task AfterVisitAsync(Event ev, EventVisitorContext ctx) => Task.CompletedTask;
		public Task VisitAsync(ObjectPropertyChangedEvent ev, EventVisitorContext ctx) => Apply(ev);
		public Task VisitAsync(ObjectDeletedEvent ev, EventVisitorContext ctx) => Apply(ev);
		public Task VisitAsync(CommandCreatedEvent ev, EventVisitorContext ctx) => Apply(ev);
		public Task VisitAsync(ComponentAddedEvent ev, EventVisitorContext ctx) => Apply(ev);
		public Task VisitAsync(ComponentPropertyChangedEvent ev, EventVisitorContext ctx) => Apply(ev);
		public Task VisitAsync(ComponentDeletedEvent ev, EventVisitorContext ctx) => Apply(ev);

		// ICommandVisitor<CommandHandlerContext>
		public Task BeforeVisitAsync(Command cmd, CommandHandlerContext ctx) => Task.CompletedTask;
		public Task AfterVisitAsync(Command cmd, CommandHandlerContext ctx) => Task.CompletedTask;
		public Task VisitAsync(DeleteObjectCommand cmd, CommandHandlerContext ctx) => Task.CompletedTask;
		public Task VisitAsync(ChangeObjectPropertyCommand cmd, CommandHandlerContext ctx) => Task.CompletedTask;
		public Task VisitAsync(AddComponentCommand cmd, CommandHandlerContext ctx) => Task.CompletedTask;
		public Task VisitAsync(ChangeComponentPropertyCommand cmd, CommandHandlerContext ctx) => Task.CompletedTask;
		public Task VisitAsync(DeleteComponentCommand cmd, CommandHandlerContext ctx) => Task.CompletedTask;
		public Task VisitAsync(BatchCommand cmd, CommandHandlerContext ctx) => Task.CompletedTask;
	}

	/// <summary>Refuses an event whose change the projection already holds, as DecisionAnswerGuard refuses a second answer.</summary>
	sealed class AppliedStateGuard(OnceOnlyProjection projection) : IInboundEventGuard
	{
		public int Refusals { get; private set; }

		public ValueTask<string?> RefuseAsync(Event ev, CancellationToken cancellationToken = default)
		{
			string? reason = null;
			if (projection.HasApplied(ev.EventId))
			{
				Refusals++;
				reason = $"the change of event {ev.EventId} is in the state already";
			}
			return ValueTask.FromResult(reason);
		}
	}

	async Task<Dictionary<Guid, int>> EventIdCountsAsync(IEventLog log)
	{
		var counts = new Dictionary<Guid, int>();
		await foreach (var ev in log.GetAllAsync())
		{
			counts[ev.EventId] = counts.GetValueOrDefault(ev.EventId) + 1;
		}
		return counts;
	}

	async Task<HashSet<Guid>> EventIdsAsync(IEventLog log)
	{
		var ids = new HashSet<Guid>();
		await foreach (var ev in log.GetAllAsync())
		{
			ids.Add(ev.EventId);
		}
		return ids;
	}

	async Task<string> EndRunAsync(SynqraTestNode node)
	{
		var logFile = node.Host.Services.GetRequiredService<IConfiguration>()[LogFileKey] ?? throw new InvalidOperationException("The node has no JSON-lines log file.");
		await node.Host.StopAsync();
		await ((IAsyncDisposable)node.Host).DisposeAsync();
		return logFile;
	}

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

	sealed class RecordingStateStore(EventReplicationState? remembered = null) : IEventReplicationStateStore
	{
		public EventReplicationState? Saved { get; private set; } = remembered;

		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(Saved is null ? null : Copy(Saved));

		public Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			Saved = Copy(state);
			return Task.CompletedTask;
		}

		EventReplicationState Copy(EventReplicationState state) => new() { MyNodeId = state.MyNodeId, LastEventIdFromMe = state.LastEventIdFromMe, LastSequenceFromMe = state.LastSequenceFromMe, ServerWatermark = state.ServerWatermark };
	}
}
