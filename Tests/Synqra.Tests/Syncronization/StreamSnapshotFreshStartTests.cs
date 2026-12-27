#if NET10_0_OR_GREATER
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>A page over a long log starts fresh from a real master's snapshot while a second tab holds the log too.</summary>
internal partial class StreamSnapshotSyncronizationTests
{
	[Test]
	public async Task A_fresh_start_stores_the_masters_snapshot_first_while_the_other_tab_waits()
	{
		var streamId = Guid.NewGuid();
		var hold = new SnapshotHold();
		var master = await StartHoldingMasterAsync(streamId, hold);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new SharedBrowserLogTests.SharedTailStore { ClearTakesMetadata = true, }; // as IndexedDB's clear does: the cursors and the schemas go too
		var other = await StartTabAsync(master, streamId, log, startsFresh: false);
		await ExpectSameSceneAsync(other, master, "the other tab holds the master's scene");
		await RenameAsync(other.StoreContext, ids[2], "sent before");
		await WaitForNamesAsync(master, "sent before");
		var kept = other.Host.Services.GetRequiredService<IEventReplicationStateStore>();
		await WaitUntilAsync(async () => (await kept.LoadAsync(streamId))?.LastSequenceFromMe == (await ReadLogAsync(other)).Last().SequenceId, "the kept state reaches the end of the log");
		var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		Replication(other).LocalLogReleased += reset => released.TrySetResult(reset);

		hold.Arm();
		var starting = StartTabAsync(master, streamId, log, startsFresh: true);
		await hold.Reached; // the log is empty, and its snapshot is on the way
		var late = RenameAsync(other.StoreContext, ids[3], "too late");
		await Task.Delay(300);
		await Assert.That(late.IsCompleted).IsFalse().Because("the other tab's write waits for the snapshot");
		await Assert.That(released.Task.IsCompleted).IsFalse();
		var fresh = await starting;
		var id = fresh.StoreContext.IdProvider.CreateComponentId();
		var own = AddAsync(fresh.StoreContext, id, id, new SnapshotSceneNode { Name = "made while loading", Size = 1, });
		await Task.Delay(300);
		await Assert.That(own.IsCompleted).IsFalse().Because("the fresh tab's own edit waits too: it must not come before the snapshot");
		hold.Release();

		await own;
		await WaitForSnapshotsAsync(fresh, 1);
		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue().Because("the hold ends with the snapshot, not with its time limit");
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await late);
		await Assert.That((await ReadLogAsync(fresh)).First() is StreamSnapshotEvent).IsTrue().Because("the snapshot is the new log's first record");
		await ExpectSameSceneAsync(fresh, master, "the fresh tab holds the master's scene");
		await RenameAsync(fresh.StoreContext, ids[4], "written after");
		await WaitForNamesAsync(master, "sent before", "made while loading", "written after");
		await Assert.That((await DescribeAsync(master)).Contains("too late")).IsFalse();

		await EndTabAsync(other);
		await EndTabAsync(fresh);
		var next = await StartTabAsync(master, streamId, log, startsFresh: false);
		await ExpectSameSceneAsync(next, master, "the next load holds the scene");
		await Assert.That(Replication(next).SnapshotsLoaded).IsEqualTo(0).Because("it resumes from the snapshot in the log");
	}

	/// <summary>The person works in the other tab: a Force Resync is refused, and that tab goes on, its edits kept by both tabs and the master.</summary>
	[Test]
	public async Task A_resync_is_refused_while_the_other_tab_is_in_use_and_its_edits_reach_the_master()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new SharedBrowserLogTests.SharedTailStore { ClearTakesMetadata = true, };
		var other = await StartTabAsync(master, streamId, log, startsFresh: false);
		var otherTab = log.Tabs.Single();
		await ExpectSameSceneAsync(other, master, "the other tab holds the master's scene");
		var resynced = await StartTabAsync(master, streamId, log, startsFresh: false);
		await ExpectSameSceneAsync(resynced, master, "the tab to resync holds the master's scene");
		var stored = log.Count;
		otherTab.InUse = true;

		await Assert.That(await Replication(resynced).TryClearLocalStorageAsync(TimeSpan.FromSeconds(1.5))).IsEqualTo(ClearOutcome.Busy);
		await Assert.That(log.Count).IsEqualTo(stored).Because("nothing was cleared");
		await RenameAsync(other.StoreContext, ids[3], "own rename");

		await WaitForNamesAsync(master, "own rename");
		await ExpectSameSceneAsync(other, master, "the tab in use");
		await ExpectSameSceneAsync(resynced, master, "the tab whose resync was refused goes on");
	}

	/// <summary>An edit made while another tab answers the resync: the resync waits for a later try, and the next load shows what the master holds.</summary>
	[Test]
	public async Task An_edit_made_during_a_force_resync_is_kept_and_shown_after_the_reload()
	{
		var streamId = Guid.NewGuid();
		var master = await StartMasterAsync(streamId, mongo: false);
		var ids = await BuildSceneAsync(master, SceneNodes);
		var log = new SharedBrowserLogTests.SharedTailStore { ClearTakesMetadata = true, };
		var tab = await StartTabAsync(master, streamId, log, startsFresh: false);
		await ExpectSameSceneAsync(tab, master, "the tab holds the master's scene");
		var slow = log.OpenTab();
		Task? rename = null;
		slow.YieldRequested += async _ =>
		{
			rename ??= RenameAsync(tab.StoreContext, ids[3], "during the resync");
			await Task.Delay(150);
		};

		await WaitUntilAsync(async () => await Replication(tab).TryClearLocalStorageAsync(TimeSpan.FromSeconds(1.5)) == ClearOutcome.Cleared, "a try after the edit reached the master wipes the log");
		await rename!;
		await EndTabAsync(tab);
		slow.Close();
		var next = await StartTabAsync(master, streamId, log, startsFresh: false);

		await WaitForNamesAsync(master, "during the resync");
		await WaitForSnapshotsAsync(next, 1);
		await ExpectSameSceneAsync(next, master, "the reloaded tab");
	}

	/// <summary>A tab over the shared log, its replication state a metadata record of it, as a browser keeps both.</summary>
	async Task<SynqraTestNode> StartTabAsync(SynqraTestNode master, Guid streamId, SharedBrowserLogTests.SharedTailStore log, bool startsFresh)
	{
		var node = new SynqraTestNode(streamId, builder =>
		{
			ConfigureScene(builder);
			var tab = log.OpenTab();
			builder.Services.Replace(ServiceDescriptor.Singleton<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>(sp => new BlobEventStorage(tab, sp.GetRequiredService<ISbxSerializerFactory>())));
			builder.Services.Replace(ServiceDescriptor.Singleton<IEventReplicationStateStore>(sp => new MetadataReplicationStateStore((IMetadataStorage)sp.GetRequiredService<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>())));
			if (startsFresh)
			{
				builder.Services.AddHostedService<FreshStart>();
			}
		})
		{
			Port = master.Port,
			HelloKind = ReplicationHelloKind.SubscribeTo,
		};
		await node.Started;
		await WaitForOnlineAsync(node);
		return node;
	}

	/// <summary>What an app does before anything reads the log: ahead of the replication's own start.</summary>
	sealed class FreshStart(EventReplicationService replication, EventReplicationConfig config) : IHostedLifecycleService
	{
		public async Task StartingAsync(CancellationToken cancellationToken)
		{
			config.StartFreshAfter = 1;
			await Assert.That(await replication.StartFreshIfLongAsync(cancellationToken)).IsTrue().Because("the other tab let go");
		}

		public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
	}
}
#endif
