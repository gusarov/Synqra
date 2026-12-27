using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using System.Text.RegularExpressions;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

#if NET10_0_OR_GREATER
// What a client holds survives any snapshot folded over it: each case here lost data with client log compaction (#230), most with compaction idle.
// A log over the browser's shared store (BlobEventStorage), a snapshot the test holds back, and the same log read again by a new run.
internal partial class StreamSnapshotSyncronizationTests
{
	const string KeepsOwnWrites = "KeepsOwnWrites";

	/// <summary>A node made and renamed while the page is still loading disappears when the snapshot arrives, and stays gone after a reload.</summary>
	[Test]
	[Category(KeepsOwnWrites)]
	public async Task A_node_made_while_the_page_loads_survives_the_snapshot_that_arrives_after_it()
	{
		var streamId = Guid.NewGuid();
		var hold = new SnapshotHold();
		var master = await StartHoldingMasterAsync(streamId, hold);
		await BuildSceneAsync(master, SceneNodes);
		var browser = new Browser();
		hold.Arm();
		var page = await StartTabAsync(master, streamId, browser);
		await hold.Reached;

		var id = page.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(page.StoreContext, id, id, new SnapshotSceneNode { Name = "made", Size = 1, });
		await RenameAsync(page.StoreContext, id, "made while loading");
		hold.Release(); // the master hears nothing from this page before its snapshot is sent
		await WaitForSnapshotsAsync(page, 1);
		await WaitForNamesAsync(master, "made while loading");

		await Assert.That((await ReadLogAsync(page)).First() is StreamSnapshotEvent).IsFalse().Because("the own writes are in the log before the snapshot");
		using var losses = Assert.Multiple(); // the live loss and the one after a reload, both named
		await ExpectKeptAsync(page, master, "live", "made while loading");
		await Assert.That(await DescribeAsync(page)).IsEqualTo(await DescribeAsync(master));
		await EndTabAsync(page);
		var next = await StartTabAsync(master, streamId, browser);
		await ExpectKeptAsync(next, master, "after a reload", "made while loading");
		await Assert.That(await DescribeAsync(next)).IsEqualTo(await DescribeAsync(master));
	}

	/// <summary>Two tabs open a new stream together: what the user wrote in one, and what the master sent, disappears in both when the other's older snapshot arrives, and stays gone after a reload.</summary>
	[Test]
	[Category(KeepsOwnWrites)]
	public async Task Writes_between_the_snapshots_of_two_tabs_opened_together_stand_in_both()
	{
		var streamId = Guid.NewGuid();
		var hold = new SnapshotHold();
		var master = await StartHoldingMasterAsync(streamId, hold);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var browser = new Browser();
		var (first, slow) = await OpenTwoTabsAsync(master, streamId, browser, hold);

		var id = first.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(first.StoreContext, id, id, new SnapshotSceneNode { Name = "own node", Size = 1, });
		await RenameAsync(first.StoreContext, ids[3], "own rename");
		await RunOnMasterAsync(master, store => RenameAsync(store, ids[4], "master rename"));
		await ExpectSameSceneAsync(first, master, "the writes are in the shared log before the second snapshot");
		hold.Release();

		await ExpectKeptByBothTabsAndAReloadAsync(first, slow, master, browser, "own node", "own rename", "master rename");
	}

	/// <summary>Two tabs open a new stream together: another user's node and rename, received just before the second tab's older snapshot, disappear in both and stay gone after a reload.</summary>
	[Test]
	[Category(KeepsOwnWrites)]
	public async Task A_peers_writes_received_just_before_a_snapshot_that_lacks_them_stand_in_both_tabs()
	{
		var streamId = Guid.NewGuid();
		var hold = new SnapshotHold();
		var master = await StartHoldingMasterAsync(streamId, hold);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var browser = new Browser();
		var (first, slow) = await OpenTwoTabsAsync(master, streamId, browser, hold);
		var peer = await StartTabAsync(master, streamId, new Browser());
		await ExpectSameSceneAsync(peer, master, "the peer holds the master's scene");

		var id = peer.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(peer.StoreContext, id, id, new SnapshotSceneNode { Name = "peer node", Size = 1, });
		await RenameAsync(peer.StoreContext, ids[5], "peer rename");
		await WaitForNamesAsync(master, "peer node", "peer rename");
		await ExpectSameSceneAsync(first, master, "the peer's writes are in the shared log before the second snapshot");
		hold.Release();

		await ExpectKeptByBothTabsAndAReloadAsync(first, slow, master, browser, "peer node", "peer rename");
	}

	/// <summary>A new node with its position and link disappears, and existing nodes lose their rename, move, new label and new link, when a snapshot cut before them is stored after them; all stay gone after a reload.</summary>
	[Test]
	[Category(KeepsOwnWrites)]
	public async Task Own_node_facet_link_and_rename_survive_a_later_snapshot_that_lacks_them()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var browser = new Browser();
		var page = await StartTabAsync(master, streamId, browser);
		await ExpectSameSceneAsync(page, master, "the page holds the master's scene");
		var older = CopySnapshot(await FindSnapshotAsync(page), chunk => chunk.Payload);

		var id = page.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(page.StoreContext, id, id, new SnapshotSceneNode { Name = "own node", Size = 1, });
		await AddAsync(page.StoreContext, id, page.StoreContext.IdProvider.CreateComponentId(), new SnapshotScenePosition { X = 7, Y = 8, });
		await AddEdgeAsync(page.StoreContext, id, ids[6], 2);
		await RenameAsync(page.StoreContext, ids[7], "own rename");
		await MoveAsync(page, ids[8], 77);
		await AddAsync(page.StoreContext, ids[9], page.StoreContext.IdProvider.CreateComponentId(), new SnapshotSceneTag { Label = "own label", });
		await AddEdgeAsync(page.StoreContext, ids[10], ids[20], 99);
		string[] writes = [$"{id} own node 1 @7,8 [] -> [{ids[6]}:2]", "own rename", $"{ids[8]} node 8 80 @77,-8 [", "own label", $"{ids[20]}:99"];
		await ExpectSameSceneAsync(master, page, "the master has the own writes");
		await page.Host.Services.GetRequiredService<IEventLog>().AppendAsync(older);

		using var losses = Assert.Multiple(); // the live loss and the one after a reload, both named
		await ExpectKeptAsync(page, master, "live", writes);
		await EndTabAsync(page);
		var next = await StartTabAsync(master, streamId, browser);
		await ExpectKeptAsync(next, master, "after a reload", writes);
	}

	/// <summary>
	/// Force Resync in one tab: the other tab is told, and what the user writes there before it reloads is refused, not taken and then
	/// lost. Once it reloaded, what they write is kept by both tabs and the master.
	/// </summary>
	[Test]
	[Category(KeepsOwnWrites)]
	public async Task A_resync_in_one_tab_stops_the_other_until_it_reloads()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var browser = new Browser();
		var other = await StartTabAsync(master, streamId, browser);
		await ExpectSameSceneAsync(other, master, "the other tab holds the master's scene");
		var resynced = await StartTabAsync(master, streamId, browser);
		await ExpectSameSceneAsync(resynced, master, "the tab to resync holds the master's scene");

		var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		Replication(other).LocalLogReleased += reset => released.TrySetResult(reset);
		// Until its send loop has walked what it received, the other tab keeps the log.
		await WaitUntilAsync(async () => await Replication(resynced).TryClearLocalStorageAsync(TimeSpan.FromSeconds(1.5)) == ClearOutcome.Cleared, "the other tab let go and the log is wiped");
		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await RenameAsync(other.StoreContext, ids[3], "refused rename"));
		await EndTabAsync(resynced);
		await EndTabAsync(other);

		var reloaded = await StartTabAsync(master, streamId, browser);
		await WaitForSnapshotsAsync(reloaded, 1);
		var reloadedOther = await StartTabAsync(master, streamId, browser);
		await ExpectSameSceneAsync(reloadedOther, master, "the other tab holds the scene again");
		var id = reloadedOther.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(reloadedOther.StoreContext, id, id, new SnapshotSceneNode { Name = "own node", Size = 1, });
		await RenameAsync(reloadedOther.StoreContext, ids[3], "own rename");
		await WaitForNamesAsync(master, "own node", "own rename");

		await ExpectKeptAsync(reloadedOther, master, "in the tab that wrote", "own node", "own rename");
		await ExpectKeptAsync(reloaded, master, "in the resynced tab", "own node", "own rename");
	}

	/// <summary>A stored snapshot with a damaged chunk empties the page: every node it cannot read, and the user's own, disappears, and stays gone after a reload.</summary>
	[Test]
	[Category(KeepsOwnWrites)]
	public async Task A_later_snapshot_with_a_chunk_that_does_not_decode_takes_nothing_away()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var browser = new Browser();
		var page = await StartTabAsync(master, streamId, browser);
		await ExpectSameSceneAsync(page, master, "the page holds the master's scene");
		var damaged = CopySnapshot(await FindSnapshotAsync(page), chunk => chunk.Payload.ToArray().Take(5).ToArray());

		var id = page.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(page.StoreContext, id, id, new SnapshotSceneNode { Name = "own node", Size = 1, });
		await RenameAsync(page.StoreContext, ids[3], "own rename");
		await ExpectSameSceneAsync(master, page, "the master has the own writes");
		await page.Host.Services.GetRequiredService<IEventLog>().AppendAsync(damaged);

		using var losses = Assert.Multiple(); // the live loss and the one after a reload, both named
		await ExpectKeptAsync(page, master, "live", "own node", "own rename");
		await EndTabAsync(page);
		var next = await StartTabAsync(master, streamId, browser);
		await ExpectKeptAsync(next, master, "after a reload", "own node", "own rename");
	}

	/// <summary>One damaged chunk among good ones in a stored snapshot takes away the nodes, or the labels and links, it held, and the user's own writes; they stay gone after a reload.</summary>
	[Test]
	[Category(KeepsOwnWrites)]
	[Arguments(true)]
	[Arguments(false)]
	public async Task A_later_snapshot_with_one_bad_chunk_among_good_ones_takes_nothing_away(bool nodesInBadChunk)
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var browser = new Browser();
		var page = await StartTabAsync(master, streamId, browser);
		await ExpectSameSceneAsync(page, master, "the page holds the master's scene");
		var damaged = SplitSnapshot(page, await FindSnapshotAsync(page), budget: 256);
		var bad = nodesInBadChunk ? damaged.Chunks[1] : damaged.Chunks[^2]; // the nodes come first, then what hangs on them
		bad.Payload = bad.Payload.ToArray().Take(5).ToArray();

		var id = page.StoreContext.IdProvider.CreateComponentId();
		await AddAsync(page.StoreContext, id, id, new SnapshotSceneNode { Name = "own node", Size = 1, });
		await RenameAsync(page.StoreContext, ids[3], "own rename");
		await MoveAsync(page, ids[8], 77);
		string[] writes = ["own node", "own rename", $"{ids[8]} node 8 80 @77,-8 ["];
		await ExpectSameSceneAsync(master, page, "the master has the own writes");
		await page.Host.Services.GetRequiredService<IEventLog>().AppendAsync(damaged);

		using var losses = Assert.Multiple(); // the live loss and the one after a reload, both named
		await ExpectKeptAsync(page, master, "live", writes);
		await EndTabAsync(page);
		var next = await StartTabAsync(master, streamId, browser);
		await ExpectKeptAsync(next, master, "after a reload", writes);
	}

	// ---------------------------------------------------------------- tabs over one browser's log

	/// <summary>What the tabs of one browser share: the log and the saved cursors.</summary>
	sealed class Browser
	{
		public SharedBrowserLogTests.SharedTailStore Log { get; } = new();

		public RecordingStateStore State { get; } = new();
	}

	Task<SynqraTestNode> StartHoldingMasterAsync(Guid streamId, SnapshotHold hold)
		=> StartMasterAsync(streamId, mongo: false, configure: builder => builder.Services.AddSingleton<IStreamSnapshotSource>(sp => new HoldingSnapshotSource(new InMemoryStreamSnapshotSource(sp.GetRequiredService<IProjectionProvider>()), hold)));

	async Task<SynqraTestNode> StartTabAsync(SynqraTestNode master, Guid streamId, Browser browser)
	{
		var node = new SynqraTestNode(streamId, builder =>
		{
			ConfigureScene(builder);
			var tab = browser.Log.OpenTab();
			builder.Services.Replace(ServiceDescriptor.Singleton<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>(sp => new BlobEventStorage(tab, sp.GetRequiredService<ISbxSerializerFactory>())));
			builder.Services.AddSingleton<IEventReplicationStateStore>(browser.State);
		})
		{
			Port = master.Port,
			HelloKind = ReplicationHelloKind.SubscribeTo,
			CatchUpTimeout = TimeSpan.FromMinutes(5), // a held snapshot is not a dead connection, however slow the machine
		};
		await node.Started;
		await WaitForOnlineAsync(node);
		return node;
	}

	/// <summary>Both tabs find the log empty and ask for a snapshot; the slow one's is cut first and held back until the test releases it.</summary>
	async Task<(SynqraTestNode First, SynqraTestNode Slow)> OpenTwoTabsAsync(SynqraTestNode master, Guid streamId, Browser browser, SnapshotHold hold)
	{
		hold.Arm();
		var slow = await StartTabAsync(master, streamId, browser);
		await hold.Reached;
		var first = await StartTabAsync(master, streamId, browser);
		await ExpectSameSceneAsync(first, master, "the first tab holds the master's scene");
		return (first, slow);
	}

	async Task EndTabAsync(SynqraTestNode tab)
	{
		await tab.Host.StopAsync();
		await ((IAsyncDisposable)tab.Host).DisposeAsync();
	}

	async Task ExpectKeptByBothTabsAndAReloadAsync(SynqraTestNode first, SynqraTestNode slow, SynqraTestNode master, Browser browser, params string[] writes)
	{
		await WaitForSnapshotsAsync(slow, 1);
		await Assert.That((await ReadLogAsync(first)).Count(ev => ev is StreamSnapshotEvent)).IsEqualTo(2).Because("each tab stored the snapshot it asked for");
		await Assert.That((await ReadLogAsync(first)).Last() is StreamSnapshotEvent).IsTrue().Because("the older snapshot is stored after the writes");
		using var losses = Assert.Multiple(); // each tab's loss and the one after a reload, all named
		await ExpectKeptAsync(first, master, "live, in the first tab", writes);
		await ExpectKeptAsync(slow, master, "live, in the slow tab", writes);
		await EndTabAsync(first);
		await EndTabAsync(slow);
		var next = await StartTabAsync(master, first.StreamId, browser);
		await ExpectKeptAsync(next, master, "after a reload", writes);
	}

	/// <summary>
	/// Folds everything the tab's log holds, then reads once: nothing is waited for that could hide a loss. A second snapshot repeats a
	/// node's labels (TODO.md, "Client log compaction"), a defect older than compaction that loses nothing, so a label counts once here.
	/// </summary>
	async Task ExpectKeptAsync(SynqraTestNode tab, SynqraTestNode master, string when, params string[] writes)
	{
		await tab.Host.Services.GetRequiredService<IProjectionProvider>().GetAsync(tab.StreamId);
		var held = await DescribeAsync(tab);
		var missing = writes.Where(write => !held.Contains(write)).ToList();
		await Assert.That(string.Join(", ", missing)).IsEqualTo("").Because($"{when}: these writes stand, and the client holds {ReadNodes(tab.StoreContext).Count} nodes");
		await Assert.That(CountLabelsOnce(held)).IsEqualTo(CountLabelsOnce(await DescribeAsync(master))).Because($"{when}: the client holds what the master holds");
	}

	string CountLabelsOnce(string scene) => Regex.Replace(scene, @"(?<=\d \[)[^\]]*", labels => string.Join(", ", labels.Value.Split(", ").Distinct()));

	Task WaitForNamesAsync(SynqraTestNode node, params string[] names)
		=> WaitUntilAsync(async () =>
		{
			var scene = await DescribeAsync(node);
			return names.All(scene.Contains);
		}, $"the node holds {string.Join(", ", names)}");

	Task WaitForSnapshotsAsync(SynqraTestNode tab, int count)
		=> WaitUntilAsync(() => Task.FromResult(Replication(tab).SnapshotsLoaded == count), $"the tab stored {count} snapshots");

	async Task<List<Event>> ReadLogAsync(SynqraTestNode tab)
	{
		var events = new List<Event>();
		await foreach (var ev in tab.Host.Services.GetRequiredService<IEventLog>().ReadStreamAsync(tab.StreamId))
		{
			events.Add(ev);
		}
		return events;
	}

	async Task<StreamSnapshotEvent> FindSnapshotAsync(SynqraTestNode tab) => (await ReadLogAsync(tab)).OfType<StreamSnapshotEvent>().Single();

	/// <summary>The same state under ids of its own, as a second snapshot of the stream has.</summary>
	StreamSnapshotEvent CopySnapshot(StreamSnapshotEvent snapshot, Func<SnapshotChunk, byte[]> copyPayload)
		=> new()
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.CreateVersion7(),
			StreamId = snapshot.StreamId,
			Header = snapshot.Header,
			Chunks = snapshot.Chunks.Select(chunk => new SnapshotChunk { SnapshotId = chunk.SnapshotId, Index = chunk.Index, Count = chunk.Count, Payload = copyPayload(chunk), }).ToList(),
		};

	/// <summary>The same records under ids of its own, in chunks of <paramref name="budget"/> bytes: the scene fits in one chunk as the master sends it.</summary>
	StreamSnapshotEvent SplitSnapshot(SynqraTestNode tab, StreamSnapshotEvent snapshot, int budget)
	{
		var schema = new SnapshotSchema(tab.Host.Services.GetRequiredService<ISbxSerializerFactory>());
		var reader = new SnapshotChunkReader(schema.CreateReader(snapshot.Header));
		var serializer = schema.CreateWriter();
		var snapshotId = Guid.CreateVersion7();
		var writer = new SnapshotChunkWriter(serializer, snapshotId, budget);
		var chunks = new List<SnapshotChunk>();
		foreach (var record in snapshot.Chunks.SelectMany(reader.Read))
		{
			if (writer.Write(record) is { } chunk)
			{
				chunks.Add(chunk);
			}
		}
		if (writer.Complete() is { } last)
		{
			chunks.Add(last);
		}
		return new()
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.CreateVersion7(),
			StreamId = snapshot.StreamId,
			Header = schema.DescribeSnapshot(serializer, snapshot.StreamId, snapshotId, snapshot.Header.Watermark, writer.RecordCount),
			Chunks = chunks,
		};
	}

	Task MoveAsync(SynqraTestNode tab, Guid id, double x)
	{
		var position = ((IComponentContainer)ReadNodes(tab.StoreContext).Single(node => node.Id == id).Node).Components.OfType<SnapshotScenePosition>().Single();
		return ChangeAsync<SnapshotScenePosition>(tab.StoreContext, id, ((IIdentifiable<Guid>)position).Id, nameof(SnapshotScenePosition.X), x);
	}

	/// <summary>Holds back one snapshot, the next one cut after <see cref="Arm"/>, after its first record; later ones pass.</summary>
	sealed class SnapshotHold
	{
		readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
		readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
		int _armed;

		public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromMilliseconds(PropagationTimeoutMs));

		public Task Released => _released.Task;

		public void Arm() => Interlocked.Exchange(ref _armed, 1);

		public bool TryTake() => Interlocked.Exchange(ref _armed, 0) == 1;

		public void Reach() => _reached.TrySetResult();

		public void Release() => _released.TrySetResult();
	}

	sealed class HoldingSnapshotSource(IStreamSnapshotSource inner, SnapshotHold hold) : IStreamSnapshotSource
	{
		public async Task<SnapshotCut?> CutAsync(Guid streamId, CancellationToken cancellationToken = default)
		{
			var cut = await inner.CutAsync(streamId, cancellationToken);
			return cut is not null && hold.TryTake() ? new SnapshotCut(cut.Watermark, HoldBackAsync(cut.Records), cut.DisposeAsync) : cut;
		}

		async IAsyncEnumerable<SnapshotRecord> HoldBackAsync(IAsyncEnumerable<SnapshotRecord> records)
		{
			var sent = 0;
			await foreach (var record in records)
			{
				if (++sent == 2)
				{
					hold.Reach();
					await hold.Released;
				}
				yield return record;
			}
		}
	}
}
#endif
