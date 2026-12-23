using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Synqra.AppendStorage;
using Synqra.BinarySerializer;
using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

#if NET10_0_OR_GREATER
/// <summary>
/// A cold client loads its stream's state, not its history (plans/snapshot.md), from an in-memory master and from the Mongo-backed
/// master a production host runs. Each test builds a scene on the master — roots, a unique and a repeated facet, links with a
/// payload, edits and a delete — and compares what a client holds with what the master holds, entity by entity.
/// </summary>
[NotInParallel] // the Mongo-backed masters share one mongod
internal class StreamSnapshotSyncronizationTests : BaseTest
{
	const int PropagationTimeoutMs = 30_000;
	const int SceneNodes = 40;

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task A_cold_client_loads_the_state_and_holds_what_a_replaying_client_holds(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo);
		await BuildSceneAsync(master, SceneNodes);
		var expected = await DescribeAsync(master);
		var events = await CountEventsAsync(master);

		var loaded = await StartClientAsync(master, streamId);
		var replayed = await StartClientAsync(master, streamId, requestSnapshot: false);

		await ExpectSameSceneAsync(loaded, master, "the snapshot-loaded client holds the master's scene");
		await ExpectSameSceneAsync(replayed, master, "the replaying client holds the master's scene");
		await Assert.That(Replication(loaded).SnapshotsLoaded).IsEqualTo(1);
		await Assert.That(Replication(loaded).FramesReceived).IsEqualTo(0).Because("nothing was written after the snapshot's watermark");
		await Assert.That(Replication(replayed).SnapshotsLoaded).IsEqualTo(0);
		await Assert.That(Replication(replayed).FramesReceived).IsEqualTo(events);
		await Assert.That(await CountEventsAsync(loaded)).IsEqualTo(1).Because("the client's log holds the snapshot record alone");
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task A_snapshot_loaded_client_follows_writes_both_ways(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var client = await StartClientAsync(master, streamId);
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");

		// The master writes after the snapshot: it reaches the client as an event.
		await RunOnMasterAsync(master, store => RenameAsync(store, ids[0], "renamed on the master"));
		// The client writes on an entity it got from the snapshot: it reaches the master, and the version it had is the master's.
		await RenameAsync(client.StoreContext, ids[1], "renamed on the client");
		await AddEdgeAsync(client.StoreContext, ids[2], ids[7], 7.5); // ids[2] already links to ids[3]: the chain

		await ExpectSameSceneAsync(client, master, "both hold both writes");
		await Assert.That(await DescribeAsync(master)).Contains("renamed on the client");
		await Assert.That(await DescribeAsync(client)).Contains("renamed on the master");
		await Assert.That(Replication(client).SnapshotsLoaded).IsEqualTo(1);
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task A_warm_reload_after_a_snapshot_keeps_the_state_and_takes_only_the_delta(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var state = new RecordingStateStore();
		var client = await StartClientAsync(master, streamId, configure: builder => builder.Services.AddSingleton<IEventReplicationStateStore>(state));
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		await WaitUntilAsync(() => Task.FromResult(state.Saved?.ServerWatermark != default), "the client persisted the snapshot's watermark");
		var log = await EndRunAsync(client);

		await RunOnMasterAsync(master, store => RenameAsync(store, ids[5], "renamed while the client was away"));
		var delta = await CountEventsAsync(master) - await CountEventsAsync(master, before: state.Saved!.ServerWatermark);

		// The client's next run: its log (the snapshot and nothing after it) and its state.
		var next = await StartClientAsync(master, streamId, configure: builder =>
		{
			builder.Configuration[LogFileKey] = log;
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(state.Saved));
		});
		await ExpectSameSceneAsync(next, master, "the reloaded client holds the scene and the write it missed");
		await Task.Delay(500); // nothing more may follow

		await Assert.That(Replication(next).SnapshotsLoaded).IsEqualTo(0).Because("a warm client resumes from its watermark");
		await Assert.That(Replication(next).FramesReceived).IsEqualTo(delta);
	}

	// ---------------------------------------------------------------- log compaction (plans/snapshot.md §6)

	/// <summary>
	/// A warm client's log grew with every event after its snapshot, so its loads slowed with the stream's history (prod 2026-12-21:
	/// 109,785 events after a 10-day-old snapshot, store ready at 19 s). Past <see cref="EventReplicationConfig.CompactAfter"/> records
	/// it asks the master for the state as of now and drops the records before it; its next run folds that snapshot and the tail.
	/// </summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task A_client_log_grown_past_its_snapshot_is_compacted_and_the_next_run_loads_it(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var state = new RecordingStateStore();
		var client = await StartClientAsync(master, streamId, compactAfter: 30, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(state);
		});
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var cold = log.First!.EventId;

		for (var i = 0; i < 40; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"renamed {i}"));
		}
		await ExpectSameSceneAsync(client, master, "the client takes the master's renames");
		// the records before the new snapshot are gone, the cold one with them; the tail after it may already exceed CompactAfter (a rename is
		// two frames, and what arrives while the cut is offered counts towards the next round)
		await WaitUntilAsync(() => Task.FromResult(log.First is StreamSnapshotEvent compacted && compacted.EventId != cold && Replication(client).SnapshotsCompacted >= 1), () => $"the client's log is compacted behind a snapshot of now: {DescribeLog(log, cold)}, {Replication(client).SnapshotsCompacted} compactions, caught up {Replication(client).IsCaughtUp}, {Replication(client).FramesSent} frames sent, {Replication(client).FramesReceived} received");
		await Task.Delay(500); // the state follows the last frame
		await client.Host.StopAsync();

		var next = await StartClientAsync(master, streamId, compactAfter: 30, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(state.Saved));
		});
		await ExpectSameSceneAsync(next, master, "the next run folds the compacted log and holds the master's scene");
		await Assert.That(Replication(next).SnapshotsLoaded).IsEqualTo(0).Because("a warm client resumes from its watermark");
	}

	/// <summary>
	/// A browser log that lost events (TODO.md: a prod log held 12,928 of the master's 14,594) never got them back: a warm client is never
	/// sent what is older than its watermark. Compaction folds the master's state as of now: an entity it lacked is added and one it held
	/// stale is rebuilt, both logged, and its next run, from the compacted log, holds the master's scene too. The same rebuild covers a
	/// fold that runs after the compaction dropped records it had not read yet (a page folds once caught up).
	/// </summary>
	[Test]
	[Arguments(false)]
	public async Task A_compaction_heals_a_client_that_lost_events(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var state = new RecordingStateStore();
		var client = await StartClientAsync(master, streamId, compactAfter: 1_000, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(state);
		});
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var lost = Guid.Empty;
		await RunOnMasterAsync(master, async store =>
		{
			lost = store.IdProvider.CreateComponentId();
			await AddAsync(store, lost, lost, new SnapshotSceneNode { Name = "a node the client's log loses", Size = 7 });
		});
		await RunOnMasterAsync(master, store => RenameAsync(store, ids[4], "a rename the client's log loses"));
		await ExpectSameSceneAsync(client, master, "the client takes both");
		await Task.Delay(500);
		await client.Host.StopAsync();
		var removed = log.RemoveWhere(ev => ev is ComponentAddedEvent added && added.TargetId == lost || ev is ComponentPropertyChangedEvent changed && Equals(changed.NewValue, "a rename the client's log loses"));
		await Assert.That(removed).IsEqualTo(2);

		var holed = await StartClientAsync(master, streamId, compactAfter: 10, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(state.Saved));
		});
		await Task.Delay(1_000);
		await Assert.That(await DescribeAsync(holed)).DoesNotContain("a node the client's log loses").Because("the warm client is not sent what it lost");
		var cold = log.First!.EventId;
		for (var i = 0; i < 20; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[10 + i % 10], $"renamed {i}"));
		}
		await WaitUntilAsync(() => Task.FromResult(log.First is StreamSnapshotEvent compacted && compacted.EventId != cold), "the client compacts");
		await ExpectSameSceneAsync(holed, master, "the compaction rebuilds what the client lacked or held stale: the lost node and the lost rename");
		await Task.Delay(500);
		await holed.Host.StopAsync();

		var next = await StartClientAsync(master, streamId, compactAfter: 1_000, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(state.Saved));
		});
		await ExpectSameSceneAsync(next, master, "the next run, from the compacted log, holds the master's scene, the lost rename included");
	}

	/// <summary>
	/// A host that keeps no replication state (Contoso's browser) asks every load for the whole stream: its log, which starts with the
	/// snapshot, names the floor it resumes after, and nothing the snapshot holds is folded in twice.
	/// </summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task A_warm_reload_without_a_state_store_resumes_after_the_stored_snapshot(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var client = await StartClientAsync(master, streamId);
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var cutAt = await CountEventsAsync(master);
		var log = await EndRunAsync(client);

		await RunOnMasterAsync(master, store => RenameAsync(store, ids[5], "renamed while the client was away"));
		var delta = await CountEventsAsync(master) - cutAt;

		var next = await StartClientAsync(master, streamId, configure: builder => builder.Configuration[LogFileKey] = log);
		await ExpectSameSceneAsync(next, master, "the reloaded client holds the scene once, and the write it missed");
		await Task.Delay(500); // nothing more may follow

		await Assert.That(await DescribeAsync(next)).IsEqualTo(await DescribeAsync(master));
		await Assert.That(Replication(next).FramesReceived).IsEqualTo(delta).Because("the stored snapshot's watermark is where the client resumes");
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task Writes_made_while_clients_take_their_snapshots_reach_every_client(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo);
		var ids = await BuildSceneAsync(master, SceneNodes);

		using var stop = new CancellationTokenSource();
		var writes = 0;
		// Paced and capped: the writes have to land during the cuts, not flood the clients. Unpaced, a loaded agent made thousands
		// while four clients connected, more than a client takes in within the budget.
		var writer = Task.Run(async () =>
		{
			while (!stop.IsCancellationRequested && writes < 400)
			{
				await RunOnMasterAsync(master, store => RenameAsync(store, ids[writes % ids.Count], $"write {writes}"));
				writes++;
				await Task.Delay(5);
			}
		});
		var clients = new List<SynqraTestNode>();
		for (var i = 0; i < 4; i++)
		{
			clients.Add(await StartClientAsync(master, streamId));
		}
		await WaitUntilAsync(() => Task.FromResult(clients.All(c => Replication(c).SnapshotsLoaded == 1)), "every client loaded a snapshot");
		stop.Cancel();
		await writer;

		var expected = await DescribeAsync(master);
		foreach (var client in clients)
		{
			var sw = Stopwatch.StartNew();
			while (await DescribeAsync(client) != expected && sw.ElapsedMilliseconds < PropagationTimeoutMs)
			{
				await Task.Delay(100);
			}
			// The scene itself on failure: the text comparison names the first line that differs.
			await Assert.That(await DescribeAsync(client)).IsEqualTo(expected).Because($"a client holds every write, those during its snapshot included ({writes} writes; this client: {Replication(client).SnapshotsLoaded} snapshots, {Replication(client).FramesReceived} frames, {await CountEventsAsync(client)} log records)");
		}
		await Assert.That(writes).IsGreaterThan(0);
	}

	/// <summary>A client whose projection does not fold a snapshot never asks for one: it would move past the history and show nothing.</summary>
	[Test]
	public async Task A_client_whose_projection_cannot_fold_a_snapshot_replays()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false);
		await BuildSceneAsync(master, SceneNodes);

		var client = await StartClientAsync(master, streamId, configure: builder => builder.Services.RemoveAll<StreamSnapshotFolding>());

		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		await Assert.That(Replication(client).SnapshotsLoaded).IsEqualTo(0);
		await Assert.That(Replication(client).FramesReceived).IsEqualTo(await CountEventsAsync(master));
	}

	/// <summary>
	/// A client whose snapshot the master is still sending holds up no other client: the master's writes reach the others, and theirs
	/// reach the master, meanwhile. The endpoint sent a snapshot under its global gate, so every push and every inbound event on the
	/// master waited for one client's snapshot to reach it. The writes made meanwhile reach that client after its snapshot.
	/// </summary>
	[Test]
	public async Task A_snapshot_still_being_sent_holds_up_no_other_client()
	{
		var streamId = Guid.NewGuid();
		var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var master = await StartMasterAsync(streamId, mongo: false, configure: builder => builder.Services.AddSingleton<IStreamSnapshotSource>(sp => new StallingSnapshotSource(new InMemoryStreamSnapshotSource(sp.GetRequiredService<IProjectionProvider>()), stalled, resume.Task)));
		var ids = await BuildSceneAsync(master, SceneNodes);
		var follower = await StartClientAsync(master, streamId, requestSnapshot: false);
		await ExpectSameSceneAsync(follower, master, "the follower holds the master's scene");

		var cold = StartClientAsync(master, streamId); // its snapshot stalls after the first record
		await stalled.Task.WaitAsync(TimeSpan.FromMilliseconds(PropagationTimeoutMs));
		try
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[0], "renamed on the master"));
			await RenameAsync(follower.StoreContext, ids[1], "renamed by the follower");
			await ExpectSameSceneAsync(follower, master, "the follower and the master trade writes while the snapshot is stalled");
			await Assert.That(await DescribeAsync(master)).Contains("renamed by the follower");
			await Assert.That(await DescribeAsync(follower)).Contains("renamed on the master");
		}
		finally
		{
			resume.TrySetResult();
		}

		var client = await cold;
		await ExpectSameSceneAsync(client, master, "the cold client holds both writes after its snapshot");
		await Assert.That(Replication(client).SnapshotsLoaded).IsEqualTo(1);
	}

	[Test]
	public async Task A_snapshot_the_master_cannot_finish_is_declined_and_the_client_replays()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false, configure: builder => builder.Services.AddSingleton<IStreamSnapshotSource>(sp => new FailingSnapshotSource(new InMemoryStreamSnapshotSource(sp.GetRequiredService<IProjectionProvider>()), failAfter: 10)));
		await BuildSceneAsync(master, SceneNodes);

		var client = await StartClientAsync(master, streamId);

		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		await Assert.That(Replication(client).SnapshotsLoaded).IsEqualTo(0);
		await Assert.That(Replication(client).FramesReceived).IsEqualTo(await CountEventsAsync(master));
	}

	/// <summary>
	/// The master maps a type the client's build does not, and the stream holds none of it (Quotaly's web host maps its server-only
	/// graph): the header names only the types the snapshot uses, so the client loads it. Naming the master's whole map refused every
	/// snapshot, and every cold client replayed its stream. A payload type the client cannot read is still refused (SnapshotSchemaTests).
	/// </summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task A_type_the_master_maps_but_the_stream_does_not_hold_refuses_no_snapshot(bool mongo)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo, configure: builder => builder.Services.AddSbxSerializer(ser => ser.Map(150, typeof(TestTaggingComponent))));
		await BuildSceneAsync(master, SceneNodes);

		var client = await StartClientAsync(master, streamId);

		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		await Assert.That(Replication(client).SnapshotsLoaded).IsEqualTo(1);
		await Assert.That(await CountEventsAsync(client)).IsEqualTo(1).Because("the client's log holds the snapshot record alone");
	}

	// ---------------------------------------------------------------- compaction safety (review of #230)

	/// <summary>
	/// An own write made after the client asked for its compaction snapshot and before the snapshot came: the snapshot was cut without it,
	/// so it is not stored at the log's tail, where its fold would undo the edit or remove the new node as "only here". The write stands
	/// live and on the next run.
	/// </summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task An_own_write_made_while_the_compaction_snapshot_is_cut_is_kept(bool createsNode)
	{
		var streamId = Guid.NewGuid();
		var stall = new SnapshotStall();
		var master = await StartMasterAsync(streamId, false, builder => builder.Services.AddSingleton<IStreamSnapshotSource>(sp => stall.Wrap(new InMemoryStreamSnapshotSource(sp.GetRequiredService<IProjectionProvider>()))));
		var ids = await BuildSceneAsync(master, SceneNodes);
		var shared = new SharedBrowserLogTests.SharedTailStore(); // serialized, as IndexedDB keeps it: the next run reads its own copies
		var state = new RecordingStateStore();
		var client = await StartClientAsync(master, streamId, compactAfter: 30, configure: builder =>
		{
			ShareLog(builder, shared);
			builder.Services.AddSingleton<IEventReplicationStateStore>(state);
		});
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");

		stall.Arm();
		for (var i = 0; i < 20; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"renamed {i}"));
		}
		await stall.Stalled.WaitAsync(TimeSpan.FromSeconds(30));
		if (createsNode)
		{
			var id = client.StoreContext.IdProvider.CreateComponentId();
			await AddAsync(client.StoreContext, id, id, new SnapshotSceneNode { Name = "made during the cut", Size = 1, });
		}
		else
		{
			await RenameAsync(client.StoreContext, ids[20], "edited during the cut");
		}
		stall.Release();
		await ExpectSameSceneAsync(client, master, "the write made during the cut stands, and the master has it");
		await Task.Delay(1000); // a compaction round that would have folded the snapshot over it
		await ExpectSameSceneAsync(client, master, "still, once the snapshot is in");
		await client.Host.StopAsync();

		var next = await StartClientAsync(master, streamId, compactAfter: 0, configure: builder =>
		{
			ShareLog(builder, shared);
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(state.Saved));
		});
		await ExpectSameSceneAsync(next, master, "the next run, from the log, holds the write");
	}

	/// <summary>
	/// Two tabs over one log: tab B stores a write tab A has not seen while A's compaction snapshot is cut. A's snapshot lacks it, so it
	/// is not stored after it and the records before it are not dropped; the write stands in both tabs and on the next run.
	/// </summary>
	[Test]
	public async Task Another_tabs_record_stored_while_the_compaction_snapshot_is_cut_is_kept()
	{
		var streamId = Guid.NewGuid();
		var stall = new SnapshotStall();
		var master = await StartMasterAsync(streamId, false, builder => builder.Services.AddSingleton<IStreamSnapshotSource>(sp => stall.Wrap(new InMemoryStreamSnapshotSource(sp.GetRequiredService<IProjectionProvider>()))));
		var ids = await BuildSceneAsync(master, SceneNodes);
		var shared = new SharedBrowserLogTests.SharedTailStore();
		var a = await StartClientAsync(master, streamId, compactAfter: 30, configure: builder => ShareLog(builder, shared));
		await ExpectSameSceneAsync(a, master, "tab A holds the master's scene");
		var b = await StartClientAsync(master, streamId, compactAfter: 0, configure: builder => ShareLog(builder, shared));
		await ExpectSameSceneAsync(b, master, "tab B holds the master's scene");

		stall.Arm();
		for (var i = 0; i < 20; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"renamed {i}"));
		}
		await stall.Stalled.WaitAsync(TimeSpan.FromSeconds(30));
		await RunOnMasterAsync(master, store => RenameAsync(store, ids[20], "written while A's snapshot is cut")); // B stores it; A's pushes are held
		await ExpectSameSceneAsync(b, master, "tab B holds the write");
		stall.Release();
		await ExpectSameSceneAsync(a, master, "tab A holds the write");
		await Task.Delay(1000);
		await ExpectSameSceneAsync(a, master, "still, once A's snapshot is in");
		await ExpectSameSceneAsync(b, master, "and in tab B");
		await a.Host.StopAsync();
		await b.Host.StopAsync();

		var next = await StartClientAsync(master, streamId, compactAfter: 0, configure: builder => ShareLog(builder, shared));
		await ExpectSameSceneAsync(next, master, "the next run, from the shared log, holds the write");
	}

	/// <summary>
	/// A compaction snapshot this build cannot decode in full changes nothing in a projection that holds the stream: a record it misses
	/// would count as "only here" and its entity be removed. Its cut is withdrawn, so the records before it stay.
	/// </summary>
	[Test]
	public async Task A_compaction_snapshot_that_does_not_decode_changes_nothing_and_keeps_the_log()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, false);
		await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var client = await StartClientAsync(master, streamId, compactAfter: 0, configure: builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log));
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var cold = (StreamSnapshotEvent)log.First!;
		var before = await DescribeAsync(client);
		var broken = new StreamSnapshotEvent
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.CreateVersion7(),
			StreamId = streamId,
			SequenceId = Guid.CreateVersion7(),
			Header = cold.Header,
			Chunks = cold.Chunks.Select(chunk => new SnapshotChunk { SnapshotId = chunk.SnapshotId, Index = chunk.Index, Count = chunk.Count, Payload = chunk.Payload.ToArray().Take(5).ToArray(), }).ToList(),
		};
		await ((IReplayProjection)client.StoreContext).ApplyAsync(broken);
		await Assert.That(await DescribeAsync(client)).IsEqualTo(before).Because("a snapshot that does not decode in full removes nothing");

		var compaction = client.Host.Services.GetRequiredService<IEventLog>() as IEventLogCompaction;
		compaction!.OfferCut(streamId, broken.SequenceId);
		await Assert.That(await compaction.CompactFoldedAsync(streamId, Guid.CreateVersion7(DateTimeOffset.UtcNow.AddSeconds(1)))).IsFalse().Because("its cut was withdrawn"); // folded well past it
	}

	/// <summary>
	/// Writes from both sides interleaved, then only the master's: the persisted cursor follows the send loop once nothing of the client's
	/// awaits the master, so the log is compacted, rather than stalling behind a peer's event stepped over while an own one awaited its ack.
	/// </summary>
	[Test]
	public async Task A_log_written_from_both_sides_compacts_once_quiet()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var state = new RecordingStateStore();
		var client = await StartClientAsync(master, streamId, compactAfter: 200, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(state);
		});
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var cold = log.First!.EventId;
		var fromMaster = Task.Run(async () =>
		{
			for (var i = 0; i < 60; i++)
			{
				await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"master {i}"));
				await Task.Delay(1);
			}
		});
		for (var i = 0; i < 40; i++)
		{
			await RenameAsync(client.StoreContext, ids[20 + i % 10], $"client {i}");
			await Task.Delay(1);
		}
		await fromMaster;
		for (var i = 0; i < 250; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"quiet {i}"));
		}
		await WaitUntilAsync(() => Task.FromResult(log.First is StreamSnapshotEvent compacted && compacted.EventId != cold), () => $"the log is compacted once quiet: {DescribeLog(log, cold)}, {Replication(client).SnapshotsCompacted} compactions");
		await ExpectSameSceneAsync(client, master, "the compacted client holds the master's scene");
	}

	/// <summary>
	/// An own write stored after a compaction snapshot and before the projection folded it: the fold rebuilds what differs from the
	/// snapshot, which was cut before the write, and the write, applied when submitted, is applied again rather than stepped over.
	/// </summary>
	[Test]
	public async Task An_own_write_after_a_stored_snapshot_stands_once_the_snapshot_is_folded()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var client = await StartClientAsync(master, streamId, compactAfter: 0, configure: builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log));
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var cold = (StreamSnapshotEvent)log.First!;
		var stale = new StreamSnapshotEvent
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.CreateVersion7(),
			StreamId = streamId,
			Header = cold.Header,
			Chunks = cold.Chunks,
		};
		await client.Host.Services.GetRequiredService<IEventLog>().AppendAsync(stale); // stored, not folded yet
		await RenameAsync(client.StoreContext, ids[3], "written after the snapshot");
		await Assert.That(ReadNodes(client.StoreContext).Single(x => x.Id == ids[3]).Node.Name).IsEqualTo("written after the snapshot");
	}

	/// <summary>A tab's host over the browser's one log: its own event storage over its own connection to the shared store.</summary>
	void ShareLog(IHostApplicationBuilder builder, SharedBrowserLogTests.SharedTailStore store)
	{
		var tab = store.OpenTab();
		builder.Services.Replace(ServiceDescriptor.Singleton<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>(sp => new Synqra.AppendStorage.BlobStorage.BlobEventStorage(tab, sp.GetRequiredService<ISbxSerializerFactory>())));
	}

	/// <summary>Holds the master's next snapshot after its first record, until released: a compaction snapshot being cut.</summary>
	sealed class SnapshotStall
	{
		readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
		readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
		volatile bool _armed;

		public Task Stalled => _stalled.Task;

		public void Arm() => _armed = true;

		public void Release()
		{
			_armed = false;
			_released.TrySetResult();
		}

		public IStreamSnapshotSource Wrap(IStreamSnapshotSource inner) => new Source(inner, this);

		async IAsyncEnumerable<SnapshotRecord> HoldAsync(IAsyncEnumerable<SnapshotRecord> records)
		{
			var sent = 0;
			await foreach (var record in records)
			{
				if (++sent == 2)
				{
					_stalled.TrySetResult();
					await _released.Task;
				}
				yield return record;
			}
		}

		sealed class Source(IStreamSnapshotSource inner, SnapshotStall stall) : IStreamSnapshotSource
		{
			public async Task<SnapshotCut?> CutAsync(Guid streamId, CancellationToken cancellationToken = default)
				=> await inner.CutAsync(streamId, cancellationToken) is { } cut
					? new SnapshotCut(cut.Watermark, stall._armed ? stall.HoldAsync(cut.Records) : cut.Records, cut.DisposeAsync)
					: null
					;
		}
	}

	// ---------------------------------------------------------------- a loaded snapshot is folded on top (review of #234)

	/// <summary>
	/// The page is loading when the user makes a node: the log holds the own write, then the cold snapshot. The snapshot is added on top
	/// of what the projection holds, as it always was, so the node stays, live and on the next run from the log.
	/// </summary>
	[Test]
	public async Task An_own_write_stored_before_the_cold_snapshot_is_kept_live_and_after_a_restart()
	{
		var streamId = Guid.NewGuid();
		var cold = await CutColdSnapshotAsync(streamId);
		var shared = new SharedBrowserLogTests.SharedTailStore();
		var page = await StartOfflineAsync(streamId, shared);
		var id = page.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(page.StoreContext, id, id, new SnapshotSceneNode { Name = "made while loading", Size = 1, });
		await page.Host.Services.GetRequiredService<IEventLog>().AppendAsync(cold.Snapshot);
		await page.Host.Services.GetRequiredService<IProjectionProvider>().GetAsync(streamId);
		await Assert.That(ReadNodes(page.StoreContext).Count).IsEqualTo(cold.Nodes + 1).Because("the snapshot's nodes and the own one");
		await Assert.That(ReadNodes(page.StoreContext).Any(x => x.Id == id)).IsTrue().Because("the own node stands live");
		await page.Host.StopAsync();

		var next = await StartOfflineAsync(streamId, shared);
		await next.Host.Services.GetRequiredService<IProjectionProvider>().GetAsync(streamId);
		await Assert.That(ReadNodes(next.StoreContext).Any(x => x.Id == id)).IsTrue().Because("and on the next run, from the log [own write, snapshot]");
	}

	/// <summary>A cold snapshot one chunk of which does not decode still adds every other record, beside the own writes made before it.</summary>
	[Test]
	public async Task A_cold_snapshot_with_a_chunk_that_does_not_decode_adds_the_rest()
	{
		var streamId = Guid.NewGuid();
		var cold = await CutColdSnapshotAsync(streamId);
		var page = await StartOfflineAsync(streamId, new SharedBrowserLogTests.SharedTailStore());
		var id = page.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(page.StoreContext, id, id, new SnapshotSceneNode { Name = "made while loading", Size = 1, });
		var broken = new StreamSnapshotEvent
		{
			EventId = cold.Snapshot.EventId,
			CommandId = cold.Snapshot.CommandId,
			StreamId = streamId,
			Header = cold.Snapshot.Header,
			Chunks = [.. cold.Snapshot.Chunks, new SnapshotChunk { SnapshotId = cold.Snapshot.Header.SnapshotId, Index = cold.Snapshot.Chunks.Count, Count = 3, Payload = [1, 2, 3, 4, 5], }],
		};
		await ((IReplayProjection)page.StoreContext).ApplyAsync(broken);
		await Assert.That(ReadNodes(page.StoreContext).Count).IsEqualTo(cold.Nodes + 1).Because("the chunks that decode are added, and the own node stays");
	}

	/// <summary>
	/// Own writes stored after a second snapshot (a compaction's) the projection has not folded yet: a node, a facet on it and a link from
	/// it. They were applied when submitted; the fold keeps them, the catch-up steps over them, and the master's later writes still come in.
	/// </summary>
	[Test]
	public async Task Own_entities_facets_and_links_stored_after_a_compaction_snapshot_stand_and_the_catch_up_goes_on()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var shared = new SharedBrowserLogTests.SharedTailStore();
		var client = await StartClientAsync(master, streamId, compactAfter: 0, configure: builder => ShareLog(builder, shared));
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var log = client.Host.Services.GetRequiredService<IEventLog>();
		StreamSnapshotEvent? cold = null;
		await foreach (var ev in log.GetAllAsync())
		{
			cold ??= ev as StreamSnapshotEvent;
		}
		await log.AppendAsync(new StreamSnapshotEvent { EventId = Guid.CreateVersion7(), CommandId = Guid.CreateVersion7(), StreamId = streamId, Header = cold!.Header, Chunks = cold.Chunks, }); // stored, not folded yet
		var store = client.StoreContext;
		var id = store.IdProvider.CreateComponentId();
		await AddAsync(store, id, id, new SnapshotSceneNode { Name = "own", Size = 1, });
		await AddAsync(store, id, store.IdProvider.CreateComponentId(), new SnapshotScenePosition { X = 7, Y = 8, });
		await AddAsync(store, id, store.IdProvider.CreateComponentId(), new SnapshotSceneEdge { SourceId = id, TargetId = ids[0], Weight = 2, });
		await RunOnMasterAsync(master, s => RenameAsync(s, ids[4], "later on the master"));
		await ExpectSameSceneAsync(client, master, "the own node, its facet and its link stand, and the master's later write came in");
		await Assert.That(await DescribeAsync(client)).Contains($"{id} own 1 @7,8 [] -> [{ids[0]}:2]");
	}

	// ---------------------------------------------------------------- compaction gives up (review of #234)

	/// <summary>A compaction snapshot the log fails to store (a full disk) ends the connection, and the run asks for none again.</summary>
	[Test]
	public async Task A_compaction_snapshot_the_log_fails_to_store_is_not_asked_for_again()
	{
		var streamId = Guid.NewGuid();
		var cuts = new CountingSnapshotSource();
		var master = await StartMasterAsync(streamId, false, builder => builder.Services.AddSingleton<IStreamSnapshotSource>(sp => cuts.Wrap(new InMemoryStreamSnapshotSource(sp.GetRequiredService<IProjectionProvider>()))));
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog { RefusesSnapshotsAtTail = true, };
		var client = await StartClientAsync(master, streamId, compactAfter: 20, configure: builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log));
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		for (var i = 0; i < 30; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"first {i}"));
		}
		await WaitUntilAsync(() => Task.FromResult(cuts.Count >= 2), () => $"the compaction asked: {cuts.Count} cuts");
		await WaitForOnlineAsync(client);
		for (var i = 0; i < 60; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"then {i}"));
		}
		await ExpectSameSceneAsync(client, master, "the client goes on after the failed store");
		await Task.Delay(1000);
		await Assert.That(cuts.Count).IsEqualTo(2).Because("the cold load's cut and the one compaction; none after the failure");
		await Assert.That(Replication(client).SnapshotsCompacted).IsEqualTo(0);
	}

	/// <summary>A run that does not ask for snapshots never compacts, though its log starts with one from an earlier run that did.</summary>
	[Test]
	public async Task A_run_that_asks_for_no_snapshots_does_not_compact()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var state = new RecordingStateStore();
		var first = await StartClientAsync(master, streamId, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(state);
		});
		await ExpectSameSceneAsync(first, master, "the first run loads a snapshot");
		await first.Host.StopAsync();
		var cold = log.First!.EventId;
		var next = await StartClientAsync(master, streamId, requestSnapshot: false, compactAfter: 20, configure: builder =>
		{
			builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log);
			builder.Services.AddSingleton<IEventReplicationStateStore>(new RecordingStateStore(state.Saved));
		});
		for (var i = 0; i < 60; i++)
		{
			await RunOnMasterAsync(master, store => RenameAsync(store, ids[i % 10], $"renamed {i}"));
		}
		await ExpectSameSceneAsync(next, master, "the next run takes the master's writes");
		await Task.Delay(1000);
		await Assert.That(Replication(next).SnapshotsCompacted).IsEqualTo(0);
		await Assert.That(log.First!.EventId).IsEqualTo(cold);
	}

	/// <summary>A delete that fails keeps its cut: the next compaction after the fold drops the records then.</summary>
	[Test]
	public async Task A_cut_whose_delete_fails_is_dropped_by_the_next_compaction()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, false);
		await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var client = await StartClientAsync(master, streamId, compactAfter: 0, configure: builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log));
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var compaction = (IEventLogCompaction)client.Host.Services.GetRequiredService<IEventLog>();
		await client.Host.StopAsync(); // its keeper compacts in the background: only this test drives the log now
		var records = log.Count;
		var cut = Guid.CreateVersion7();
		compaction.OfferCut(streamId, cut);
		var foldedPast = Guid.CreateVersion7(DateTimeOffset.UtcNow.AddSeconds(1)); // v7 ids of one millisecond are not ordered
		log.FailsNextDelete = true;
		await Assert.ThrowsAsync<IOException>(async () => await compaction.CompactFoldedAsync(streamId, foldedPast));
		await Assert.That(log.Count).IsEqualTo(records);
		await Assert.That(await compaction.CompactFoldedAsync(streamId, foldedPast)).IsTrue().Because("the cut was kept");
		await Assert.That(log.Count).IsEqualTo(0).Because("every record was before the cut");
	}

	/// <summary>A cold snapshot of the master's scene, cut for a client that then stops, and the number of nodes it holds.</summary>
	async Task<(StreamSnapshotEvent Snapshot, int Nodes)> CutColdSnapshotAsync(Guid streamId)
	{
		var master = await StartMasterAsync(streamId, false);
		await BuildSceneAsync(master, SceneNodes);
		var log = new TruncatableLog();
		var client = await StartClientAsync(master, streamId, configure: builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log));
		await ExpectSameSceneAsync(client, master, "the client holds the master's scene");
		var nodes = ReadNodes(client.StoreContext).Count;
		await client.Host.StopAsync();
		await master.Host.StopAsync();
		return ((StreamSnapshotEvent)log.First!, nodes);
	}

	/// <summary>A page whose replication never connects, over the browser's log: what it folds comes from that log alone.</summary>
	async Task<SynqraTestNode> StartOfflineAsync(Guid streamId, SharedBrowserLogTests.SharedTailStore store)
	{
		var node = new SynqraTestNode(streamId, builder =>
		{
			ConfigureScene(builder);
			ShareLog(builder, store);
		})
		{
			Port = 9, // nothing listens there
			HelloKind = ReplicationHelloKind.SubscribeTo,
		};
		await node.Started;
		return node;
	}

	/// <summary>Counts the master's cuts: one per snapshot it sends.</summary>
	sealed class CountingSnapshotSource
	{
		int _count;

		public int Count => Volatile.Read(ref _count);

		public IStreamSnapshotSource Wrap(IStreamSnapshotSource inner) => new Source(inner, this);

		sealed class Source(IStreamSnapshotSource inner, CountingSnapshotSource counter) : IStreamSnapshotSource
		{
			public Task<SnapshotCut?> CutAsync(Guid streamId, CancellationToken cancellationToken = default)
			{
				Interlocked.Increment(ref counter._count);
				return inner.CutAsync(streamId, cancellationToken);
			}
		}
	}

	// ---------------------------------------------------------------- nodes

	async Task<SynqraTestNode> StartMasterAsync(Guid streamId, bool mongo, Action<IHostApplicationBuilder>? configure = null)
	{
		var master = new SynqraTestNode(streamId, builder =>
		{
			ConfigureScene(builder);
			configure?.Invoke(builder);
		}, masterHost: true, useRealEndpoint: true, mongoMaster: mongo, serveSnapshots: !mongo);
		await master.Started;
		return master;
	}

	/// <summary>A client naming its stream (SubscribeTo), so a cold one asks for a snapshot unless told not to.</summary>
	async Task<SynqraTestNode> StartClientAsync(SynqraTestNode master, Guid streamId, bool requestSnapshot = true, Action<IHostApplicationBuilder>? configure = null, int? compactAfter = null)
	{
		var client = new SynqraTestNode(streamId, builder =>
		{
			ConfigureScene(builder);
			configure?.Invoke(builder);
		})
		{
			Port = master.Port,
			HelloKind = ReplicationHelloKind.SubscribeTo,
			RequestSnapshot = requestSnapshot,
			CompactAfter = compactAfter,
		};
		await client.Started;
		await WaitForOnlineAsync(client);
		return client;
	}

	void ConfigureScene(IHostApplicationBuilder builder)
	{
		builder.Services.AddTypeMetadataProvider(typeof(SnapshotSceneNode), typeof(SnapshotScenePosition), typeof(SnapshotSceneTag), typeof(SnapshotSceneEdge));
		builder.Services.AddSbxSerializer(ser =>
		{
			ser.Map(120, typeof(SnapshotSceneNode));
			ser.Map(121, typeof(SnapshotScenePosition));
			ser.Map(122, typeof(SnapshotSceneTag));
			ser.Map(123, typeof(SnapshotSceneEdge));
		});
	}

	EventReplicationService Replication(SynqraTestNode node) => node.Host.Services.GetRequiredService<EventReplicationService>();

	/// <summary>Runs on the master's store in the master's stream: a Mongo-backed master's store serves every stream.</summary>
	async Task RunOnMasterAsync(SynqraTestNode master, Func<IObjectStore, Task> work)
	{
		using (master.EnterStream())
		{
			await work(master.StoreContext);
		}
	}

	// ---------------------------------------------------------------- the scene

	/// <summary>
	/// Nodes with a position and two tags each, a chain of weighted edges, then edits: a rename, a moved position, a removed tag, a
	/// retargeted edge and a deleted node. Returns the ids of the nodes still there.
	/// </summary>
	async Task<List<Guid>> BuildSceneAsync(SynqraTestNode master, int count)
	{
		var ids = new List<Guid>();
		await RunOnMasterAsync(master, async store =>
		{
			var tags = new List<Guid>();
			for (var i = 0; i < count; i++)
			{
				var id = store.IdProvider.CreateComponentId();
				ids.Add(id);
				await AddAsync(store, id, id, new SnapshotSceneNode { Name = $"node {i}", Size = i * 10 });
				await AddAsync(store, id, store.IdProvider.CreateComponentId(), new SnapshotScenePosition { X = i, Y = -i });
				await AddAsync(store, id, store.IdProvider.CreateComponentId(), new SnapshotSceneTag { Label = $"even {i % 2 == 0}" });
				var tag = store.IdProvider.CreateComponentId();
				tags.Add(tag);
				await AddAsync(store, id, tag, new SnapshotSceneTag { Label = $"tag {i}" });
			}
			var edges = new List<Guid>();
			for (var i = 0; i + 1 < count; i++)
			{
				edges.Add(await AddEdgeAsync(store, ids[i], ids[i + 1], i / 2.0));
			}
			await RenameAsync(store, ids[0], "the first node");
			await ChangeAsync<SnapshotSceneTag>(store, ids[1], tags[1], nameof(SnapshotSceneTag.Label), "relabelled");
			await DeleteAsync<SnapshotSceneTag>(store, ids[2], tags[2]);
			await ChangeAsync<SnapshotSceneEdge>(store, ids[3], edges[3], nameof(Link.TargetId), ids[0]);
			var deleted = ids[^1];
			await DeleteAsync<SnapshotSceneNode>(store, deleted, deleted);
			ids.Remove(deleted);
		});
		return ids;
	}

	Task AddAsync(IObjectStore store, Guid owner, Guid componentId, object data)
	{
		var node = store.TypeMetadataProvider.GetTypeMetadata(typeof(SnapshotSceneNode));
		return store.SubmitCommandAsync(new AddComponentCommand
		{
			TargetTypeId = node.TypeId,
			CollectionId = node.CollectionId,
			TargetId = owner,
			ComponentTypeId = store.TypeMetadataProvider.GetTypeMetadata(data.GetType()).TypeId,
			ComponentId = componentId,
			Data = data,
		});
	}

	async Task<Guid> AddEdgeAsync(IObjectStore store, Guid source, Guid target, double weight)
	{
		var id = store.IdProvider.CreateComponentId();
		await AddAsync(store, source, id, new SnapshotSceneEdge { SourceId = source, TargetId = target, Weight = weight });
		return id;
	}

	Task RenameAsync(IObjectStore store, Guid node, string name) => ChangeAsync<SnapshotSceneNode>(store, node, node, nameof(SnapshotSceneNode.Name), name);

	Task ChangeAsync<TComponent>(IObjectStore store, Guid owner, Guid componentId, string property, object? value)
	{
		var node = store.TypeMetadataProvider.GetTypeMetadata(typeof(SnapshotSceneNode));
		return store.SubmitCommandAsync(new ChangeComponentPropertyCommand
		{
			TargetTypeId = node.TypeId,
			CollectionId = node.CollectionId,
			TargetId = owner,
			ComponentTypeId = store.TypeMetadataProvider.GetTypeMetadata(typeof(TComponent)).TypeId,
			ComponentId = componentId,
			PropertyName = property,
			NewValue = value,
		});
	}

	Task DeleteAsync<TComponent>(IObjectStore store, Guid owner, Guid componentId)
	{
		var node = store.TypeMetadataProvider.GetTypeMetadata(typeof(SnapshotSceneNode));
		return store.SubmitCommandAsync(new DeleteComponentCommand
		{
			TargetTypeId = node.TypeId,
			CollectionId = node.CollectionId,
			TargetId = owner,
			ComponentTypeId = store.TypeMetadataProvider.GetTypeMetadata(typeof(TComponent)).TypeId,
			ComponentId = componentId,
		});
	}

	/// <summary>The node's scene as text, one line per node in id order: its data, its position, its tags and its edges.</summary>
	async Task<string> DescribeAsync(SynqraTestNode node)
	{
		if (node.StoreContext is IReplayProjection && node.Host.Services.GetService<EventReplicationService>() is null)
		{
			// An in-memory master folds peers' events into its projection on demand. A client folds on every EventsReceived already;
			// reading its JSON-lines log here as well would race the replication's appends to it (TODO.md).
			await node.Host.Services.GetRequiredService<IProjectionProvider>().GetAsync(node.StreamId);
		}
		var text = new StringBuilder();
		await RunOnMasterAsync(node, store =>
		{
			foreach (var (id, scene) in ReadNodes(store))
			{
				var components = ((IComponentContainer)scene).Components.ToList();
				var position = components.OfType<SnapshotScenePosition>().SingleOrDefault();
				var tags = components.OfType<SnapshotSceneTag>().Select(x => x.Label).Order();
				var edges = scene.Edges.Select(x => $"{x.TargetId}:{x.Weight}").Order();
				text.AppendLine($"{id} {scene.Name} {scene.Size} @{position?.X},{position?.Y} [{string.Join(", ", tags)}] -> [{string.Join(", ", edges)}]");
			}
			return Task.CompletedTask;
		});
		return text.ToString();
	}

	/// <summary>
	/// The nodes with their ids, in id order, read in one pass: a Mongo collection's Count is a query of its own, so a copy sized by
	/// it misses or overruns a root added in between. A node deleted while it is read leaves the store's tracking, and asking its id
	/// then throws: it is gone, and left out.
	/// </summary>
	List<(Guid Id, SnapshotSceneNode Node)> ReadNodes(IObjectStore store)
	{
		var nodes = new List<(Guid Id, SnapshotSceneNode Node)>();
		foreach (var node in store.GetCollection<SnapshotSceneNode>())
		{
			if (FindId(store, node) is Guid id)
			{
				nodes.Add((id, node));
			}
		}
		return nodes.OrderBy(x => x.Id).ToList();
	}

	Guid? FindId(IObjectStore store, object node)
	{
		Guid? id = null;
		try
		{
			id = store.GetId(node);
		}
		catch (InvalidOperationException)
		{
			// deleted while the scene was read
		}
		return id;
	}

	/// <summary>
	/// Waits until the client holds the master's scene. On failure it says why: the client's counters, the logs' sizes, the first line
	/// that differs, and what one more catch-up of the client's projection does (a catch-up that throws is otherwise never seen: a
	/// client starts it fire-and-forget on each EventsReceived).
	/// </summary>
	async Task ExpectSameSceneAsync(SynqraTestNode client, SynqraTestNode master, string what)
	{
		var sw = Stopwatch.StartNew();
		while (await DescribeAsync(client) != await DescribeAsync(master) && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		var expected = await DescribeAsync(master);
		var actual = await DescribeAsync(client);
		if (actual != expected)
		{
			string catchUp;
			try
			{
				await client.Host.Services.GetRequiredService<IProjectionProvider>().GetAsync(client.StreamId);
				catchUp = await DescribeAsync(client) == expected ? "one more catch-up brought it level" : "one more catch-up changed nothing";
			}
			catch (Exception ex)
			{
				catchUp = $"one more catch-up threw {ex.GetType().Name}: {ex.Message}";
			}
			var replication = Replication(client);
			await Assert.That(actual).IsEqualTo(expected).Because($"{what}: client online {replication.IsOnline}, {replication.SnapshotsLoaded} snapshots, {replication.FramesReceived} frames, {await CountEventsAsync(client)} log records; master {await CountEventsAsync(master)} events; {catchUp}");
		}
	}

	// ---------------------------------------------------------------- logs and runs

	const string LogFileKey = "Storage:JsonLinesStorage:FileName";

	async Task<int> CountEventsAsync(SynqraTestNode node, Guid before = default)
	{
		var count = 0;
		await foreach (var ev in node.Events.GetAllAsync())
		{
			if (before == default || ev.SequenceId.CompareBigEndian(before) <= 0)
			{
				count++;
			}
		}
		return count;
	}

	/// <summary>Stops a client node and returns where its local log is, for its next run.</summary>
	async Task<string> EndRunAsync(SynqraTestNode node)
	{
		var logFile = node.Host.Services.GetRequiredService<IConfiguration>()[LogFileKey] ?? throw new InvalidOperationException("The node has no JSON-lines log file.");
		await node.Host.StopAsync();
		await ((IAsyncDisposable)node.Host).DisposeAsync();
		return logFile;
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

	// The same, with a description of the state taken only when it times out.
	async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string> what)
	{
		var sw = Stopwatch.StartNew();
		while (!await condition() && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		await Assert.That(await condition()).IsTrue().Because($"timed out waiting until {what()}");
	}

	string DescribeLog(TruncatableLog log, Guid cold) => $"{log.Count} log records, the first {log.First?.GetType().Name} {(log.First?.EventId == cold ? "(the cold snapshot)" : log.First?.EventId.ToString())}";

	async Task WaitForOnlineAsync(SynqraTestNode node)
	{
		var sw = Stopwatch.StartNew();
		while (!Replication(node).IsOnline)
		{
			if (sw.ElapsedMilliseconds > PropagationTimeoutMs && !Debugger.IsAttached)
			{
				throw new TimeoutException("Node did not come online within 30s");
			}
			await Task.Delay(100);
		}
	}

	/// <summary>The host's state store, in memory: what a client saved is what its next run loads.</summary>
	/// <summary>A client's local log in memory, in arrival order, that drops records like IndexedDB does when compacted, and loses events on request.</summary>
	sealed class TruncatableLog : IAppendStorage<Event, (Guid, Guid)>, ITruncatableAppendStorage<(Guid, Guid)>, ITailAppendStorage<Event, (Guid, Guid)>
	{
		readonly SortedDictionary<(Guid, Guid), Event> _events = new(Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)));

		public bool CanTruncate => true;

		public bool CanAppendAtTail => true;

		/// <summary>Whether a snapshot appended at the tail fails, as a full disk fails a write.</summary>
		public bool RefusesSnapshotsAtTail { get; set; }

		/// <summary>Whether the next range delete fails, once.</summary>
		public bool FailsNextDelete { get; set; }

		/// <summary>As IndexedDB's appendAtTail: only while the stream's last record is still <paramref name="expectedTail"/>.</summary>
		public Task<bool> AppendAtTailAsync(Event item, (Guid, Guid) expectedTail, CancellationToken cancellationToken = default)
		{
			if (RefusesSnapshotsAtTail && item is StreamSnapshotEvent)
			{
				throw new IOException("the disk is full");
			}
			var appended = false;
			lock (_events)
			{
				var tail = _events.Keys.LastOrDefault(key => key.Item1 == item.StreamId);
				if (tail == expectedTail && !_events.Values.Any(x => x.EventId == item.EventId))
				{
					_events.Add((item.StreamId, item.SequenceId), item);
					appended = true;
				}
			}
			return Task.FromResult(appended);
		}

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

		public Event? First
		{
			get
			{
				lock (_events)
				{
					return _events.Values.FirstOrDefault();
				}
			}
		}

		public int RemoveWhere(Func<Event, bool> lost)
		{
			lock (_events)
			{
				var gone = _events.Where(x => lost(x.Value)).Select(x => x.Key).ToList();
				foreach (var key in gone)
				{
					_events.Remove(key);
				}
				return gone.Count;
			}
		}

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
				after = [.. _events.Where(e => from == default || _events.Comparer.Compare(e.Key, from) > 0).Select(e => e.Value)];
			}
			foreach (var ev in after)
			{
				await Task.Yield();
				yield return ev;
			}
		}

		public Task DeleteBeforeAsync((Guid, Guid) before, CancellationToken cancellationToken = default)
		{
			if (FailsNextDelete)
			{
				FailsNextDelete = false;
				throw new IOException("the delete failed");
			}
			lock (_events)
			{
				foreach (var key in _events.Keys.Where(key => key.Item1 == before.Item1 && _events.Comparer.Compare(key, before) < 0).ToList())
				{
					_events.Remove(key);
				}
			}
			return Task.CompletedTask;
		}

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

	/// <summary>A source whose cut stops after its first record until the test lets it go on: a snapshot the master is still sending.</summary>
	sealed class StallingSnapshotSource(IStreamSnapshotSource inner, TaskCompletionSource stalled, Task resume) : IStreamSnapshotSource
	{
		public async Task<SnapshotCut?> CutAsync(Guid streamId, CancellationToken cancellationToken = default)
			=> await inner.CutAsync(streamId, cancellationToken) is { } cut ? new SnapshotCut(cut.Watermark, Stall(cut.Records), cut.DisposeAsync) : null;

		async IAsyncEnumerable<SnapshotRecord> Stall(IAsyncEnumerable<SnapshotRecord> records)
		{
			var sent = 0;
			await foreach (var record in records)
			{
				if (++sent == 2)
				{
					stalled.TrySetResult();
					await resume;
				}
				yield return record;
			}
		}
	}

	/// <summary>A source whose cut breaks off after some records: the master has sent part of a snapshot when it fails.</summary>
	sealed class FailingSnapshotSource(IStreamSnapshotSource inner, int failAfter) : IStreamSnapshotSource
	{
		public async Task<SnapshotCut?> CutAsync(Guid streamId, CancellationToken cancellationToken = default)
			=> await inner.CutAsync(streamId, cancellationToken) is { } cut ? new SnapshotCut(cut.Watermark, BreakOff(cut.Records), cut.DisposeAsync) : null;

		async IAsyncEnumerable<SnapshotRecord> BreakOff(IAsyncEnumerable<SnapshotRecord> records)
		{
			var sent = 0;
			await foreach (var record in records)
			{
				if (++sent > failAfter)
				{
					throw new InvalidOperationException("the cut broke off");
				}
				yield return record;
			}
		}
	}
}
#endif
