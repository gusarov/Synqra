using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;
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
	public async Task Should_keep_a_long_log_another_tab_holds_open()
	{
		var streamId = Guid.NewGuid();
		var log = OpenLog(Store.OpenTab());
		Store.OpenTab();
		var last = await AppendNodesAsync(log, streamId, 3);
		var remembered = new RememberedState(new EventReplicationState { LastEventIdFromMe = last.EventId, LastSequenceFromMe = last.SequenceId, });
		using var replication = CreateReplication(log, streamId, remembered, startFreshAfter: 2);

		await Assert.That(await replication.StartFreshIfLongAsync()).IsFalse();
		await Assert.That(await log.ReadStreamAsync(streamId).CountAsync()).IsEqualTo(3);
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

	EventReplicationService CreateReplication(IEventLog log, Guid streamId, IEventReplicationStateStore remembered, int startFreshAfter)
	{
		var config = new EventReplicationConfig { StreamId = streamId, StartFreshAfter = startFreshAfter, };
		return new EventReplicationService(Options.Create(config), log, new EventReplicationState(), new SbxNetworkSerializationService(ServiceProvider.GetRequiredService<ISbxSerializerFactory>()), config: config, stateStore: remembered);
	}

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

		public Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(Saved);

		public Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		{
			Saved = state;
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

		int CountOtherTabs(Tab tab)
		{
			lock (_tabs)
			{
				return _tabs.Count(x => x != tab);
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

			public Task<bool> IsOpenElsewhereAsync(CancellationToken cancellationToken = default) => Task.FromResult(store.CountOtherTabs(this) > 0);

			public void HearPeerAppend() => PeerAppended?.Invoke();

			public async ValueTask<TailAppendResult> AppendAtTailAsync((Guid Stream, Guid Sequence) key, ReadOnlyMemory<byte> blob, string? json, string uniqueTag, (Guid Stream, Guid Sequence) expectedTail, CancellationToken cancellationToken = default)
			{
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

			public ValueTask WriteBlobAsync((Guid Stream, Guid Sequence) key, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default) => store.WriteBlobAsync(key, blob, cancellationToken);

			public ValueTask DeleteBlobAsync((Guid Stream, Guid Sequence) key, CancellationToken cancellationToken = default) => store.DeleteBlobAsync(key, cancellationToken);

			public void RememberMetadataPath((Guid Stream, Guid Sequence) key, string path) => store.RememberMetadataPath(key, path);

			public Task ClearAllAsync(CancellationToken cancellationToken = default) => store.ClearAllAsync();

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

		/// <summary>
		/// A Force Resync's wipe: every event record and tag goes, for every tab. IndexedDB's clearStore takes the schema records too, and
		/// what another open tab writes next then cannot be read back (TODO.md): kept here, so a test of the fold does not depend on it.
		/// </summary>
		/// <summary>Whether <see cref="ClearAllAsync"/> takes the metadata records too, as IndexedDB's clearStore does.</summary>
		public bool ClearTakesMetadata { get; init; }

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
