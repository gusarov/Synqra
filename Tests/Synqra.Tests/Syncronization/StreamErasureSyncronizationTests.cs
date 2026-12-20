using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Synqra.AppendStorage;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

#if NET10_0_OR_GREATER
/// <summary>
/// A stream erased on the master (docs/model.md §11) is gone from its log and projection, its connected clients drop their copy, a
/// stale client that reconnects drops its copy too and resurrects nothing, a late uplink is refused, and every other stream is left
/// as it was. The master is the production configuration: the real endpoint over the Mongo log and projection.
/// </summary>
[NotInParallel] // the Mongo-backed masters share one mongod
internal class StreamErasureSyncronizationTests : BaseTest
{
	readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

	[Test]
	public async Task Erasing_a_stream_wipes_a_connected_client_and_leaves_other_streams()
	{
		var erased = Guid.NewGuid();
		var kept = Guid.NewGuid();
		var master = await StartMasterAsync(erased);
		var erasedLog = new ClearableClientLog();
		var client = await StartClientAsync(master, erased, erasedLog);
		var keptLog = new ClearableClientLog();
		var other = await StartClientAsync(master, kept, keptLog);
		await WriteAndSettleAsync(client, erasedLog, "to be erased");
		await WriteAndSettleAsync(other, keptLog, "kept");
		var keptEvents = await CountMasterEventsAsync(master, kept);

		await EraseAsync(master, erased);
		await WaitForAsync(Replication(client), () => Replication(client).IsStreamErased, "the connected client hears of the erase");

		await Assert.That(erasedLog.Count).IsEqualTo(0).Because("the client wiped its local log");
		await Assert.That(await CountMasterEventsAsync(master, erased)).IsEqualTo(0);
		await Assert.That(await CountDocumentsAsync(master, erased)).IsEqualTo(0);
		await Assert.That(await master.Host.Services.GetRequiredService<StreamErasure>().IsErasedAsync(erased)).IsTrue();
		await Assert.That(await CountMasterEventsAsync(master, kept)).IsEqualTo(keptEvents).Because("another stream keeps its events");
		await Assert.That(await CountDocumentsAsync(master, kept)).IsGreaterThan(0);
		await Assert.That(Replication(other).IsStreamErased).IsFalse();
		await Assert.That(keptLog.Count).IsGreaterThan(0);
		await WriteAndSettleAsync(other, keptLog, "still served"); // the other stream's client still writes
		await StopAsync(client, other, master);
	}

	[Test]
	public async Task A_stale_client_reconnecting_after_the_erase_drops_its_copy_and_resurrects_nothing()
	{
		var stream = Guid.NewGuid();
		var master = await StartMasterAsync(stream);
		var log = new ClearableClientLog();
		var client = await StartClientAsync(master, stream, log);
		await WriteAndSettleAsync(client, log, "written before the erase");
		await StopAsync(client); // the client goes away holding the stream
		var reloaded = log.CopyAsReloaded(master.Host.Services.GetRequiredService<INetworkSerializationService>());
		var held = reloaded.Count;

		await EraseAsync(master, stream);
		// Its next run starts from the log it kept and offers it again: no state store, so nothing counts as acknowledged.
		var stale = await StartClientAsync(master, stream, reloaded);
		await WaitForAsync(Replication(stale), () => Replication(stale).IsStreamErased, "the stale client hears of the erase");

		await Assert.That(held).IsGreaterThan(0).Because("the stale client held the stream's events");
		await Assert.That(reloaded.Count).IsEqualTo(0).Because("the stale client wiped its copy");
		await Assert.That(await CountMasterEventsAsync(master, stream)).IsEqualTo(0).Because("nothing it held came back");
		await Assert.That(await CountDocumentsAsync(master, stream)).IsEqualTo(0);
		await StopAsync(stale, master);
	}

	[Test]
	public async Task A_late_uplink_to_an_erased_stream_is_refused()
	{
		var stream = Guid.NewGuid();
		var master = await StartMasterAsync(stream);
		var log = new ClearableClientLog();
		var client = await StartClientAsync(master, stream, log);
		await WriteAndSettleAsync(client, log, "written before the erase");
		var late = log.Snapshot.First(e => e is ComponentAddedEvent);
		await StopAsync(client);
		await EraseAsync(master, stream);

		// A client of another build that does not know the erase notice: it reads past it and sends its event anyway.
		var serializer = master.Host.Services.GetRequiredService<INetworkSerializationService>();
		using var socket = new ClientWebSocket();
		await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{master.Port}/api/synqra/ws?stream={stream:D}"), CancellationToken.None);
		var hello = new byte[25];
		BitConverter.TryWriteBytes(hello, serializer.Magic);
		hello[24] = (byte)ReplicationHelloKind.UserDefaultMainStream;
		await socket.SendAsync(hello, WebSocketMessageType.Binary, true, CancellationToken.None);
		var magic = await ReceiveAsync(socket);
		var first = serializer.Deserialize<TransportOperation>(await ReceiveAsync(socket));
		late.SequenceId = default;
		await socket.SendOperationAsync(serializer, new EventEnvelope { Event = late }, CancellationToken.None);
		var answer = await ReceiveUntilAsync(socket, serializer, op => op is EventRejected or EventAccepted);

		await Assert.That(magic.Length).IsEqualTo(8);
		await Assert.That(first).IsTypeOf<StreamErased>().Because("the erase is the first thing a connection to an erased stream hears");
		await Assert.That(answer).IsTypeOf<EventRejected>();
		await Assert.That(((EventRejected)answer).Reason).Contains("erased");
		await Assert.That(await CountMasterEventsAsync(master, stream)).IsEqualTo(0);
		await Assert.That(await CountDocumentsAsync(master, stream)).IsEqualTo(0);
		await StopAsync(master);
	}

	[Test]
	public async Task Erasing_twice_and_erasing_an_absent_stream_succeed()
	{
		var stream = Guid.NewGuid();
		var master = await StartMasterAsync(stream);
		var log = new ClearableClientLog();
		var client = await StartClientAsync(master, stream, log);
		await WriteAndSettleAsync(client, log, "to be erased");
		await StopAsync(client);

		await EraseAsync(master, stream);
		await EraseAsync(master, stream);
		await EraseAsync(master, Guid.NewGuid()); // a stream nobody ever wrote

		await Assert.That(await CountMasterEventsAsync(master, stream)).IsEqualTo(0);
		await Assert.That(await CountDocumentsAsync(master, stream)).IsEqualTo(0);
		await StopAsync(master);
	}

	[Test]
	public async Task A_write_on_the_master_to_an_erased_stream_throws_and_stores_nothing()
	{
		var stream = Guid.NewGuid();
		var master = await StartMasterAsync(stream);
		await EraseAsync(master, stream);

		await Assert.ThrowsAsync<StreamErasedException>(async () =>
		{
			using (master.EnterStream())
			{
				var store = master.StoreContext;
				var task = store.TypeMetadataProvider.GetTypeMetadata(typeof(SampleTaskModel));
				var id = store.IdProvider.CreateComponentId();
				await store.SubmitCommandAsync(new AddComponentCommand
				{
					TargetTypeId = task.TypeId,
					CollectionId = task.CollectionId,
					TargetId = id,
					ComponentTypeId = task.TypeId,
					ComponentId = id,
					Data = new SampleTaskModel { Subject = "a REST write after the erase" },
				});
			}
		});
		await Assert.That(await CountMasterEventsAsync(master, stream)).IsEqualTo(0);
		await Assert.That(await CountDocumentsAsync(master, stream)).IsEqualTo(0);
		await StopAsync(master);
	}

	async Task<SynqraTestNode> StartMasterAsync(Guid streamId)
	{
		var master = new SynqraTestNode(streamId, builder => builder.Services.AddStreamErasure(), masterHost: true, useRealEndpoint: true, mongoMaster: true);
		await master.Started;
		return master;
	}

	async Task<SynqraTestNode> StartClientAsync(SynqraTestNode master, Guid streamId, ClearableClientLog log)
	{
		var client = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IAppendStorage<Event, (Guid, Guid)>>(log)) { Port = master.Port };
		await client.Started;
		await WaitForAsync(Replication(client), () => Replication(client).IsOnline, "the client is online");
		return client;
	}

	Task EraseAsync(SynqraTestNode master, Guid streamId) => master.Host.Services.GetRequiredService<StreamErasure>().EraseStreamAsync(streamId);

	/// <summary>Adds a task on the client and waits for the master's verdict on every event the write put in its log.</summary>
	async Task WriteAndSettleAsync(SynqraTestNode node, ClearableClientLog log, string subject)
	{
		var replication = Replication(node);
		var written = new HashSet<Guid>();
		var verdicts = new Dictionary<Guid, EventVerdict>();
		var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		void OnSettled(EventVerdict verdict)
		{
			lock (verdicts)
			{
				verdicts[verdict.EventId] = verdict;
				if (written.Count > 0 && written.All(verdicts.ContainsKey))
				{
					settled.TrySetResult();
				}
			}
		}
		replication.EventSettled += OnSettled;
		try
		{
			var before = log.Snapshot.Select(e => e.EventId).ToHashSet();
			node.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = subject });
			lock (verdicts)
			{
				written.UnionWith(log.Snapshot.Select(e => e.EventId).Where(id => !before.Contains(id)));
				if (written.All(verdicts.ContainsKey))
				{
					settled.TrySetResult();
				}
			}
			await WaitAsync(settled.Task, $"the master answers the write \"{subject}\"");
			await Assert.That(verdicts.Values.Where(v => written.Contains(v.EventId)).All(v => v.Refusal is null)).IsTrue().Because("the master stored the write");
		}
		finally
		{
			replication.EventSettled -= OnSettled;
		}
	}

	/// <summary>Waits until <paramref name="condition"/> holds, checked on every status change of the replication.</summary>
	async Task WaitForAsync(EventReplicationService replication, Func<bool> condition, string what)
	{
		var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		void Check()
		{
			if (condition())
			{
				reached.TrySetResult();
			}
		}
		replication.StatusChanged += Check;
		try
		{
			Check();
			await WaitAsync(reached.Task, what);
		}
		finally
		{
			replication.StatusChanged -= Check;
		}
	}

	async Task WaitAsync(Task task, string what)
	{
		try
		{
			await task.WaitAsync(_timeout);
		}
		catch (TimeoutException ex)
		{
			throw new TimeoutException($"Timed out waiting until {what}.", ex);
		}
	}

	async Task<byte[]> ReceiveAsync(ClientWebSocket socket)
	{
		var buffer = new byte[64 * 1024];
		using var message = new MemoryStream();
		ValueWebSocketReceiveResult result;
		do
		{
			result = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).AsTask().WaitAsync(_timeout);
			message.Write(buffer, 0, result.Count);
		}
		while (!result.EndOfMessage);
		return message.ToArray();
	}

	async Task<TransportOperation> ReceiveUntilAsync(ClientWebSocket socket, INetworkSerializationService serializer, Func<TransportOperation, bool> wanted)
	{
		TransportOperation operation;
		do
		{
			operation = serializer.Deserialize<TransportOperation>(await ReceiveAsync(socket));
		}
		while (!wanted(operation));
		return operation;
	}

	async Task<int> CountMasterEventsAsync(SynqraTestNode master, Guid streamId)
	{
		var count = 0;
		await foreach (var _ in master.Events.ReadStreamAsync(streamId))
		{
			count++;
		}
		return count;
	}

	/// <summary>The stream's documents in the master's projection, counted in Mongo itself: nothing tracked in memory answers.</summary>
	async Task<long> CountDocumentsAsync(SynqraTestNode master, Guid streamId)
		=> await master.Host.Services.GetRequiredService<IMongoDatabase>()
			.GetCollection<BsonDocument>("Components")
			.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_sid", new BsonBinaryData(streamId, GuidRepresentation.Standard)))
			;

	EventReplicationService Replication(SynqraTestNode node) => node.Host.Services.GetRequiredService<EventReplicationService>();

	async Task StopAsync(params SynqraTestNode[] nodes)
	{
		foreach (var node in nodes)
		{
			await node.Host.StopAsync();
			await node.Host.DisposeAsync();
		}
	}

	/// <summary>A client's local log in memory that can be wiped, as the browser's IndexedDB one can; it outlives the client's host.</summary>
	sealed class ClearableClientLog : IAppendStorage<Event, (Guid, Guid)>, IClearableAppendStorage
	{
		readonly SortedDictionary<(Guid, Guid), Event> _events = new(Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)));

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

		public IReadOnlyList<Event> Snapshot
		{
			get
			{
				lock (_events)
				{
					return [.. _events.Values];
				}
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

		public async IAsyncEnumerable<Event> GetAllAsync((Guid, Guid) from = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			List<Event> after;
			lock (_events)
			{
				after = [.. _events.Where(e => from == default || _events.Comparer.Compare(e.Key, from) > 0).Select(e => e.Value)];
			}
			foreach (var ev in after)
			{
				yield return ev;
			}
			await Task.CompletedTask;
		}

		/// <summary>The log as a reloaded page reads it back: its own copy of every event, not the instances the last run's store attached.</summary>
		public ClearableClientLog CopyAsReloaded(INetworkSerializationService serializer)
		{
			var copy = new ClearableClientLog();
			foreach (var ev in Snapshot)
			{
				var read = ((EventEnvelope)serializer.Deserialize<TransportOperation>(serializer.Serialize<TransportOperation>(new EventEnvelope { Event = ev }, new byte[64 * 1024]))).Event;
				read.StreamId = ev.StreamId; // the stream and the local stamp are the log's, not the wire's
				read.SequenceId = ev.SequenceId;
				copy._events.Add((read.StreamId, read.SequenceId), read);
			}
			return copy;
		}

		public Task ClearAllAsync(CancellationToken cancellationToken = default)
		{
			lock (_events)
			{
				_events.Clear();
			}
			return Task.CompletedTask;
		}

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => default;
	}
}
#endif
