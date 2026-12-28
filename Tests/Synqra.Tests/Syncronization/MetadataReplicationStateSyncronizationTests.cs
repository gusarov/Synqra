#if NET10_0_OR_GREATER
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.AppendStorage.InMemory;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>
/// The replication state kept as a metadata record of the storage that holds the client's log (<see cref="MetadataReplicationStateStore"/>):
/// the next run resumes from the watermark it names, and the log never reads it as an event.
/// </summary>
internal class MetadataReplicationStateSyncronizationTests : BaseTest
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
		var states = OpenStates(tab);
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
		foreach (var property in typeof(EventReplicationState).GetProperties()) // a property added later and not copied or stored fails here
		{
			await Assert.That(property.GetValue(known)).IsNotEqualTo(Guid.Empty).Because($"the known state sets {property.Name}");
			await Assert.That(property.GetValue(state)).IsEqualTo(property.GetValue(known)).Because(property.Name);
		}
	}

	IMetadataStorage OpenMetadata(SharedBrowserLogTests.SharedTailStore.Tab tab) => new BlobEventStorage(tab, new SbxFactory());

	MetadataReplicationStateStore OpenStates(SharedBrowserLogTests.SharedTailStore.Tab tab) => new(OpenMetadata(tab));

	sealed class SbxFactory : ISbxSerializerFactory
	{
		public ISbxSerializer CreateSerializer()
		{
			var serializer = new SbxSerializer();
			serializer.Snapshot();
			return serializer;
		}
	}

	// A state as the first release writes it, byte for byte: every later build has to read it. Never regenerate it.
	const string FirstReleaseRecord = "0301b7016d5ffd4401021111111122223333444455555555555502aaaaaaaabbbbccccddddeeeeeeeeeeee020403020106050807091011121314151602c0d0e0f0a0b080907060504030201000";

	[Test]
	public async Task A_state_the_first_release_wrote_is_read()
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var streamId = Guid.NewGuid();
		await tab.WriteMetadataAsync($".replication/{streamId:N}", Convert.FromHexString(FirstReleaseRecord));
		await ExpectKnownStateAsync(await OpenStates(tab).LoadAsync(streamId));
	}

	/// <summary>The record names its own versions: it is read by a build that finds no schema record in the store (a Force Resync in another tab took them).</summary>
	[Test]
	public async Task A_state_is_read_without_the_logs_schema_records()
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var streamId = Guid.NewGuid();
		await OpenStates(tab).SaveAsync(streamId, CreateKnownState());
		await Assert.That(await tab.ReadSchemaAsync(1)).IsNull();
		await ExpectKnownStateAsync(await OpenStates(tab).LoadAsync(streamId));
	}

	/// <summary>A state a newer build wrote (its version is unknown here), or a damaged one, is no state: the run resumes without it, and the next save replaces it.</summary>
	[Test]
	[Arguments("newer")]
	[Arguments("cut")]
	[Arguments("empty")]
	public async Task A_state_that_cannot_be_read_is_left_out(string damage)
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var streamId = Guid.NewGuid();
		var states = OpenStates(tab);
		await states.SaveAsync(streamId, CreateKnownState());
		var path = $".replication/{streamId:N}";
		var record = (await tab.ReadMetadataAsync(path))!;
		if (damage == "newer")
		{
			var at = record.AsSpan(4); // after the inline mark, the count and the two bytes of map id -92: the version
			System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(at, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(at) + 1);
			record = [.. record, .. new byte[16]];
		}
		else
		{
			record = damage == "cut" ? record[..20] : [];
		}
		await tab.WriteMetadataAsync(path, record);
		await Assert.That(await states.LoadAsync(streamId)).IsNull();
		await states.SaveAsync(streamId, CreateKnownState());
		await ExpectKnownStateAsync(await states.LoadAsync(streamId));
	}

	/// <summary>A saved state this build cannot read is logged as an error, and the run goes on without it: it syncs from the start.</summary>
	[Test]
	public async Task A_state_that_cannot_be_read_is_logged_as_an_error_and_the_run_goes_on()
	{
		var streamId = Guid.NewGuid();
		var master = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await master.Started;
		master.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "on the master" });
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		await OpenStates(tab).SaveAsync(streamId, CreateKnownState());
		var path = $".replication/{streamId:N}";
		var record = (await tab.ReadMetadataAsync(path))!;
		var at = record.AsSpan(4); // the version, as in A_state_that_cannot_be_read_is_left_out: a newer build's
		System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(at, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(at) + 1);
		record = [.. record, .. new byte[16]];
		await tab.WriteMetadataAsync(path, record);
		var entries = new CapturedEntries();
		EmergencyLog.Default.ForwardTo(entries);
		try
		{
			var client = await StartClientAsync(master, streamId, tab);

			await WaitUntilAsync(() => SubjectsOf(client).Contains("on the master"), "the client syncs without the state");
			var told = entries.Taken.Where(x => x.Text.Contains(path)).ToList();
			await Assert.That(told.Count).IsGreaterThan(0);
			await Assert.That(told.All(x => x.Level == LogLevel.Error)).IsTrue();
		}
		finally
		{
			EmergencyLog.Default.ForwardTo(null);
		}
	}

	/// <summary>Keeps what the emergency log forwards.</summary>
	sealed class CapturedEntries : ILoggerProvider, ILogger
	{
		public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Text)> Taken { get; } = new();

		public ILogger CreateLogger(string categoryName) => this;

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			=> Taken.Enqueue((logLevel, formatter(state, exception)));

		public void Dispose()
		{
		}
	}

	/// <summary>The same store over a log that holds no blobs at all: the state is kept as it was saved, and is no event of the log.</summary>
	[Test]
	public async Task An_in_memory_log_keeps_the_state_too()
	{
		var services = new ServiceCollection();
		services.AddAppendStorageInMemory<Event, (Guid, Guid)>(ev => (ev.StreamId, ev.SequenceId));
		services.AddSingleton<IEventReplicationStateStore, MetadataReplicationStateStore>();
		await using var provider = services.BuildServiceProvider();
		var states = provider.GetRequiredService<IEventReplicationStateStore>();
		var streamId = Guid.NewGuid();
		await Assert.That(await states.LoadAsync(streamId)).IsNull();
		var state = CreateKnownState();
		await states.SaveAsync(streamId, state);
		state.ServerWatermark = Guid.NewGuid(); // the replicator goes on
		await ExpectKnownStateAsync(await states.LoadAsync(streamId));
		await Assert.That(await states.LoadAsync(Guid.NewGuid())).IsNull();
		var events = 0;
		await foreach (var _ in provider.GetRequiredService<IAppendStorage<Event, (Guid, Guid)>>().GetAllAsync())
		{
			events++;
		}
		await Assert.That(events).IsEqualTo(0);
	}

	/// <summary>Saves that queue behind a write are written once, as the newest: what is read back is the last state saved.</summary>
	[Test]
	public async Task Saves_made_at_once_leave_the_newest_state()
	{
		var tab = new SharedBrowserLogTests.SharedTailStore().OpenTab();
		var states = OpenStates(tab);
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

	/// <summary>Twenty saves that queue behind a write cost one more write, of the newest state.</summary>
	[Test]
	public async Task Saves_queued_behind_a_write_are_written_once()
	{
		var metadata = new GatedMetadata();
		var states = new MetadataReplicationStateStore(metadata);
		var streamId = Guid.NewGuid();
		var saves = new List<Task> { states.SaveAsync(streamId, new EventReplicationState()), }; // waits at the gate
		var newest = default(Guid);
		for (var i = 0; i < 20; i++)
		{
			newest = Guid.CreateVersion7();
			saves.Add(states.SaveAsync(streamId, new EventReplicationState { ServerWatermark = newest, }));
		}
		metadata.Gate.SetResult();
		await Task.WhenAll(saves);
		await Assert.That(metadata.Written.Count).IsEqualTo(2);
		await Assert.That(metadata.Written[^1].ServerWatermark).IsEqualTo(newest);
	}

	/// <summary>Counts the writes, which wait at the gate.</summary>
	sealed class GatedMetadata : IMetadataStorage
	{
		public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public List<EventReplicationState> Written { get; } = new();

		public ValueTask<T?> ReadMetadataAsync<T>(string path, CancellationToken cancellationToken = default) where T : class => ValueTask.FromResult<T?>(null);

		public async ValueTask WriteMetadataAsync<T>(string path, T value, CancellationToken cancellationToken = default) where T : class
		{
			await Gate.Task;
			Written.Add((EventReplicationState)(object)value); // one write at a time
		}
	}

	/// <summary>Metadata belongs to the event log, whichever in-memory storage was registered first.</summary>
	[Test]
	public async Task Metadata_is_kept_by_the_event_logs_storage()
	{
		var services = new ServiceCollection();
		services.AddAppendStorageInMemory<Command, Guid>(command => command.CommandId);
		services.AddAppendStorageInMemory<Event, (Guid, Guid)>(ev => (ev.StreamId, ev.SequenceId));
		await using var provider = services.BuildServiceProvider();
		await Assert.That((object)provider.GetRequiredService<IMetadataStorage>()).IsSameReferenceAs(provider.GetRequiredService<IAppendStorage<Event, (Guid, Guid)>>());
	}

	[Test]
	public async Task An_event_log_that_keeps_no_metadata_is_named_in_the_error()
	{
		var services = new ServiceCollection();
		services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>, PlainLog>();
		services.AddAppendStorageInMemory<Event, (Guid, Guid)>(ev => (ev.StreamId, ev.SequenceId));
		await using var provider = services.BuildServiceProvider();
		var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IMetadataStorage>());
		await Assert.That(error.Message).Contains(nameof(PlainLog));
	}

	/// <summary>A host's own log storage, without the metadata capability.</summary>
	sealed class PlainLog : IAppendStorage<Event, (Guid, Guid)>
	{
		public Task AppendAsync(Event item, CancellationToken cancellationToken = default) => throw new NotSupportedException();

		public Task<Event> GetAsync((Guid, Guid) key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

		public IAsyncEnumerable<Event> GetAllAsync((Guid, Guid) from = default, CancellationToken cancellationToken = default) => throw new NotSupportedException();

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
		var rival = OpenStates(store.OpenTab());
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
		var states = OpenStates(store.OpenTab());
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
		var states = OpenStates(store.OpenTab());
		var other = OpenStates(store.OpenTab());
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
			builder.Services.Replace(ServiceDescriptor.Singleton<IEventReplicationStateStore>(sp => new MetadataReplicationStateStore((IMetadataStorage)sp.GetRequiredService<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>())));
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
