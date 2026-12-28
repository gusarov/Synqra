using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;
using Synqra.BlobStorage.IndexedDb;
using Synqra.Projection.InMemory;
using Synqra.Tests.TestHelpers;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>
/// Browser tabs share one IndexedDB event log and do not talk to each other. Every tab's replication receives every pushed
/// event and appends it; every tab stamps with its own clock. The store decides instead: an append lands only at its tail
/// and once per EventId, in one transaction (here a lock, as IndexedDB serializes readwrite transactions across tabs).
/// </summary>
public class SharedBrowserLogTests : TestsStateManagement
{
	protected override void Register(IHostApplicationBuilder hostApplicationBuilder)
	{
		base.Register(hostApplicationBuilder);
		hostApplicationBuilder.Services.AddInMemorySynqraStore();
		hostApplicationBuilder.Services.AddSbxSerializer(ser => ser.Map(240, typeof(TestComponentNode))); // the events here carry it through SBX
		hostApplicationBuilder.Services.AddSingleton<SharedTailStore>();
		hostApplicationBuilder.Services.AddSingleton<IBlobStorage<(Guid Stream, Guid Sequence)>>(sp => sp.GetRequiredService<SharedTailStore>());
		hostApplicationBuilder.Services.Replace(ServiceDescriptor.Singleton<IAppendStorage<Event, (Guid Stream, Guid Sequence)>, BlobEventStorage>()); // the base host registers its own
		hostApplicationBuilder.Services.AddClientEventLog();
	}

	SharedTailStore Store => ServiceProvider.GetRequiredService<SharedTailStore>();

	/// <summary>This host is one tab; the second tab is its own event storage and log over the same store.</summary>
	IEventLog SecondTab()
	{
		var storage = new BlobEventStorage(Store, ServiceProvider.GetRequiredService<ISbxSerializerFactory>());
		return new ClientEventLog(storage, new EventSequencer(Options.Create(new EventSequencerOptions())));
	}

	[Test]
	public async Task Should_keep_one_copy_of_an_event_both_tabs_received()
	{
		var streamId = Guid.NewGuid();
		var eventId = Guid.CreateVersion7();
		var tabA = ServiceProvider.GetRequiredService<IEventLog>();
		var tabB = SecondTab();

		await tabA.AppendAsync(NodeAdded(streamId, eventId, Guid.NewGuid())); // each tab's replication deserialized its own copy
		await tabB.AppendAsync(NodeAdded(streamId, eventId, Guid.NewGuid()));

		await Assert.That(Store.Count).IsEqualTo(1);
	}

	[Test]
	public async Task Should_order_two_tabs_appends_by_the_store_not_by_a_tabs_clock()
	{
		var streamId = Guid.NewGuid();
		var tabA = ServiceProvider.GetRequiredService<IEventLog>();
		var tabB = SecondTab();
		var fromB = NodeAdded(streamId, Guid.CreateVersion7(), Guid.NewGuid());
		var fromA = NodeAdded(streamId, Guid.CreateVersion7(), Guid.NewGuid());
		Store.BeforeNextAppend = () => tabB.AppendAsync(fromB); // tab B lands between tab A's tail read and its append

		await tabA.AppendAsync(fromA);

		await Assert.That(Store.TailMoves).IsEqualTo(1);
		await Assert.That(fromB.SequenceId.CompareBigEndian(fromA.SequenceId)).IsLessThan(0); // tab A stamped again, after B
		var order = new List<Guid>();
		await foreach (var ev in tabA.ReadStreamAsync(streamId))
		{
			order.Add(ev.EventId);
		}
		await Assert.That(order).IsEquivalentTo([fromB.EventId, fromA.EventId]);
	}

	/// <summary>
	/// A command applied to the model whose events the log refused: the store tells its listeners, with the command the caller
	/// submitted and the storage's own exception, before the submit itself fails. Both write paths: the awaited one, and the
	/// synchronous one generated setters, collections and links use.
	/// </summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task Should_tell_of_a_command_the_model_shows_and_the_log_did_not_store(bool synchronous)
	{
		var streamId = Guid.NewGuid();
		var store = (IObjectStore)await ServiceProvider.GetRequiredService<IProjectionProvider>().GetAsync(streamId);
		var failures = CatchCommandFailures(store);
		var refusal = new IOException("another page cleared this local log");
		Store.BeforeNextAppend = () => Task.FromException(refusal);
		var command = AddNode(store, Guid.NewGuid());

		var thrown = await Assert.ThrowsAsync<IOException>(() => SubmitAsync(store, command, synchronous));

		await Assert.That(thrown).IsSameReferenceAs(refusal);
		await Assert.That(failures.Count).IsEqualTo(1);
		await Assert.That(failures[0].Kind).IsEqualTo(CommandFailureKind.AppliedNotStored);
		await Assert.That(failures[0].Exception).IsSameReferenceAs(refusal).Because("the exception itself, not a copy of its text");
		await Assert.That(failures[0].Command).IsSameReferenceAs(command);
		await Assert.That(store.GetCollection<TestComponentNode>().Count()).IsEqualTo(1).Because("the model shows the edit: nothing is rolled back");
		await Assert.That(Store.Count).IsEqualTo(0);
	}

	/// <summary>A command refused before any of its events was applied: told as not applied, the model as it was.</summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task Should_tell_of_a_command_that_was_not_applied(bool synchronous)
	{
		var store = (IObjectStore)await ServiceProvider.GetRequiredService<IProjectionProvider>().GetAsync(Guid.NewGuid());
		var failures = CatchCommandFailures(store);
		var command = AddNode(store, Guid.NewGuid());
		command.StreamId = Guid.NewGuid(); // another stream's command: refused

		var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => SubmitAsync(store, command, synchronous));

		await Assert.That(failures.Count).IsEqualTo(1);
		await Assert.That(failures[0].Kind).IsEqualTo(CommandFailureKind.NotApplied);
		await Assert.That(failures[0].Exception).IsSameReferenceAs(thrown);
		await Assert.That(failures[0].Command).IsSameReferenceAs(command);
		await Assert.That(store.GetCollection<TestComponentNode>().Count()).IsEqualTo(0);
	}

	/// <summary>A command that is stored tells nothing, and a listener that throws does not replace the command's own exception.</summary>
	[Test]
	public async Task Should_tell_nothing_of_a_stored_command_and_keep_the_exception_when_a_listener_throws()
	{
		var store = (IObjectStore)await ServiceProvider.GetRequiredService<IProjectionProvider>().GetAsync(Guid.NewGuid());
		var failures = CatchCommandFailures(store);
		await store.SubmitCommandAsync(AddNode(store, Guid.NewGuid()));
		await Assert.That(failures.Count).IsEqualTo(0);

		((ICommandFailureSource)store).CommandFailed += _ => throw new NotSupportedException("a listener's own fault");
		var refusal = new IOException("the store is down");
		Store.BeforeNextAppend = () => Task.FromException(refusal);

		var thrown = await Assert.ThrowsAsync<IOException>(() => store.SubmitCommandAsync(AddNode(store, Guid.NewGuid())));

		await Assert.That(thrown).IsSameReferenceAs(refusal);
		await Assert.That(failures.Count).IsEqualTo(1);
	}

	/// <summary>An append of no events is marked stored: a command that emitted none and failed later is not told as one whose events are in no log.</summary>
	[Test]
	public async Task Should_mark_an_append_of_no_events_as_stored()
	{
		var log = ServiceProvider.GetRequiredService<IEventLog>();
		var progress = new AppendProgress();

		await log.AppendBatchAsync([], progress, default);

		await Assert.That(progress.IsStored).IsTrue();
		await Assert.That(Store.Count).IsEqualTo(0);
	}

	/// <summary>A listener of the log's stored events throws: its exception reaches the submitter as it is, no failure is told, and a later catch-up does not apply the stored events again.</summary>
	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task Should_not_tell_a_stored_command_as_failed_when_a_listener_of_the_log_throws(bool synchronous)
	{
		var store = (IObjectStore)await ServiceProvider.GetRequiredService<IProjectionProvider>().GetAsync(Guid.NewGuid());
		var failures = CatchCommandFailures(store);
		var log = (ICommittedEventSource)ServiceProvider.GetRequiredService<IEventLog>();
		var fault = new NotSupportedException("a listener's own fault");
		Action<IEnumerable<Event>> faulty = _ => throw fault;
		log.EventsCommitted += faulty;

		var thrown = await Assert.ThrowsAsync<NotSupportedException>(() => SubmitAsync(store, AddNode(store, Guid.NewGuid()), synchronous));

		await Assert.That(thrown).IsSameReferenceAs(fault).Because("the listener's exception itself, not a copy and not a wrapper");
		var stored = Store.Count;
		await Assert.That(stored).IsGreaterThan(0).Because("the command's events are stored");
		await Assert.That(failures.Count).IsEqualTo(0).Because("a stored command is not a failed one");

		log.EventsCommitted -= faulty;
		await SubmitAsync(store, AddNode(store, Guid.NewGuid()), synchronous);

		await Assert.That(failures.Count).IsEqualTo(0);
		await Assert.That(store.GetCollection<TestComponentNode>().Count()).IsEqualTo(2).Because("the first command's events are stepped over, not applied again");
		await Assert.That(Store.Count).IsEqualTo(stored * 2).Because("nothing was written twice");
	}

	List<CommandFailure> CatchCommandFailures(IObjectStore store)
	{
		var failures = new List<CommandFailure>();
		((ICommandFailureSource)store).CommandFailed += failures.Add;
		return failures;
	}

	AddComponentCommand AddNode(IObjectStore store, Guid id)
	{
		var container = store.TypeMetadataProvider.GetTypeMetadata(typeof(TestComponentNode));
		return new AddComponentCommand
		{
			TargetTypeId = container.TypeId,
			CollectionId = container.CollectionId,
			TargetId = id,
			ComponentTypeId = container.TypeId,
			ComponentId = id,
			Data = new TestComponentNode { Name = "local" },
		};
	}

	/// <summary>The awaited submit, or the synchronous one of generated setters, collections and links: off the browser it blocks and throws.</summary>
	Task SubmitAsync(IObjectStore store, ISynqraCommand command, bool synchronous)
		=> synchronous ? Task.Run(() => store.SubmitCommand(command)) : store.SubmitCommandAsync(command);

	/// <summary>
	/// A projection used to move its cursor to its own write's stamp. An event another tab appended just before that write,
	/// not yet folded in here, then sat behind the cursor: skipped until a reload. Now the write catches up instead.
	/// </summary>
	[Test]
	public async Task Should_apply_another_tabs_event_that_landed_before_a_local_write()
	{
		var provider = ServiceProvider.GetRequiredService<IProjectionProvider>();
		var keeper = ServiceProvider.GetRequiredService<IProjectionKeeper>();
		var streamId = Guid.NewGuid();
		var projection = await provider.GetAsync(streamId);
		var store = (IObjectStore)projection;
		var container = store.TypeMetadataProvider.GetTypeMetadata(typeof(TestComponentNode));

		var foreignId = Guid.NewGuid();
		await SecondTab().AppendAsync(NodeAdded(streamId, Guid.CreateVersion7(), foreignId, container)); // not folded in here yet
		var localId = Guid.NewGuid();
		await store.SubmitCommandAsync(new AddComponentCommand
		{
			TargetTypeId = container.TypeId,
			CollectionId = container.CollectionId,
			TargetId = localId,
			ComponentTypeId = container.TypeId,
			ComponentId = localId,
			Data = new TestComponentNode { Name = "local" },
		});
		await keeper.MaintainAsync(projection);

		var nodes = store.GetCollection<TestComponentNode>().Select(n => store.GetId(n)).ToList();
		await Assert.That(nodes).Contains(foreignId);
		await Assert.That(nodes.Count(id => id == localId)).IsEqualTo(1); // its own write is not applied again from the log
	}

	[Test]
	public async Task Should_read_one_stream_of_a_log_holding_two()
	{
		var streams = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
		streams.Sort((a, b) => a.CompareBigEndian(b)); // the asked stream sorts first: a read that ran on would reach the other
		var log = SecondTab();
		var first = NodeAdded(streams[0], Guid.CreateVersion7(), Guid.NewGuid());
		var second = NodeAdded(streams[0], Guid.CreateVersion7(), Guid.NewGuid());
		await log.AppendAsync(first);
		await log.AppendAsync(second);
		await log.AppendAsync(NodeAdded(streams[1], Guid.CreateVersion7(), Guid.NewGuid()));
		var storage = new BlobEventStorage(Store, ServiceProvider.GetRequiredService<ISbxSerializerFactory>());

		var whole = await storage.GetAllAsync((streams[0], default)).Select(x => x.EventId).ToListAsync();
		var afterFirst = await storage.GetAllAsync((streams[0], first.SequenceId)).Select(x => x.EventId).ToListAsync();

		await Assert.That(whole).IsEquivalentTo([first.EventId, second.EventId]);
		await Assert.That(afterFirst).IsEquivalentTo([second.EventId]);
	}

	[Test]
	public async Task Should_start_fresh_from_a_long_log_the_master_holds_whole()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 3);
		var remembered = new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, ServerWatermark = Guid.CreateVersion7(), });
		var node = remembered.Saved!.MyNodeId;
		using var replication = CreateReplication(log, streamId, remembered, startFreshAfter: 2);

		await Assert.That(await replication.StartFreshIfLongAsync()).IsTrue();

		await Assert.That(await log.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(0);
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid)).Because("an empty log and no watermark: the next HELLO asks for the snapshot");
		await Assert.That(remembered.Saved.LastSequenceFromMe).IsEqualTo(default(Guid));
		await Assert.That(remembered.Saved.MyNodeId).IsEqualTo(node);
		await AppendNodesAsync(log, streamId, 1);
		await Assert.That(await log.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(1).Because("the cleared log takes and reads back new events");
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)] // IndexedDB's clearStore takes the metadata records with the events
	public async Task Should_leave_cursors_of_the_new_log_in_the_state_kept_beside_it(bool clearTakesMetadata)
	{
		var streamId = Guid.NewGuid();
		var storage = new BlobEventStorage(new SharedTailStore { ClearTakesMetadata = clearTakesMetadata, }.OpenTab(), ServiceProvider.GetRequiredService<ISbxSerializerFactory>());
		var log = new ClientEventLog(storage, new EventSequencer(Options.Create(new EventSequencerOptions())));
		var last = await AppendNodesAsync(log, streamId, 3);
		var kept = new MetadataReplicationStateStore(storage); // the state as a record of the log's own storage, as a browser keeps it
		var node = Guid.NewGuid();
		await kept.SaveAsync(streamId, new EventReplicationState { MyNodeId = node, LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, ServerWatermark = Guid.CreateVersion7(), });
		using var replication = CreateReplication(log, streamId, kept, startFreshAfter: 2);

		await Assert.That(await replication.StartFreshIfLongAsync()).IsTrue();

		var state = await kept.LoadAsync(streamId);
		await Assert.That(state).IsNotNull().Because("the clear must not take the cursors of the new log with it");
		await Assert.That((state!.LastSequenceFromMe, state.LastEventIdFromMe, state.ServerWatermark)).IsEqualTo((default(Guid), default(Guid), default(Guid))).Because("no cursor of the old log survives: the next HELLO asks for the snapshot");
		await Assert.That(state.MyNodeId).IsEqualTo(node);
	}

	[Test]
	public async Task Should_keep_a_long_log_holding_an_event_the_master_has_not_acknowledged()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var acknowledged = await AppendNodesAsync(log, streamId, 2);
		await AppendNodesAsync(log, streamId, 1);
		var remembered = new RememberedState(new EventReplicationState { LastEventIdFromMe = acknowledged.EventId, LastSequenceFromMe = acknowledged.SequenceId, });
		using var replication = CreateReplication(log, streamId, remembered, startFreshAfter: 2);

		await Assert.That(await replication.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(await log.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(3);
	}

	[Test]
	public async Task Should_start_fresh_once_an_idle_tab_let_go_and_refuse_what_it_writes_after()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		tabs.A.RefillWait = TimeSpan.FromMilliseconds(300); // no master here: the refill gives up, and the hold alone ends
		var released = CatchRelease(tabs.B);

		await Assert.That(await tabs.A.StartFreshIfLongAsync()).IsTrue();
		var write = tabs.LogB.AppendAsync(NodeAdded(streamId, Guid.CreateVersion7(), Guid.NewGuid())); // made while A holds the log alone
		await Task.Delay(50);
		await Assert.That(write.IsCompleted).IsFalse().Because("B's write waits until A is done");

		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await write); // B's copy and its schema records are the old log's
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(0).Because("nothing of B landed in the new log");
		await AppendNodesAsync(tabs.LogA, streamId, 1);
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(1);
	}

	[Test]
	public async Task Should_refuse_every_write_of_a_tab_whose_log_was_cleared()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		tabs.A.RefillWait = TimeSpan.FromMilliseconds(300);
		var released = CatchRelease(tabs.B);
		var cursors = new MetadataReplicationStateStore(new BlobEventStorage(tabs.TabB, ServiceProvider.GetRequiredService<ISbxSerializerFactory>()));

		await tabs.A.StartFreshIfLongAsync();
		var waiting = cursors.SaveAsync(streamId, new EventReplicationState { ServerWatermark = Guid.CreateVersion7(), }); // made while A holds the log alone
		await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
		var stored = Store.Count + Store.SchemaRecords;

		await Assert.ThrowsAsync<InvalidOperationException>(async () => await waiting);
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await cursors.SaveAsync(streamId, new EventReplicationState()));
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await AppendNodesAsync(tabs.LogB, streamId, 1));
		await Assert.That(Store.Count + Store.SchemaRecords).IsEqualTo(stored).Because("nothing was written");
	}

	/// <summary>The edit is in the log all tabs share, so whichever tab clears finds it, though the tab that made it is closed or frozen.</summary>
	[Test]
	public async Task Should_not_clear_an_edit_another_tab_stored_and_never_sent()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		await AppendNodesAsync(OpenLog(Store.OpenTab()), streamId, 1); // no replication over it: nobody declines

		await Assert.That(await tabs.A.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.NotSafe).Because("this page sees the unsent edit itself, before it asks B");
		await Assert.That(await tabs.TabB.AnswerReleaseAsync()).IsFalse().Because("B sees the unsent edit too and keeps the log");
		tabs.TabB.Close();
		await Assert.That(await tabs.A.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.NotSafe);
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(4);
	}

	/// <summary>
	/// The database does not open at the run's start, and would open at the next try. The run ends with the failure chained; it does
	/// not take the open that failed for a damaged log and clear the store over the database that opens after all.
	/// </summary>
	[Test]
	public async Task Should_clear_nothing_when_the_database_did_not_open_at_start()
	{
		var script = new RecordingScript { FailuresLeft = 1, };
		await using var blobs = new IndexedDbBlobStorage<(Guid Stream, Guid Sequence)>(
			  new IndexedDbJsInterop(new ScriptRuntime(script))
			, "log"
			, key => $"{key.Stream:N}{key.Sequence:N}"
			, text => (Guid.ParseExact(text[..32], "N"), Guid.ParseExact(text[32..], "N"))
			, new IndexedDbBlobStorageOptions()
			, null
			);
		var log = new ClientEventLog(new BlobEventStorage(blobs, ServiceProvider.GetRequiredService<ISbxSerializerFactory>()), new EventSequencer(Options.Create(new EventSequencerOptions())));
		var remembered = new RememberedState(new EventReplicationState { ServerWatermark = Guid.CreateVersion7(), LastEventIdFromMe = Guid.CreateVersion7(), });
		using var replication = CreateReplication(log, new EventReplicationConfig { StreamId = Guid.NewGuid(), Endpoint = "ws://127.0.0.1:1/", }, remembered);

		await replication.StartAsync(CancellationToken.None);
		var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await replication.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)));

		await Assert.That(failure!.InnerException).IsNotNull();
		await Assert.That(script.Calls).DoesNotContain("clearStore");
		await Assert.That(script.Calls).DoesNotContain("clearAlone");
		await Assert.That(remembered.Saves).IsEqualTo(0).Because("the saved cursors are kept as they were");
	}

	/// <summary>A record that cannot be read is never cleared nor stepped over: the clear throws with the storage's own exception inside, and the log stays.</summary>
	[Test]
	public async Task Should_keep_a_log_whose_unacknowledged_end_it_cannot_read()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		var tail = await Store.ReadTailAsync(streamId);
		await tabs.TabB.AppendAtTailAsync((streamId, Guid.CreateVersion7()), new byte[] { 2, 255, 255, 255, }, null, "damaged", tail);

		var fresh = await Assert.ThrowsAsync<InvalidOperationException>(async () => await tabs.A.StartFreshIfLongAsync());
		await Assert.That(fresh!.InnerException).IsNotNull().Because("the storage's own exception is there to look into");
		await Assert.That(Store.Count).IsEqualTo(4);
		await Assert.That(await tabs.TabB.AnswerReleaseAsync()).IsFalse().Because("asked by another tab, it keeps the log over the same record");
		var asked = 0;
		tabs.TabB.YieldRequested += _ =>
		{
			asked++;
			return Task.CompletedTask;
		};
		var resync = await Assert.ThrowsAsync<InvalidOperationException>(async () => await tabs.A.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1)));
		await Assert.That(resync!.InnerException).IsNotNull();
		await Assert.That(asked).IsEqualTo(0).Because("this page's own log is checked first: the other tab would decline over the same record, and the answer would be busy for ever");
		await Assert.That(Store.Count).IsEqualTo(4);
		tabs.TabB.Close();

		var last = await AppendNodesAsync(tabs.LogA, streamId, 1);
		using var acknowledged = CreateReplication(tabs.LogA, streamId, tabs.StateA, startFreshAfter: 0, new EventReplicationState { LastSequenceFromMe = last.SequenceId, });
		await Assert.That(await acknowledged.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.Cleared).Because("the damaged record is before the acknowledged one");
	}

	[Test]
	public async Task Should_keep_a_long_log_that_holds_another_streams_events_too()
	{
		var streamId = Guid.NewGuid();
		var otherStream = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 3);
		await AppendNodesAsync(log, otherStream, 1);
		using var replication = CreateReplication(log, streamId, new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, }), startFreshAfter: 2, new EventReplicationState { LastSequenceFromMe = last.SequenceId, });

		await Assert.That(await replication.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(await replication.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.NotSafe).Because("nothing says the master has the other stream's event");
		await Assert.That(Store.Count).IsEqualTo(4);
	}

	/// <summary>The master names the stream of such a client, so its configuration does not: the check must read what the log holds.</summary>
	[Test]
	public async Task Should_not_clear_an_unsent_edit_of_a_client_whose_stream_the_master_names()
	{
		var streamId = Guid.NewGuid();
		var tab = Store.OpenTab();
		var log = OpenLog(tab);
		var sent = await AppendNodesAsync(log, streamId, 1);
		await AppendNodesAsync(log, streamId, 1);
		var current = new EventReplicationState { LastSequenceFromMe = sent.SequenceId, };
		using var replication = CreateReplication(log, new EventReplicationConfig(), new RememberedState(new EventReplicationState()), current);

		await Assert.That(await replication.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.NotSafe);
		await Assert.That(await tab.AnswerReleaseAsync()).IsFalse().Because("asked by another tab, it declines over the same edit");
		await Assert.That(Store.Count).IsEqualTo(2);

		current.LastSequenceFromMe = (await log.ReadStreamAsync(streamId).LastAsync()).SequenceId;
		await Assert.That(await replication.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.Cleared).Because("everything is acknowledged now");
	}

	[Test]
	[Arguments(true)]
	[Arguments(false)]
	public async Task Should_keep_a_long_log_when_no_snapshot_can_come(bool offline)
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 3);
		var config = new EventReplicationConfig { StreamId = streamId, StartFreshAfter = 2, RequestSnapshot = offline, Endpoint = "ws://127.0.0.1:1/", }; // nobody listens there
		using var replication = CreateReplication(log, config, new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, }));

		await Assert.That(await replication.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(Store.Count).IsEqualTo(3);
	}

	/// <summary>One under way when the clear starts is seen by the check; one made after it waits, and lands behind the snapshot.</summary>
	[Test]
	public async Task Should_hold_its_own_edits_from_the_check_until_the_log_is_refilled()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		await AppendNodesAsync(log, streamId, 1);
		var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		Store.BeforeNextAppend = () => underWay.Task;
		var early = log.AppendAsync(NodeAdded(streamId, Guid.CreateVersion7(), Guid.NewGuid()));
		Task? late = null;
		var seen = 0;
		var snapshot = new StreamSnapshotEvent { EventId = Guid.CreateVersion7(), CommandId = Guid.CreateVersion7(), StreamId = streamId, Header = new SnapshotBegin { SnapshotId = Guid.CreateVersion7(), StreamId = streamId, Watermark = Guid.CreateVersion7(), FormatVersion = 1, TimeBase = default!, Types = [], }, Chunks = [], };

		var clearing = ((ISharedAppendStorage)log).ClearAloneAsync(new ClearRequest(TimeSpan.FromSeconds(1),
			async _ =>
			{
				seen = await log.ReadStreamAsync(streamId).CountAsync();
				late = log.AppendAsync(NodeAdded(streamId, Guid.CreateVersion7(), Guid.NewGuid()));
				return true;
			},
			async _ =>
			{
				await Task.Delay(50);
				await Assert.That(late!.IsCompleted).IsFalse();
				await log.AppendAsync(snapshot);
				return true;
			}));
		await Task.Delay(50);
		await Assert.That(seen).IsEqualTo(0).Because("the check waits for the edit under way");
		underWay.SetResult();

		await Assert.That(await clearing).IsEqualTo(ClearOutcome.Cleared);
		await early;
		await late!;
		await Assert.That(seen).IsEqualTo(2);
		var events = await log.ReadStreamAsync(streamId).ToListAsync();
		await Assert.That(events.Count).IsEqualTo(2);
		await Assert.That(events[0] is StreamSnapshotEvent).IsTrue();
	}

	/// <summary>Made while the other tab answers, an edit is not in the log for the check to see; wiped around, it would come first in the new log.</summary>
	[Test]
	public async Task Should_not_force_a_resync_around_an_edit_that_waits_for_it()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		Task? edit = null;
		tabs.TabB.YieldRequested += async _ =>
		{
			edit = AppendNodesAsync(tabs.LogA, streamId, 1);
			await Task.Delay(100);
		};

		await Assert.That(await tabs.A.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1.5))).IsEqualTo(ClearOutcome.NotSafe);
		await edit!;
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(4).Because("the edit lands behind what was there");
	}

	[Test]
	public async Task Should_refuse_an_edit_made_after_a_force_resync_found_the_log_safe()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 1);
		Task? edit = null;
		var state = new SavingState(() => edit ??= Store.Count == 0 ? AppendNodesAsync(log, streamId, 1) : null); // while the state is saved after the wipe
		using var replication = CreateReplication(log, new EventReplicationConfig { StreamId = streamId, }, state, new EventReplicationState { LastSequenceFromMe = last.SequenceId, });

		await Assert.That(await replication.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.Cleared);

		await Assert.That(edit is not null).IsTrue();
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await edit!);
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await AppendNodesAsync(log, streamId, 1)); // until the page reloads
		await Assert.That(Store.Count).IsEqualTo(0);
	}

	sealed class SavingState(Action saving) : IEventReplicationStateStore
	{
		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult<EventReplicationState?>(null);

		public Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			saving();
			return Task.CompletedTask;
		}
	}

	/// <summary>However a clear ends, the edits it held go on; one that never ends lets them fail, so nobody waits for ever.</summary>
	[Test]
	[Arguments("the refill throws")]
	[Arguments("the check throws")]
	[Arguments("the refill hangs")]
	[Arguments("the storage hangs")]
	public async Task Should_let_no_edit_wait_for_ever(string how)
	{
		var streamId = Guid.NewGuid();
		var tab = Store.OpenTab();
		var log = OpenLog(tab);
		await AppendNodesAsync(log, streamId, 1);
		((EventLog)log).HoldLimit = TimeSpan.FromMilliseconds(300);
		var never = new TaskCompletionSource<bool>();
		var clearing = ((ISharedAppendStorage)log).ClearAloneAsync(new ClearRequest(TimeSpan.FromMilliseconds(100),
			_ => how == "the check throws" ? throw new IOException("down") : how == "the storage hangs" ? never.Task : Task.FromResult(true),
			async ct => how == "the refill throws" ? throw new IOException("down") : await never.Task.WaitAsync(ct)));

		var edit = AppendNodesAsync(log, streamId, 1);

		if (how == "the storage hangs") // its clear may still come, so the edit is not let in: it fails
		{
			await Assert.ThrowsAsync<TimeoutException>(async () => await edit.WaitAsync(TimeSpan.FromSeconds(30)));
			never.SetResult(false);
			await Assert.That(await clearing).IsEqualTo(ClearOutcome.NotSafe);
			await AppendNodesAsync(log, streamId, 1);
		}
		else
		{
			await edit.WaitAsync(TimeSpan.FromSeconds(30));
			if (how == "the refill hangs")
			{
				await Assert.That(await clearing).IsEqualTo(ClearOutcome.Cleared);
			}
			else
			{
				await Assert.ThrowsAsync<IOException>(async () => await clearing);
			}
		}
	}

	[Test]
	public async Task Should_tell_a_tab_asked_twice_before_it_was_back()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		var released = CatchRelease(tabs.B);

		await tabs.TabB.AnswerReleaseAsync();
		await tabs.TabB.AnswerReleaseAsync();
		tabs.TabB.ComeBack(true);

		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
		await Assert.That(await CatchRelease(tabs.B).Task.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue().Because("a page that listens only now is told too");
	}

	/// <summary>The clear's time is over while the store is being emptied: the log is empty all the same, so the load takes the snapshot.</summary>
	[Test]
	public async Task Should_start_fresh_when_the_time_ran_out_while_the_log_was_emptied()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 3);
		var remembered = new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, ServerWatermark = Guid.CreateVersion7(), });
		var node = remembered.Saved!.MyNodeId;
		using var replication = CreateReplication(log, streamId, remembered, startFreshAfter: 2);
		replication.ReleaseWait = TimeSpan.FromMilliseconds(50);
		replication.RefillWait = TimeSpan.FromMilliseconds(300);
		((EventLog)log).HoldLimit = TimeSpan.FromSeconds(3); // enough for the check, even on a loaded machine
		Store.BeforeClear = limit =>
		{
			var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			limit.Register(() => over.TrySetResult());
			return over.Task;
		};

		await Assert.That(await replication.StartFreshIfLongAsync()).IsTrue();

		await Assert.That(await log.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(0);
		await Assert.That(remembered.Saved!.ServerWatermark).IsEqualTo(default(Guid)).Because("the next HELLO asks for the snapshot");
		await Assert.That(remembered.Saved.MyNodeId).IsEqualTo(node);
	}

	/// <summary>The log is empty and the run ended: whatever fails after that, the page must hear that it has to reload.</summary>
	[Test]
	public async Task Should_answer_cleared_when_saving_the_state_after_the_wipe_fails()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 1);
		using var replication = CreateReplication(log, new EventReplicationConfig { StreamId = streamId, }, new FailingState(Store), new EventReplicationState { LastSequenceFromMe = last.SequenceId, });

		await Assert.That(await replication.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.Cleared);
	}

	/// <summary>Refuses every save once the log is empty.</summary>
	sealed class FailingState(SharedTailStore store) : IEventReplicationStateStore
	{
		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult<EventReplicationState?>(null);

		public Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
			=> store.Count == 0 ? Task.FromException(new IOException("the store is down")) : Task.CompletedTask;
	}

	/// <summary>The wipe at start over a log that cannot be listed asks nobody; the other tabs must still write nothing into the new log.</summary>
	[Test]
	public async Task Should_refuse_the_writes_of_a_tab_whose_log_was_wiped_without_asking()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		var released = CatchRelease(tabs.B);

		await ((IClearableAppendStorage)tabs.LogA).ClearAllAsync();

		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await AppendNodesAsync(tabs.LogB, streamId, 1));
		await AppendNodesAsync(tabs.LogA, streamId, 1);
		await Assert.That(Store.Count).IsEqualTo(1);
	}

	[Test]
	public async Task Should_keep_a_long_log_when_an_edit_lands_as_the_other_tab_lets_go()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		var third = Store.OpenTab();
		var log = OpenLog(third);
		third.YieldRequested += async request => await AppendNodesAsync(log, streamId, 1); // after A looked, before A holds the log alone

		await Assert.That(await tabs.A.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(4);
	}

	[Test]
	public async Task Should_land_a_waiting_write_when_the_log_was_not_cleared_after_all()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		Store.OpenTab().Hung = true; // A waits for it in vain, while B has let go
		tabs.A.ReleaseWait = TimeSpan.FromMilliseconds(400);
		var released = CatchRelease(tabs.B);

		var starting = tabs.A.StartFreshIfLongAsync();
		await tabs.TabB.LetGo.WaitAsync(TimeSpan.FromSeconds(5));
		var write = tabs.LogB.AppendAsync(NodeAdded(streamId, Guid.CreateVersion7(), Guid.NewGuid()));
		await Assert.That(write.IsCompleted).IsFalse();

		await Assert.That(await starting).IsFalse();
		await write;
		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(4).Because("the edit is in the log: the next load sends it");
	}

	[Test]
	public async Task Should_never_save_the_old_cursor_of_a_tab_that_let_go()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		tabs.A.RefillWait = TimeSpan.FromMilliseconds(50);
		var released = CatchRelease(tabs.B);

		await tabs.A.StartFreshIfLongAsync();
		await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
		await Assert.That(await tabs.B.TryClearLocalStorageAsync(TimeSpan.Zero)).IsEqualTo(ClearOutcome.Busy).Because("B's run ended when it let go; it wipes nothing");
		await Assert.That(tabs.StateB.Saves).IsEqualTo(0);
	}

	[Test]
	public async Task Should_keep_a_long_log_while_another_tab_is_in_use()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		tabs.TabB.InUse = true;
		var released = CatchRelease(tabs.B);

		await Assert.That(await tabs.A.StartFreshIfLongAsync()).IsFalse();

		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(3);
		await AppendNodesAsync(tabs.LogB, streamId, 1); // B goes on as before
		await Assert.That(released.Task.IsCompleted).IsFalse();
	}

	[Test]
	public async Task Should_keep_a_long_log_another_tab_declines_over_its_unsent_edit()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId, unsentInB: true);
		var released = CatchRelease(tabs.B);

		await Assert.That(await tabs.A.StartFreshIfLongAsync()).IsFalse();

		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(3);
		await AppendNodesAsync(tabs.LogB, streamId, 1);
		await Assert.That(released.Task.IsCompleted).IsFalse().Because("B kept the log: its run goes on");
	}

	[Test]
	public async Task Should_ask_no_other_tab_while_this_one_holds_an_unsent_edit()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		await AppendNodesAsync(tabs.LogA, streamId, 1); // after the last one the master acknowledged
		var asked = 0;
		tabs.TabB.YieldRequested += request =>
		{
			asked++;
			return Task.CompletedTask;
		};

		await Assert.That(await tabs.A.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(asked).IsEqualTo(0);
	}

	[Test]
	public async Task Should_give_up_on_a_tab_that_does_not_answer()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		tabs.TabB.Hung = true;
		tabs.A.ReleaseWait = TimeSpan.FromMilliseconds(100);

		await Assert.That(await tabs.A.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(3);
	}

	[Test]
	public async Task Should_let_the_other_tab_go_on_when_its_third_tab_kept_the_log()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		var third = Store.OpenTab();
		third.InUse = true;
		var released = CatchRelease(tabs.B);

		await Assert.That(await tabs.A.StartFreshIfLongAsync()).IsFalse();

		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsFalse().Because("B let go for nothing: its run ended, its log was kept");
		await AppendNodesAsync(tabs.LogB, streamId, 1);
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(4);
	}

	[Test]
	public async Task Should_force_a_resync_once_the_other_tab_let_go_and_refuse_while_it_is_in_use()
	{
		var streamId = Guid.NewGuid();
		var tabs = await OpenTwoTabsAsync(streamId);
		tabs.TabB.InUse = true;

		await Assert.ThrowsAsync<InvalidOperationException>(async () => await tabs.A.ClearLocalStorageAsync());
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(3).Because("refused, nothing was wiped");

		tabs.TabB.InUse = false;
		var released = CatchRelease(tabs.B);
		await Assert.That(await tabs.A.TryClearLocalStorageAsync(TimeSpan.FromSeconds(1))).IsEqualTo(ClearOutcome.Cleared);

		await Assert.That(await released.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsTrue();
		await Assert.That(await tabs.LogA.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(0);
		await Assert.That(tabs.StateA.Saved!.LastSequenceFromMe).IsEqualTo(default(Guid));
	}

	[Test]
	public async Task Should_keep_a_long_log_with_no_record_of_the_masters_acknowledgements()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 3);
		var remembered = new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, }); // an older build's entry: no place in the log
		using var replication = CreateReplication(log, streamId, remembered, startFreshAfter: 2);

		await Assert.That(await replication.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(await log.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(3);
	}

	[Test]
	public async Task Should_keep_a_log_within_the_limit()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		var last = await AppendNodesAsync(log, streamId, 2);
		var remembered = new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, });
		using var replication = CreateReplication(log, streamId, remembered, startFreshAfter: 2);

		await Assert.That(await replication.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(await log.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(2);
	}

	IEventLog OpenLog(SharedTailStore.Tab tab)
		=> new ClientEventLog(new BlobEventStorage(tab, ServiceProvider.GetRequiredService<ISbxSerializerFactory>()), new EventSequencer(Options.Create(new EventSequencerOptions())));

	/// <summary>
	/// Two tabs of a browser over one store, each with its log and its replication (not run: there is no master here), over a long log
	/// the master acknowledged whole; with <paramref name="unsentInB"/>, B's own cursor is behind an edit of it.
	/// </summary>
	async Task<TwoTabs> OpenTwoTabsAsync(Guid streamId, bool unsentInB = false)
	{
		var tabA = Store.OpenTab();
		var tabB = Store.OpenTab();
		var logA = OpenLog(tabA);
		var logB = OpenLog(tabB);
		var first = await AppendNodesAsync(logA, streamId, 2);
		var last = await AppendNodesAsync(logA, streamId, 1);
		var stateA = new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, ServerWatermark = Guid.CreateVersion7(), });
		var stateB = new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, });
		var cursorB = new EventReplicationState { LastSequenceFromMe = unsentInB ? first.SequenceId : last.SequenceId, };
		var a = CreateReplication(logA, streamId, stateA, startFreshAfter: 2, new EventReplicationState { MyNodeId = stateA.Saved!.MyNodeId, LastSequenceFromMe = last.SequenceId, });
		var b = CreateReplication(logB, streamId, stateB, startFreshAfter: 0, cursorB);
		return new TwoTabs(tabB, logA, logB, a, b, stateA, stateB);
	}

	sealed record TwoTabs(SharedTailStore.Tab TabB, IEventLog LogA, IEventLog LogB, EventReplicationService A, EventReplicationService B, RememberedState StateA, RememberedState StateB);

	/// <summary>Completes with what the tab is told once it has the log again.</summary>
	TaskCompletionSource<bool> CatchRelease(EventReplicationService replication)
	{
		var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		replication.LocalLogReleased += reset => released.TrySetResult(reset);
		return released;
	}

	EventReplicationService CreateReplication(IEventLog log, Guid streamId, IEventReplicationStateStore remembered, int startFreshAfter, EventReplicationState? current = null)
	{
		var config = new EventReplicationConfig { StreamId = streamId, StartFreshAfter = startFreshAfter, };
		var replication = CreateReplication(log, config, remembered, current);
		replication.CanReachMasterAsync = _ => Task.FromResult(true); // there is none here
		return replication;
	}

	EventReplicationService CreateReplication(IEventLog log, EventReplicationConfig config, IEventReplicationStateStore remembered, EventReplicationState? current = null)
		=> new EventReplicationService(Options.Create(config), log, current ?? new EventReplicationState(), new SbxNetworkSerializationService(ServiceProvider.GetRequiredService<ISbxSerializerFactory>()), config: config, stateStore: remembered, snapshotFolding: new StreamSnapshotFolding());

	/// <summary>Appends that many new nodes; the last one, stamped.</summary>
	async Task<Event> AppendNodesAsync(IEventLog log, Guid streamId, int count)
	{
		Event last = null!;
		for (var i = 0; i < count; i++)
		{
			last = NodeAdded(streamId, Guid.CreateVersion7(), Guid.NewGuid());
			await log.AppendAsync(last);
		}
		return last;
	}

	sealed class RememberedState(EventReplicationState remembered) : IEventReplicationStateStore
	{
		public EventReplicationState? Saved { get; private set; } = remembered;

		public int Saves { get; private set; }

		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(Saved);

		public Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested(); // as a store over real storage does
			Saved = state;
			Saves++;
			return Task.CompletedTask;
		}
	}

	ComponentAddedEvent NodeAdded(Guid streamId, Guid eventId, Guid nodeId, TypeMetadata? container = null)
	{
		container ??= ServiceProvider.GetRequiredService<ITypeMetadataProvider>().GetTypeMetadata(typeof(TestComponentNode));
		return new ComponentAddedEvent
		{
			EventId = eventId,
			CommandId = Guid.NewGuid(),
			StreamId = streamId,
			TargetTypeId = container.TypeId,
			CollectionId = container.CollectionId,
			TargetId = nodeId,
			ComponentTypeId = container.TypeId,
			ComponentId = nodeId,
			Data = new TestComponentNode { Name = "pushed" },
		};
	}

	/// <summary>The IndexedDB contract in memory: one lock stands for IndexedDB's one-readwrite-transaction-at-a-time, across tabs.</summary>
	public sealed class SharedTailStore : ITailAppendBlobStorage<(Guid Stream, Guid Sequence)>
	{
		readonly SortedDictionary<(Guid Stream, Guid Sequence), byte[]> _blobs = new(Comparer<(Guid Stream, Guid Sequence)>.Create((a, b) => a.Stream.CompareBigEndian(b.Stream) is var first && first != 0 ? first : a.Sequence.CompareBigEndian(b.Sequence)));
		readonly HashSet<string> _tags = [];

		readonly List<Tab> _tabs = [];

		/// <summary>Runs before a hold alone empties the store, given the clear's token; the emptying takes none, as the page's script takes none.</summary>
		public Func<CancellationToken, Task>? BeforeClear { get; set; }

		/// <summary>The tabs open now, in the order they were opened.</summary>
		public IReadOnlyList<Tab> Tabs
		{
			get
			{
				lock (_tabs)
				{
					return [.. _tabs];
				}
			}
		}

		/// <summary>A tab's own connection to the store: it hears of the other tabs' appends, as tabs over one IndexedDB do.</summary>
		public Tab OpenTab()
		{
			var tab = new Tab(this);
			lock (_tabs)
			{
				_tabs.Add(tab);
			}
			return tab;
		}

		async Task TellClearedAsync(Tab wiper)
		{
			Tab[] others;
			lock (_tabs)
			{
				others = [.. _tabs.Where(tab => tab != wiper)];
			}
			foreach (var tab in others)
			{
				await tab.HearClearedAsync();
			}
		}

		void Forget(Tab tab)
		{
			lock (_tabs)
			{
				_tabs.Remove(tab);
			}
		}

		void TellOthers(Tab writer)
		{
			Tab[] others;
			lock (_tabs)
			{
				others = [.. _tabs.Where(tab => tab != writer)];
			}
			foreach (var tab in others)
			{
				tab.HearPeerAppend();
			}
		}

		/// <summary>One tab's view of the shared store: every read and write is the store's; an append that lands is told to the other tabs.</summary>
		public sealed class Tab(SharedTailStore store) : ITailAppendBlobStorage<(Guid Stream, Guid Sequence)>, IPeerAppendBlobStorage, IClearableBlobStorage, ISharedBlobStorage
		{
			public event Action? PeerAppended;

			public event Func<YieldRequest, Task>? YieldRequested;

			/// <summary>The person is working in this tab: it answers busy and keeps the store, its storage not asked.</summary>
			public bool InUse { get; set; }

			/// <summary>Neither frozen nor answering: a request to let go waits for it in vain.</summary>
			public bool Hung { get; set; }

			// Let go for another tab's clear: completes once this tab has the store again, true when it was cleared.
			TaskCompletionSource<bool>? _back;

			readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);

			/// <summary>Completes once this tab let go.</summary>
			public Task LetGo => _letGo.Task;

			/// <summary>The person closed this tab: nobody asks it any more.</summary>
			public void Close() => store.Forget(this);

			// Cleared under this tab's copy: every write is refused, as the page's script refuses it.
			volatile bool _stale;

			public Task<ClearOutcome> ClearAloneAsync(ClearRequest request, CancellationToken cancellationToken = default) => store.ClearAloneAsync(this, request, cancellationToken);

			/// <summary>Another tab asks to clear the store: true when this one lets go.</summary>
			public async Task<bool> AnswerReleaseAsync()
			{
				if (Hung)
				{
					await Task.Delay(Timeout.Infinite);
				}
				var letGo = !InUse;
				if (letGo)
				{
					var back = _back ?? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); // asked again before it was back: one answer for both
					var request = new YieldRequest(back.Task);
					foreach (var handler in YieldRequested?.GetInvocationList().Cast<Func<YieldRequest, Task>>() ?? [])
					{
						await handler(request);
					}
					letGo = !request.IsDeclined;
					if (letGo)
					{
						_back = back;
						_letGo.TrySetResult();
					}
				}
				return letGo;
			}

			/// <summary>This tab has the store again; cleared meanwhile, it refuses every write from now on.</summary>
			public void ComeBack(bool reset)
			{
				var back = Interlocked.Exchange(ref _back, null);
				if (back is not null)
				{
					_stale = reset;
					back.TrySetResult(reset);
				}
			}

			/// <summary>A write waits while this tab let go, and is refused once the store was cleared under it.</summary>
			async Task WaitWritableAsync()
			{
				var back = _back;
				if (back is not null)
				{
					await back.Task;
				}
				if (_stale)
				{
					throw new InvalidOperationException("Another tab cleared this local log; this tab writes nothing more.");
				}
			}

			public void HearPeerAppend() => PeerAppended?.Invoke();

			public async ValueTask<TailAppendResult> AppendAtTailAsync((Guid Stream, Guid Sequence) key, ReadOnlyMemory<byte> blob, string? json, string uniqueTag, (Guid Stream, Guid Sequence) expectedTail, CancellationToken cancellationToken = default)
			{
				await WaitWritableAsync();
				var outcome = await store.AppendAtTailAsync(key, blob, json, uniqueTag, expectedTail, cancellationToken);
				if (outcome == TailAppendResult.Appended)
				{
					store.TellOthers(this);
				}
				return outcome;
			}

			public ValueTask<(Guid Stream, Guid Sequence)> ReadTailAsync(Guid? partition = null, CancellationToken cancellationToken = default) => store.ReadTailAsync(partition, cancellationToken);

			public IAsyncEnumerable<(Guid Stream, Guid Sequence)> EnumerateKeysAsync(Guid? partition = null, (Guid Stream, Guid Sequence) after = default, CancellationToken cancellationToken = default) => store.EnumerateKeysAsync(partition, after, cancellationToken);

			public IAsyncEnumerable<((Guid Stream, Guid Sequence) Key, byte[] Blob)> EnumerateBlobsAsync(Guid? partition = null, (Guid Stream, Guid Sequence) after = default, CancellationToken cancellationToken = default) => store.EnumerateBlobsAsync(partition, after, cancellationToken);

			public ValueTask<byte[]> ReadBlobAsync((Guid Stream, Guid Sequence) key, CancellationToken cancellationToken = default) => store.ReadBlobAsync(key, cancellationToken);

			public async ValueTask WriteBlobAsync((Guid Stream, Guid Sequence) key, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default)
			{
				await WaitWritableAsync();
				await store.WriteBlobAsync(key, blob, cancellationToken);
			}

			public async ValueTask DeleteBlobAsync((Guid Stream, Guid Sequence) key, CancellationToken cancellationToken = default)
			{
				await WaitWritableAsync();
				await store.DeleteBlobAsync(key, cancellationToken);
			}

			public void RememberMetadataPath((Guid Stream, Guid Sequence) key, string path) => store.RememberMetadataPath(key, path);

			public async Task ClearAllAsync(CancellationToken cancellationToken = default)
			{
				await WaitWritableAsync();
				await store.ClearAllAsync();
				await store.TellClearedAsync(this);
			}

			/// <summary>Another tab cleared the store and asked nobody: this one writes nothing more, and hears so.</summary>
			public async Task HearClearedAsync()
			{
				_stale = true;
				foreach (var handler in YieldRequested?.GetInvocationList().Cast<Func<YieldRequest, Task>>() ?? [])
				{
					await handler(new YieldRequest(Task.FromResult(true)));
				}
			}

			public void Dispose()
			{
			}

			public ValueTask DisposeAsync() => ValueTask.CompletedTask;
		}

		/// <summary>Runs once, inside the next append before its checks: another tab's write landing in between.</summary>
		public Func<Task>? BeforeNextAppend { get; set; }

		public int TailMoves { get; private set; }

		/// <summary>The event records held; the metadata records beside them (in the metadata partition) are counted apart.</summary>
		public int Count
		{
			get
			{
				lock (_blobs)
				{
					return _blobs.Keys.Count(x => x.Stream != SynqraGuids.SynqraMetadataPartitionId);
				}
			}
		}

		public int SchemaRecords
		{
			get
			{
				lock (_blobs)
				{
					return _blobs.Keys.Count(x => x.Stream == SynqraGuids.SynqraMetadataPartitionId);
				}
			}
		}

		/// <summary>The path each metadata key was made from, as the store was told it.</summary>
		public Dictionary<(Guid Stream, Guid Sequence), string> MetadataPaths { get; } = new();

		public void RememberMetadataPath((Guid Stream, Guid Sequence) key, string path)
		{
			MetadataPaths[key] = path;
		}

		/// <summary>Runs once, before the next plain write lands: another writer's write in between.</summary>
		public Func<Task>? BeforeNextWrite { get; set; }

		/// <summary>Runs once, before the next listing of keys is taken: another writer's write in between.</summary>
		public Func<Task>? BeforeNextList { get; set; }

		/// <summary>Whether <see cref="ClearAllAsync"/> takes the metadata records too, as IndexedDB's clearStore does.</summary>
		public bool ClearTakesMetadata { get; init; }

		/// <summary>
		/// The clear of IndexedDB's hold alone: every other tab is asked to let go, and the clear runs only once all did within the wait.
		/// They have the store again once the refill is done or the clear given up, cleared ones refusing every write.
		/// </summary>
		public async Task<ClearOutcome> ClearAloneAsync(Tab asker, ClearRequest request, CancellationToken cancellationToken)
		{
			Tab[] others;
			lock (_tabs)
			{
				others = [.. _tabs.Where(x => x != asker)];
			}
			var answers = others.Select(x => (Tab: x, Answer: x.AnswerReleaseAsync())).ToArray();
			var outcome = ClearOutcome.Busy;
			var reset = false;
			try
			{
				if (await AllLetGoAsync([.. answers.Select(x => x.Answer)], request.Wait))
				{
					if (!await request.IsSafe(cancellationToken))
					{
						outcome = ClearOutcome.NotSafe;
					}
					else
					{
						await (BeforeClear?.Invoke(cancellationToken) ?? Task.CompletedTask);
						await ClearAllAsync();
						reset = true;
						outcome = ClearOutcome.Cleared;
						await request.Refill(cancellationToken);
					}
				}
			}
			finally
			{
				foreach (var (tab, answer) in answers)
				{
					_ = answer.ContinueWith(_ => tab.ComeBack(reset), TaskScheduler.Default); // one that lets go after the clear gave up is back at once
				}
			}
			return outcome;
		}

		/// <summary>False at the first tab that keeps the store, or once the wait is over.</summary>
		async Task<bool> AllLetGoAsync(List<Task<bool>> answers, TimeSpan wait)
		{
			var letGo = true;
			using var timeout = new CancellationTokenSource(wait);
			try
			{
				while (letGo && answers.Count > 0)
				{
					var answered = await Task.WhenAny(answers).WaitAsync(timeout.Token);
					answers.Remove(answered);
					letGo = await answered;
				}
			}
			catch (OperationCanceledException) when (timeout.IsCancellationRequested) // a tab that never answers: the clear gives up, as the page's script does
			{
				letGo = false;
			}
			return letGo;
		}

		/// <summary>
		/// A Force Resync's wipe: every event record and tag goes, for every tab. IndexedDB's clearStore takes the schema records too, and
		/// what another open tab writes next then cannot be read back (TODO.md): kept here unless <see cref="ClearTakesMetadata"/>.
		/// </summary>
		public Task ClearAllAsync()
		{
			lock (_blobs)
			{
				foreach (var key in _blobs.Keys.Where(x => ClearTakesMetadata || x.Stream != SynqraGuids.SynqraMetadataPartitionId).ToList())
				{
					_blobs.Remove(key);
				}
				_tags.Clear();
			}
			return Task.CompletedTask;
		}

		public ValueTask<(Guid Stream, Guid Sequence)> ReadTailAsync(Guid? partition = null, CancellationToken cancellationToken = default)
		{
			lock (_blobs)
			{
				return ValueTask.FromResult(_blobs.Keys.LastOrDefault(x => partition is null || x.Stream == partition));
			}
		}

		public async ValueTask<TailAppendResult> AppendAtTailAsync((Guid Stream, Guid Sequence) key, ReadOnlyMemory<byte> blob, string? json, string uniqueTag, (Guid Stream, Guid Sequence) expectedTail, CancellationToken cancellationToken = default)
		{
			var interleave = BeforeNextAppend;
			BeforeNextAppend = null;
			if (interleave is not null)
			{
				await interleave();
			}
			TailAppendResult outcome;
			lock (_blobs)
			{
				var tail = _blobs.Keys.LastOrDefault(x => x.Stream == key.Stream); // the tail of the key's partition
				if (_tags.Contains(uniqueTag))
				{
					outcome = TailAppendResult.Duplicate;
				}
				else if (tail != expectedTail)
				{
					TailMoves++;
					outcome = TailAppendResult.TailMoved;
				}
				else
				{
					_blobs.Add(key, blob.ToArray());
					_tags.Add(uniqueTag);
					outcome = TailAppendResult.Appended;
				}
			}
			return outcome;
		}

		public async IAsyncEnumerable<(Guid Stream, Guid Sequence)> EnumerateKeysAsync(Guid? partition = null, (Guid Stream, Guid Sequence) after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var interleave = BeforeNextList;
			BeforeNextList = null;
			if (interleave is not null)
			{
				await interleave();
			}
			List<(Guid Stream, Guid Sequence)> keys;
			lock (_blobs)
			{
				keys = [.. _blobs.Keys.Where(k => Admits(k, partition, after))];
			}
			foreach (var key in keys)
			{
				await Task.Yield();
				yield return key;
			}
		}

		public async IAsyncEnumerable<((Guid Stream, Guid Sequence) Key, byte[] Blob)> EnumerateBlobsAsync(Guid? partition = null, (Guid Stream, Guid Sequence) after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			List<KeyValuePair<(Guid Stream, Guid Sequence), byte[]>> records;
			lock (_blobs)
			{
				records = [.. _blobs.Where(r => Admits(r.Key, partition, after))];
			}
			foreach (var record in records)
			{
				await Task.Yield();
				yield return (record.Key, record.Value);
			}
		}

		// In the partition (any, when null) and strictly after the cursor (anywhere, when default).
		bool Admits((Guid Stream, Guid Sequence) key, Guid? partition, (Guid Stream, Guid Sequence) after)
			=> (partition is null || key.Stream == partition) && (after == default || _blobs.Comparer.Compare(key, after) > 0);

		public ValueTask<byte[]> ReadBlobAsync((Guid Stream, Guid Sequence) key, CancellationToken cancellationToken = default)
		{
			lock (_blobs)
			{
				return ValueTask.FromResult(_blobs[key]);
			}
		}

		public async ValueTask WriteBlobAsync((Guid Stream, Guid Sequence) key, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default)
		{
			var interleave = BeforeNextWrite;
			BeforeNextWrite = null;
			if (interleave is not null)
			{
				await interleave();
			}
			lock (_blobs)
			{
				_blobs.Add(key, blob.ToArray()); // a taken key is refused, as IndexedDB's add refuses it
			}
		}

		public ValueTask DeleteBlobAsync((Guid Stream, Guid Sequence) key, CancellationToken cancellationToken = default)
		{
			lock (_blobs)
			{
				_blobs.Remove(key);
			}
			return ValueTask.CompletedTask;
		}

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}
