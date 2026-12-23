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

		/// <summary>As IndexedDB's appendAtTail: only while the stream's last record is still <paramref name="expectedTail"/>.</summary>
		public Task<bool> AppendAtTailAsync(Event item, (Guid, Guid) expectedTail, CancellationToken cancellationToken = default)
		{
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
