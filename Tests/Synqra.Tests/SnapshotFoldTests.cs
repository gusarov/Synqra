using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synqra.BinarySerializer;
using Synqra.Projection.InMemory;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>The snapshot writer's chunks: every record lands in exactly one chunk, and the chunks are numbered without a gap.</summary>
public class SnapshotChunkWriterTests
{
	/// <summary>
	/// A record that does not fit in the open chunk closes it, and when that record is past the budget on its own its chunk is
	/// full at once. Closing both in one call returned only the second: the first was never sent, and a client waiting for its
	/// index reconnected and asked for the same snapshot forever.
	/// </summary>
	[Test]
	public async Task Should_hand_out_every_chunk_when_an_oversized_record_follows_smaller_ones()
	{
		var serializer = new SbxSerializer();
		serializer.Snapshot();
		var writer = new SnapshotChunkWriter(serializer, Guid.CreateVersion7(), budget: 256);
		var records = new List<SnapshotRecord>
		{
			new() { ComponentId = Guid.CreateVersion7(), Data = "small 1" },
			new() { ComponentId = Guid.CreateVersion7(), Data = "small 2" },
			new() { ComponentId = Guid.CreateVersion7(), Data = new string('x', 20_000) }, // past the budget and the open chunk's buffer
			new() { ComponentId = Guid.CreateVersion7(), Data = "small 3" },
		};

		var chunks = new List<SnapshotChunk>();
		foreach (var record in records)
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

		await Assert.That(chunks.Select(x => x.Index)).IsEquivalentTo(Enumerable.Range(0, chunks.Count).Select(x => (long)x));
		await Assert.That(writer.ChunkCount).IsEqualTo(chunks.Count);
		var reader = new SnapshotChunkReader(serializer);
		var read = chunks.SelectMany(reader.Read).ToList();
		await Assert.That(read.Select(x => x.ComponentId)).IsEquivalentTo(records.Select(x => x.ComponentId));
	}
}

/// <summary>A client's projection folding a stream snapshot: a record it cannot take costs that record only.</summary>
public class SnapshotFoldTests : TestsStateManagement
{
	protected override void Register(IHostApplicationBuilder hostApplicationBuilder)
	{
		base.Register(hostApplicationBuilder);
		hostApplicationBuilder.Services.AddInMemorySynqraStore();
		hostApplicationBuilder.Services.AddSbxSerializer(ser =>
		{
			ser.Map(250, typeof(TestComponentNode));
			ser.Map(251, typeof(TestUniqueComponent));
			ser.Map(252, typeof(TestTaggingComponent));
			ser.Map(253, typeof(HierarchyLink));
		});
	}

	/// <summary>
	/// A second unique facet on one entity is vetoed. The fold stepped over the whole snapshot at the first such record, and the
	/// client, whose watermark is already past the snapshot, was never sent the rest of the state again.
	/// </summary>
	[Test]
	public async Task Should_step_over_a_record_it_cannot_take_and_apply_the_rest()
	{
		var stream = Guid.NewGuid();
		var a = Guid.CreateVersion7();
		var b = Guid.CreateVersion7();
		var versionA = Guid.CreateVersion7();
		var snapshot = ComposeSnapshot(stream,
		[
			new() { ComponentId = a, Version = versionA, Data = new TestComponentNode { Name = "a" } },
			new() { ComponentId = b, Data = new TestComponentNode { Name = "b" } },
			new() { ComponentId = Guid.CreateVersion7(), Owner = a, Data = new TestUniqueComponent { Subject = "first" } },
			new() { ComponentId = Guid.CreateVersion7(), Owner = a, Data = new TestUniqueComponent { Subject = "vetoed" } },
			new() { ComponentId = Guid.CreateVersion7(), Owner = a, Data = new TestTaggingComponent { Tag = "after the veto" } },
			new() { ComponentId = Guid.CreateVersion7(), Owner = b, Data = new TestUniqueComponent { Subject = "b's own" } },
		]);
		var projection = (InMemoryProjection)ServiceProvider.GetRequiredService<IProjectionFactory>().Create(stream);

		await projection.ApplyAsync(snapshot, isReplay: true);

		var nodes = projection.GetCollection<TestComponentNode>().ToDictionary(x => x.Name!);
		await Assert.That(nodes.Keys).IsEquivalentTo(["a", "b"]);
		await Assert.That(nodes["a"].Components.OfType<TestUniqueComponent>().Select(x => x.Subject)).IsEquivalentTo(["first"]);
		await Assert.That(nodes["a"].Components.OfType<TestTaggingComponent>().Select(x => x.Tag)).IsEquivalentTo(["after the veto"]);
		await Assert.That(nodes["b"].Components.OfType<TestUniqueComponent>().Select(x => x.Subject)).IsEquivalentTo(["b's own"]);
		await Assert.That(projection.GetLastEventId(a)).IsEqualTo(versionA).Because("an entity keeps the version it had on the master");
	}

	/// <summary>A damaged chunk stops the load with the decoder's own exception chained; it is never a state with records missing.</summary>
	[Test]
	public async Task Should_stop_the_load_with_the_original_chained_when_a_chunk_does_not_decode()
	{
		var stream = Guid.NewGuid();
		var snapshot = ComposeSnapshot(stream, [new() { ComponentId = Guid.CreateVersion7(), Data = new TestComponentNode { Name = "a" } }]);
		snapshot.Chunks[0].Payload = snapshot.Chunks[0].Payload.ToArray().Take(5).ToArray();

		var stopped = await Assert.ThrowsAsync<Exception>(() => LoadAsync(CreateProjection(stream), snapshot));

		await Assert.That(stopped!.InnerException).IsNotNull();
		await Assert.That(stopped.Message).Contains(snapshot.Header.SnapshotId.ToString()).Because("the message names the snapshot");
	}

	/// <summary>A header this build refuses (a type it does not map) stops the load; the catch-up must not step over the whole state.</summary>
	[Test]
	public async Task Should_stop_the_load_when_the_stored_header_is_refused()
	{
		var stream = Guid.NewGuid();
		var snapshot = ComposeSnapshot(stream, [new() { ComponentId = Guid.CreateVersion7(), Data = new TestComponentNode { Name = "a" } }]);
		snapshot.Header.Types.Add(new SnapshotType { MapId = 300, TypeId = Guid.NewGuid(), Version = 1, });

		var stopped = await Assert.ThrowsAsync<Exception>(() => LoadAsync(CreateProjection(stream), snapshot));

		await Assert.That(stopped!.InnerException is SnapshotSchemaRefusedException).IsTrue();
	}

	/// <summary>Two tabs opened together each store the snapshot they asked for, the older one last: it changes nothing.</summary>
	[Test]
	public async Task Should_hold_the_newer_snapshots_state_when_an_older_one_follows_it()
	{
		var stream = Guid.NewGuid();
		var a = Guid.CreateVersion7();
		var b = Guid.CreateVersion7();
		var deleted = Guid.CreateVersion7();
		var tag = Guid.CreateVersion7();
		var link = Guid.CreateVersion7();
		var start = DateTimeOffset.UtcNow;
		var olderVersion = Guid.CreateVersion7(start);
		var newerVersion = Guid.CreateVersion7(start.AddSeconds(1));
		var older = ComposeSnapshot(stream,
		[
			new() { ComponentId = a, Version = olderVersion, Data = new TestComponentNode { Name = "old name" } },
			new() { ComponentId = b, Version = olderVersion, Data = new TestComponentNode { Name = "b" } },
			new() { ComponentId = deleted, Version = olderVersion, Data = new TestComponentNode { Name = "deleted since" } },
			new() { ComponentId = tag, Owner = a, Data = new TestTaggingComponent { Tag = "tag" } },
			new() { ComponentId = link, Owner = a, Data = new HierarchyLink { SourceId = a, TargetId = b } },
		]);
		older.Header.Watermark = Guid.CreateVersion7(start.AddSeconds(2));
		var newer = ComposeSnapshot(stream,
		[
			new() { ComponentId = a, Version = newerVersion, Data = new TestComponentNode { Name = "new name" } },
			new() { ComponentId = b, Version = newerVersion, Data = new TestComponentNode { Name = "b" } },
			new() { ComponentId = tag, Owner = a, Data = new TestTaggingComponent { Tag = "tag" } },
			new() { ComponentId = link, Owner = a, Data = new HierarchyLink { SourceId = a, TargetId = b } },
		]);
		newer.Header.Watermark = Guid.CreateVersion7(start.AddSeconds(3));
		var projection = CreateProjection(stream);

		await LoadAsync(projection, newer, older);

		using (Assert.Multiple()) // each way the older one could show, all named
		{
			var nodes = projection.GetCollection<TestComponentNode>().ToList();
			await Assert.That(nodes.Select(x => x.Name)).IsEquivalentTo(["new name", "b"]);
			await Assert.That(projection.GetLastEventId(a)).IsEqualTo(newerVersion).Because("an older snapshot never lowers a version");
			var node = nodes.Single(x => projection.GetId(x) == a);
			await Assert.That(node.Components.OfType<TestTaggingComponent>().Count()).IsEqualTo(1);
			await Assert.That(node.Components.OfType<HierarchyLink>().Count()).IsEqualTo(1);
		}

		await LoadAsync(projection, ComposeRename(projection, stream, a, "renamed after both"));

		await Assert.That(projection.GetCollection<TestComponentNode>().Select(x => x.Name)).IsEquivalentTo(["renamed after both", "b"]);
	}

	[Test]
	public async Task Should_apply_the_events_after_a_snapshot()
	{
		var stream = Guid.NewGuid();
		var a = Guid.CreateVersion7();
		var projection = CreateProjection(stream);
		var rename = ComposeRename(projection, stream, a, "renamed");

		await LoadAsync(projection, ComposeSnapshot(stream, [new() { ComponentId = a, Data = new TestComponentNode { Name = "a" } }]), rename);

		await Assert.That(projection.GetCollection<TestComponentNode>().Select(x => x.Name)).IsEquivalentTo(["renamed"]);
		await Assert.That(projection.GetLastEventId(a)).IsEqualTo(rename.EventId);
	}

	/// <summary>Own writes land in the log before an awaited snapshot that already holds them: they are kept once, at the later version.</summary>
	[Test]
	public async Task Should_keep_what_it_holds_when_a_snapshot_repeats_it()
	{
		var stream = Guid.NewGuid();
		var a = Guid.CreateVersion7();
		var tag = Guid.CreateVersion7();
		var start = DateTimeOffset.UtcNow;
		var projection = CreateProjection(stream);
		var ownTag = ComposeAdded(projection, stream, a, tag, new TestTaggingComponent { Tag = "tag" });
		ownTag.EventId = Guid.CreateVersion7(start.AddSeconds(1));
		var snapshot = ComposeSnapshot(stream,
		[
			new() { ComponentId = a, Version = Guid.CreateVersion7(start), Data = new TestComponentNode { Name = "a" } },
			new() { ComponentId = tag, Owner = a, Data = new TestTaggingComponent { Tag = "tag" } },
			new() { ComponentId = Guid.CreateVersion7(), Owner = a, Data = new TestTaggingComponent { Tag = "a peer's" } },
		]);

		await LoadAsync(projection, ComposeAdded(projection, stream, a, a, new TestComponentNode { Name = "a" }), ownTag, snapshot);

		using var all = Assert.Multiple();
		await Assert.That(projection.GetCollection<TestComponentNode>().Single().Components.OfType<TestTaggingComponent>().Select(x => x.Tag)).IsEquivalentTo(["tag", "a peer's"]);
		await Assert.That(projection.GetLastEventId(a)).IsEqualTo(ownTag.EventId).Because("a snapshot never lowers a version");
	}

	/// <summary>A snapshot that failed halfway leaves its first records in the projection: the next load must not be handed that one.</summary>
	[Test]
	public async Task Should_load_afresh_after_a_snapshot_stopped_the_load_halfway()
	{
		var stream = Guid.NewGuid();
		var a = Guid.CreateVersion7();
		var refused = ComposeSnapshot(stream,
		[
			new() { ComponentId = a, Data = new TestComponentNode { Name = "half" } },
			new() { ComponentId = Guid.CreateVersion7(), Owner = Guid.CreateVersion7(), Data = new TestTaggingComponent { Tag = "of an entity the snapshot lacks" } },
		]);
		var keeper = new ScriptedKeeper { Log = [refused] };
		var provider = new InMemoryProjectionProvider(ServiceProvider.GetRequiredService<IProjectionFactory>(), keeper);

		var stopped = await Assert.ThrowsAsync<Exception>(() => provider.GetAsync(stream));
		keeper.Log = [ComposeSnapshot(stream, [new() { ComponentId = a, Data = new TestComponentNode { Name = "whole" } }])];
		var loaded = (InMemoryProjection)await provider.GetAsync(stream);

		await Assert.That(stopped!.InnerException).IsNotNull();
		await Assert.That(loaded.GetCollection<TestComponentNode>().Select(x => x.Name)).IsEquivalentTo(["whole"]);
		await Assert.That(keeper.Replays).IsEquivalentTo([true, true]).Because("the fresh projection replays history");
	}

	/// <summary>Folds the log it is given, so a test can change it between two loads.</summary>
	sealed class ScriptedKeeper : IProjectionKeeper
	{
		public List<Event> Log { get; set; } = [];

		public List<bool> Replays { get; } = [];

		public Task MaintainAsync(IReplayProjection projection, bool isReplay = false, CancellationToken cancellationToken = default)
		{
			Replays.Add(isReplay);
			return projection.CatchUpAsync(_ => Log.ToAsyncEnumerable(), isReplay, cancellationToken);
		}
	}

	ComponentAddedEvent ComposeAdded(InMemoryProjection projection, Guid stream, Guid owner, Guid id, object data)
	{
		var type = projection.TypeMetadataProvider.GetTypeMetadata(typeof(TestComponentNode));
		return new ComponentAddedEvent
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.CreateVersion7(),
			StreamId = stream,
			TargetId = owner,
			TargetTypeId = type.TypeId,
			CollectionId = type.CollectionId,
			ComponentTypeId = projection.TypeMetadataProvider.GetTypeMetadata(data.GetType()).TypeId,
			ComponentId = id,
			Data = data,
		};
	}

	InMemoryProjection CreateProjection(Guid stream) => (InMemoryProjection)ServiceProvider.GetRequiredService<IProjectionFactory>().Create(stream);

	/// <summary>Folds the events as a log's records, through the catch-up every page load runs.</summary>
	Task LoadAsync(InMemoryProjection projection, params Event[] log) => projection.CatchUpAsync(_ => log.ToAsyncEnumerable(), isReplay: true);

	ComponentPropertyChangedEvent ComposeRename(InMemoryProjection projection, Guid stream, Guid id, string name)
	{
		var type = projection.TypeMetadataProvider.GetTypeMetadata(typeof(TestComponentNode));
		return new ComponentPropertyChangedEvent
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.CreateVersion7(),
			StreamId = stream,
			TargetId = id,
			TargetTypeId = type.TypeId,
			CollectionId = type.CollectionId,
			ComponentTypeId = type.TypeId,
			ComponentId = id,
			PropertyName = nameof(TestComponentNode.Name),
			NewValue = name,
		};
	}

	StreamSnapshotEvent ComposeSnapshot(Guid stream, List<SnapshotRecord> records)
	{
		var schema = new SnapshotSchema(ServiceProvider.GetRequiredService<ISbxSerializerFactory>());
		var serializer = schema.CreateWriter();
		var id = Guid.CreateVersion7();
		var writer = new SnapshotChunkWriter(serializer, id);
		var chunks = new List<SnapshotChunk>();
		foreach (var record in records)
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
		return new StreamSnapshotEvent
		{
			EventId = id,
			CommandId = id,
			StreamId = stream,
			Header = schema.DescribeSnapshot(serializer, stream, id, Guid.CreateVersion7(), records.Count),
			Chunks = chunks,
		};
	}
}
