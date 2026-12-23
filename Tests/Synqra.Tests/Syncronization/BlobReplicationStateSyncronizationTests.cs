#if NET10_0_OR_GREATER
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>
/// The replication state kept as a metadata record of the blob storage that holds the client's log (<see cref="BlobReplicationStateStore"/>):
/// the next run resumes from the watermark it names, and the log never reads it as an event.
/// </summary>
internal class BlobReplicationStateSyncronizationTests : BaseTest
{
	int PropagationTimeoutMs => 30_000;

	[Test]
	public async Task The_next_run_resumes_from_the_state_kept_beside_the_log()
	{
		var streamId = Guid.NewGuid();
		var master = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await master.Started;
		var store = new SharedBrowserLogTests.SharedTailStore();
		var tab = store.OpenTab();
		var client = await StartClientAsync(master, streamId, tab);
		for (var i = 0; i < 5; i++)
		{
			master.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"task {i}" });
		}
		await WaitUntilAsync(() => SubjectsOf(client).Count == 5, "the client holds the master's tasks");
		var states = new BlobReplicationStateStore(tab);
		var last = (await EventsAsync(master.Events)).Last().SequenceId;
		await WaitUntilAsync(async () => (await states.LoadAsync(streamId))?.ServerWatermark == last, "the state names the master's last event");
		await Assert.That((await EventsAsync(client.Events)).Count).IsEqualTo((await EventsAsync(master.Events)).Count).Because("the state is no record of the log");
		await client.Host.StopAsync();

		var before = (await EventsAsync(master.Events)).Count;
		master.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written while the client was away" });
		var delta = (await EventsAsync(master.Events)).Count - before;
		var next = await StartClientAsync(master, streamId, store.OpenTab());
		await WaitUntilAsync(() => SubjectsOf(next).Contains("written while the client was away"), "the next run takes what it missed");
		await Task.Delay(500);
		await Assert.That(Replication(next).FramesReceived).IsEqualTo(delta).Because("it resumes from the kept watermark, not from the start");
	}

	[Test]
	public async Task A_state_written_by_a_newer_build_is_read()
	{
		var store = new SharedBrowserLogTests.SharedTailStore();
		var tab = store.OpenTab();
		var streamId = Guid.NewGuid();
		var watermark = Guid.CreateVersion7();
		await tab.WriteMetadataAsync($".replication/{streamId:N}", System.Text.Encoding.UTF8.GetBytes($$"""{"MyNodeId":"{{Guid.NewGuid()}}","ServerWatermark":"{{watermark}}","AddedByANewerBuild":42}"""));
		var state = await new BlobReplicationStateStore(tab).LoadAsync(streamId);
		await Assert.That(state?.ServerWatermark).IsEqualTo(watermark);
	}

	/// <summary>Saves that queue behind a write are written once, as the newest: what is read back is the last state saved.</summary>
	[Test]
	public async Task Saves_made_at_once_leave_the_newest_state()
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var states = new BlobReplicationStateStore(tab);
		var streamId = Guid.NewGuid();
		var marks = Enumerable.Range(0, 20).Select(_ => Guid.CreateVersion7()).ToList();
		var state = new EventReplicationState();
		var saves = new List<Task>();
		foreach (var mark in marks)
		{
			state.ServerWatermark = mark;
			saves.Add(states.SaveAsync(streamId, state));
		}
		await Task.WhenAll(saves);
		await Assert.That((await states.LoadAsync(streamId))?.ServerWatermark).IsEqualTo(marks[^1]);
	}

	async Task<SynqraTestNode> StartClientAsync(SynqraTestNode master, Guid streamId, SharedBrowserLogTests.SharedTailStore.Tab tab)
	{
		var node = new SynqraTestNode(streamId, builder =>
		{
			builder.Services.Replace(ServiceDescriptor.Singleton<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>(sp => new BlobEventStorage(tab, sp.GetRequiredService<ISbxSerializerFactory>())));
			builder.Services.Replace(ServiceDescriptor.Singleton<IEventReplicationStateStore>(new BlobReplicationStateStore(tab)));
		})
		{
			Port = master.Port,
			HelloKind = ReplicationHelloKind.SubscribeTo, // names its stream, as a browser does: the state is kept under it
			RequestSnapshot = false,
		};
		await node.Started;
		var sw = Stopwatch.StartNew();
		while (!node.StoreContext.IsOnline() && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		return node;
	}

	List<string?> SubjectsOf(SynqraTestNode node) => node.StoreContext.GetCollection<SampleTaskModel>().Select(task => task.Subject).ToList();

	EventReplicationService Replication(SynqraTestNode node) => node.Host.Services.GetRequiredService<EventReplicationService>();

	async Task<List<Event>> EventsAsync(IEventLog log)
	{
		var events = new List<Event>();
		await foreach (var ev in log.GetAllAsync())
		{
			events.Add(ev);
		}
		return events;
	}

	async Task WaitUntilAsync(Func<bool> condition, string what) => await WaitUntilAsync(() => Task.FromResult(condition()), what);

	async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
	{
		var sw = Stopwatch.StartNew();
		while (!await condition() && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		await Assert.That(await condition()).IsTrue().Because($"timed out waiting until {what}");
	}
}
#endif
