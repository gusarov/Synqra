#if NET10_0_OR_GREATER
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;
using Synqra.Replication.BlobStorage;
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

	// The record as every build of version 1 lays it out: the version, then four big-endian Guids. Written out, so a change of it fails here.
	const string KnownRecord = "01"
		+ "11111111222233334444555555555555"
		+ "aaaaaaaabbbbccccddddeeeeeeeeeeee"
		+ "01020304050607080910111213141516"
		+ "f0e0d0c0b0a090807060504030201000"
		;

	EventReplicationState CreateKnownState() => new()
	{
		MyNodeId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
		LastEventIdFromMe = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
		LastSequenceFromMe = Guid.Parse("01020304-0506-0708-0910-111213141516"),
		ServerWatermark = Guid.Parse("f0e0d0c0-b0a0-9080-7060-504030201000"),
	};

	async Task ExpectKnownStateAsync(EventReplicationState? state)
	{
		var known = CreateKnownState();
		await Assert.That(state).IsNotNull();
		await Assert.That(state!.MyNodeId).IsEqualTo(known.MyNodeId);
		await Assert.That(state.LastEventIdFromMe).IsEqualTo(known.LastEventIdFromMe);
		await Assert.That(state.LastSequenceFromMe).IsEqualTo(known.LastSequenceFromMe);
		await Assert.That(state.ServerWatermark).IsEqualTo(known.ServerWatermark);
	}

	/// <summary>A newer build adds its fields at the end: this one reads those it knows and ignores the rest.</summary>
	[Test]
	[Arguments("")]
	[Arguments("2a")]
	[Arguments("99999999999999999999999999999999ff")]
	public async Task A_state_written_by_a_newer_build_is_read(string addedByANewerBuild)
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var streamId = Guid.NewGuid();
		await tab.WriteMetadataAsync($".replication/{streamId:N}", Convert.FromHexString(KnownRecord + addedByANewerBuild));
		await ExpectKnownStateAsync(await new BlobReplicationStateStore(tab).LoadAsync(streamId));
	}

	/// <summary>The other way: what this build writes is exactly the 65 bytes a newer one reads, its own later fields missing.</summary>
	[Test]
	public async Task A_state_is_written_as_a_newer_build_reads_it()
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var streamId = Guid.NewGuid();
		await new BlobReplicationStateStore(tab).SaveAsync(streamId, CreateKnownState());
		var stored = await tab.ReadMetadataAsync($".replication/{streamId:N}");
		await Assert.That(Convert.ToHexString(stored!).ToLowerInvariant()).IsEqualTo(KnownRecord);
	}

	/// <summary>An empty or short record, or one of another version, is no state: the run resumes without it, and the next save replaces it.</summary>
	[Test]
	[Arguments("")]
	[Arguments("01")]
	[Arguments("01111111112222333344445555555555")]
	[Arguments("02" + "11111111222233334444555555555555" + "aaaaaaaabbbbccccddddeeeeeeeeeeee" + "01020304050607080910111213141516" + "f0e0d0c0b0a090807060504030201000")]
	public async Task A_state_that_cannot_be_read_is_left_out(string record)
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var streamId = Guid.NewGuid();
		await tab.WriteMetadataAsync($".replication/{streamId:N}", Convert.FromHexString(record));
		var states = new BlobReplicationStateStore(tab);
		await Assert.That(await states.LoadAsync(streamId)).IsNull();
		await states.SaveAsync(streamId, CreateKnownState());
		await ExpectKnownStateAsync(await states.LoadAsync(streamId));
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

	/// <summary>
	/// Another tab writes the same stream's state between this tab's delete and add, so this tab's save is refused. That only keeps an
	/// older state: the tab still takes the master's events and raises EventsReceived, its writes still leave and settle.
	/// </summary>
	[Test]
	public async Task A_save_another_tab_refuses_stops_nothing()
	{
		var streamId = Guid.NewGuid();
		var master = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await master.Started;
		var store = new SharedBrowserLogTests.SharedTailStore();
		var client = await StartClientAsync(master, streamId, store.OpenTab());
		var rival = new BlobReplicationStateStore(store.OpenTab());
		var received = 0;
		Replication(client).EventsReceived += () => Interlocked.Increment(ref received);
		var settled = new System.Collections.Concurrent.ConcurrentDictionary<Guid, EventVerdict>();
		Replication(client).EventSettled += verdict => settled[verdict.EventId] = verdict;
		var refusing = true;
		var refused = 0;
		Func<Task>? refuse = null;
		refuse = async () =>
		{
			await rival.SaveAsync(streamId, new EventReplicationState()); // the other tab's write lands first: this one's add is refused
			Interlocked.Increment(ref refused);
			if (refusing)
			{
				store.BeforeNextWrite = refuse;
			}
		};
		store.BeforeNextWrite = refuse;

		master.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "from the master" });
		await WaitUntilAsync(() => SubjectsOf(client).Contains("from the master") && Volatile.Read(ref received) > 0, "the client takes the master's event and says so");
		for (var i = 0; i < 3; i++)
		{
			var before = (await EventsAsync(client.Events)).Select(ev => ev.EventId).ToHashSet();
			client.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = $"from the client {i}" });
			var mine = (await EventsAsync(client.Events)).Where(ev => !before.Contains(ev.EventId)).Select(ev => ev.EventId).ToList();
			await WaitUntilAsync(async () => mine.Count > 0 && mine.All(settled.ContainsKey) && mine.All((await EventsAsync(master.Events)).Select(ev => ev.EventId).ToHashSet().Contains), $"write {i} leaves, the master stores it and it settles");
		}
		refusing = false;
		await Assert.That(Volatile.Read(ref refused)).IsGreaterThan(0).Because("saves were refused meanwhile");
	}

	/// <summary>A save waits for the one being written: two at once would add the same copy twice (the stand-in's write is slowed here).</summary>
	[Test]
	public async Task Saves_of_one_tab_do_not_overlap()
	{
		var store = new SharedBrowserLogTests.SharedTailStore();
		var states = new BlobReplicationStateStore(store.OpenTab());
		var streamId = Guid.NewGuid();
		store.BeforeNextWrite = () => Task.Delay(200);
		var first = new EventReplicationState { ServerWatermark = Guid.CreateVersion7(), };
		var second = new EventReplicationState { MyNodeId = first.MyNodeId, ServerWatermark = Guid.CreateVersion7(), };
		var saving = states.SaveAsync(streamId, first);
		await Task.Delay(50); // the first is in its write
		await states.SaveAsync(streamId, second);
		await saving;
		await Assert.That((await states.LoadAsync(streamId))?.ServerWatermark).IsEqualTo(second.ServerWatermark);
	}

	/// <summary>
	/// A refused write is not lost: a newer save queued behind it found its state taken by that write, and writes it once it is back.
	/// </summary>
	[Test]
	public async Task A_refused_write_is_written_by_the_save_queued_behind_it()
	{
		var store = new SharedBrowserLogTests.SharedTailStore();
		var states = new BlobReplicationStateStore(store.OpenTab());
		var other = new BlobReplicationStateStore(store.OpenTab());
		var streamId = Guid.NewGuid();
		store.BeforeNextWrite = async () =>
		{
			await Task.Delay(200); // a write in progress, while two more saves queue
			store.BeforeNextWrite = () => other.SaveAsync(streamId, new EventReplicationState()); // the next write is refused
		};
		var busy = states.SaveAsync(streamId, new EventReplicationState { ServerWatermark = Guid.CreateVersion7(), });
		var refused = states.SaveAsync(streamId, new EventReplicationState { ServerWatermark = Guid.CreateVersion7(), });
		var newest = new EventReplicationState { ServerWatermark = Guid.CreateVersion7(), };
		var queued = states.SaveAsync(streamId, newest); // its state is the one the refused write takes
		await busy;
		await Assert.ThrowsAsync<ArgumentException>(async () => await refused); // the stand-in refuses a taken key as IndexedDB does
		await queued;
		await Assert.That((await states.LoadAsync(streamId))?.ServerWatermark).IsEqualTo(newest.ServerWatermark);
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
