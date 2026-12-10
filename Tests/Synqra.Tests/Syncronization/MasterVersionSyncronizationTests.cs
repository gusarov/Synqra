using Microsoft.Extensions.DependencyInjection;
using Synqra.BinarySerializer;
using Synqra.Tests.SampleModels;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using System.Diagnostics;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>
/// A tab left open across a deploy runs the old build against the new master (docs/replication-version.md). SBX frames name no
/// schema versions, so the master's HELLO reply carries its build and its schema record: a client applies no frame it would
/// misread, halts and asks for a reload; on another build with agreeing schemas it asks for a reload and replicates on.
/// </summary>
internal class MasterVersionSyncronizationTests : BaseTest
{
	const int PropagationTimeoutMs = 30_000;

#if NET10_0_OR_GREATER
	[Test]
	public async Task Should_apply_no_frame_of_a_master_that_maps_a_type_at_another_schema_version()
	{
		var master = await StartMasterAsync(builder => { });
		var writer = await StartClientAsync(master, builder => { });
		var reader = default(SynqraTestNode);
		try
		{
			writer.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "in the backlog" });
			await WaitUntilAsync(async () => await CountEventsAsync(master) > 0, "the write is in the master's stream");

			reader = await StartClientAsync(master, builder => builder.Services.AddSbxSerializer(ser => ser.Map(101, 2025.5, typeof(SampleTaskModel)))); // another build: a type both map, at another schema
			var replication = Replication(reader);
			await EndAsync(replication);

			await Assert.That(replication.ReloadRequired).IsTrue();
			await Assert.That(replication.FramesReceived).IsEqualTo(0).Because("no frame is read before the schemas agree");
			await Assert.That(replication.FramesSent).IsEqualTo(0);
			await Assert.That(await CountEventsAsync(reader)).IsEqualTo(0);
			await Assert.That(replication.ServerWatermark).IsEqualTo(default(Guid));
		}
		finally
		{
			await StopAsync(reader, writer, master);
		}
	}

	[Test]
	public async Task Should_replicate_on_with_a_master_of_the_same_shared_schemas()
	{
		var master = await StartMasterAsync(builder => { });
		var reader = await StartClientAsync(master, builder => builder.Services.AddSbxSerializer(ser => ser.Map(102, typeof(TestCircle)))); // a type only this client maps is no conflict
		var writer = await StartClientAsync(master, builder => { });
		try
		{
			writer.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "replicated" });
			await WaitUntilAsync(() => Task.FromResult(reader.StoreContext.GetCollection<SampleTaskModel>().Count == 1), "the reader holds the write");

			var replication = Replication(reader);
			await Assert.That(replication.ReloadRequired).IsFalse().Because("the same build and the same shared schemas");
			await Assert.That(replication.ExecuteTask!.IsCompleted).IsFalse();
		}
		finally
		{
			await StopAsync(reader, writer, master);
		}
	}

	[Test]
	public async Task Should_ask_for_a_reload_and_replicate_on_with_a_master_of_another_build_and_the_same_schemas()
	{
		var master = await StartMasterAsync(builder => { }, build: "build-2");
		var reader = await StartClientAsync(master, builder => { }, build: "build-1");
		var writer = await StartClientAsync(master, builder => { }, build: "build-2");
		try
		{
			var replication = Replication(reader);
			await WaitUntilAsync(() => Task.FromResult(replication.ReloadRequired), "the reader is asked to reload onto the master's build");

			writer.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "replicated until the reload" });
			await WaitUntilAsync(() => Task.FromResult(reader.StoreContext.GetCollection<SampleTaskModel>().Count == 1), "the reader still takes the master's frames");

			await Assert.That(replication.ExecuteTask!.IsCompleted).IsFalse().Because("agreeing schemas read every frame right: the host reloads, replication does not halt");
			await Assert.That(Replication(writer).ReloadRequired).IsFalse().Because("the writer runs the master's build");
		}
		finally
		{
			await StopAsync(reader, writer, master);
		}
	}

	/// <summary>A type only the master maps passes the schema check; its frame halts the run where it comes, never skipped.</summary>
	[Test]
	public async Task Should_halt_at_a_frame_of_a_type_only_the_master_maps()
	{
		var master = await StartMasterAsync(builder => builder.Services.AddSbxSerializer(ser => ser.Map(102, typeof(TestCircle))));
		var writer = await StartClientAsync(master, builder => { });
		var reader = default(SynqraTestNode);
		try
		{
			writer.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "before the unknown type" });
			// The write is a command and its component: read the stream once the component is in, or it lands after the unknown one.
			await WaitUntilAsync(async () => (await ReadEventsAsync(master)).OfType<ComponentAddedEvent>().Any(), "the write is in the master's stream");
			var known = await ReadEventsAsync(master);
			var unknown = new ComponentAddedEvent
			{
				EventId = Guid.CreateVersion7(),
				CommandId = Guid.CreateVersion7(),
				StreamId = master.StreamId,
				TargetId = Guid.CreateVersion7(),
				TargetTypeId = Guid.CreateVersion7(),
				CollectionId = Guid.CreateVersion7(),
				ComponentId = Guid.CreateVersion7(),
				Data = new TestCircle { Label = "only the master knows me", Radius = 1 },
			};
			await master.Events.AppendAsync(unknown);
			var stored = (await ReadEventsAsync(master)).Single(x => x.EventId == unknown.EventId);

			reader = await StartClientAsync(master, builder => { });
			var replication = Replication(reader);
			await EndAsync(replication);

			var held = (await ReadEventsAsync(reader)).Select(x => x.EventId).ToArray();
			await Assert.That(replication.ReloadRequired).IsTrue();
			await Assert.That(held).IsEquivalentTo(known.Select(x => x.EventId)).Because("what came before it is applied, it is not");
			await Assert.That(replication.ServerWatermark.CompareBigEndian(stored.SequenceId) < 0).IsTrue().Because("the next run is sent it again");
		}
		finally
		{
			await StopAsync(reader, writer, master);
		}
	}

	[Test]
	public async Task Should_send_a_client_that_does_not_ask_the_magic_alone()
	{
		var master = await StartMasterAsync(builder => { });
		try
		{
			using var socket = new System.Net.WebSockets.ClientWebSocket();
			await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{master.Port}/api/synqra/ws?stream={master.StreamId:D}"), CancellationToken.None);
			var serializer = master.Host.Services.GetRequiredService<INetworkSerializationService>();
			var hello = new byte[25];
			BitConverter.TryWriteBytes(hello, serializer.Magic);
			hello[24] = (byte)ReplicationHelloKind.UserDefaultMainStream;
			await socket.SendAsync(hello, System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None);
			var buffer = new byte[64 * 1024];
			var reply = await socket.ReceiveAsync(buffer, CancellationToken.None);

			await Assert.That(reply.Count).IsEqualTo(8).Because("a client from before the version reply reads exactly the magic");
		}
		finally
		{
			await StopAsync(master);
		}
	}
#endif

	/// <summary>A master from before the version reply answers with the magic alone: it is older than this client, which halts and asks for a reload.</summary>
	[Test]
	public async Task Should_halt_and_ask_for_a_reload_when_the_master_names_no_version()
	{
		var streamId = Guid.NewGuid();
		var master = new SynqraTestNode(streamId, builder => { }, masterHost: true) { AnswersVersion = false };
		await master.Started;
		var client = new SynqraTestNode(streamId, builder => { }) { Port = master.Port };
		await client.Started;
		try
		{
			var replication = Replication(client);
			await EndAsync(replication);

			await Assert.That(replication.ReloadRequired).IsTrue();
			await Assert.That(replication.FramesReceived).IsEqualTo(0);
			await Assert.That(master.Connections).IsEqualTo(1).Because("a halted run does not connect again");
		}
		finally
		{
			await StopAsync(client, master);
		}
	}

	[Test]
	public async Task Should_replicate_with_a_master_that_names_its_version()
	{
		var streamId = Guid.NewGuid();
		var master = new SynqraTestNode(streamId, builder => { }, masterHost: true);
		await master.Started;
		var client = new SynqraTestNode(streamId, builder => { }) { Port = master.Port };
		await client.Started;
		try
		{
			var replication = Replication(client);
			await WaitUntilAsync(() => Task.FromResult(replication.IsCaughtUp), "the client is caught up");

			await Assert.That(replication.ReloadRequired).IsFalse();
		}
		finally
		{
			await StopAsync(client, master);
		}
	}

#if NET10_0_OR_GREATER
	async Task<SynqraTestNode> StartMasterAsync(Action<Microsoft.Extensions.Hosting.IHostApplicationBuilder> configure, string? build = null)
	{
		var master = new SynqraTestNode(Guid.NewGuid(), configure, masterHost: true, useRealEndpoint: true) { Build = build };
		await master.Started;
		return master;
	}

	async Task<SynqraTestNode> StartClientAsync(SynqraTestNode master, Action<Microsoft.Extensions.Hosting.IHostApplicationBuilder> configure, string? build = null)
	{
		var client = new SynqraTestNode(master.StreamId, configure) { Port = master.Port, RequestSnapshot = false, Build = build };
		await client.Started;
		return client;
	}
#endif

	EventReplicationService Replication(SynqraTestNode node) => node.Host.Services.GetRequiredService<EventReplicationService>();

	// The run ends by itself when it halts; a run that goes on fails the wait.
	async Task EndAsync(EventReplicationService replication)
	{
		await replication.ExecuteTask!.WaitAsync(TimeSpan.FromMilliseconds(PropagationTimeoutMs));
	}

	async Task<List<Event>> ReadEventsAsync(SynqraTestNode node)
	{
		var events = new List<Event>();
		await foreach (var ev in node.Events.GetAllAsync())
		{
			events.Add(ev);
		}
		return events;
	}

	async Task<int> CountEventsAsync(SynqraTestNode node) => (await ReadEventsAsync(node)).Count;

	async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
	{
		var sw = Stopwatch.StartNew();
		while (!await condition() && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		await Assert.That(await condition()).IsTrue().Because($"timed out waiting until {what}");
	}

	async Task StopAsync(params SynqraTestNode?[] nodes)
	{
		foreach (var node in nodes.OfType<SynqraTestNode>())
		{
			await node.Host.StopAsync();
			await node.Host.DisposeAsync();
		}
	}
}
