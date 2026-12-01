using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage.File;
using Synqra.AppendStorage.JsonLines;
using Synqra.BlobStorage.File;
using Synqra.BinarySerializer;
using Synqra.Projection.File;
using Synqra.Tests.SampleModels;
using Synqra.Tests.TestHelpers;
using System.Runtime.ConstrainedExecution;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using TUnit.Assertions.Extensions;
using static Synqra.AppendStorage.JsonLines.AppendStorageJsonLinesExtensions;

namespace Synqra.Tests;

public class TestItem //: IIdentifiable<int>
{
	public int Id { get; set; }
	public string Name { get; set; }
}

[InheritsTests]
public class TestsAppendStorageJson : AppendStorageTests
{
	string _file;

	[Before(Test)]
	public void Setup()
	{
		_file = CreateTestFileName("[TypeName]");
	}

	protected override void Register(IHostApplicationBuilder hostApplicationBuilder)
	{
		base.Register(hostApplicationBuilder);

		HostBuilder.AddAppendStorageJsonLines<TestItem, int>("Id", x => x.Id, x => x.ToString(), x => int.Parse(x));
		HostBuilder.AddAppendStorageJsonLines<Event>("EventId", x => x.EventId);
		HostBuilder.AddAppendStorageJsonLines<StorableModel, string>("Key", x => x.Key, x => x, x => x);
		HostBuilder.AddAppendStorageJsonLines<Item>("", x => (x.CollectionId, x.ObjectId));

		// ServiceCollection.AddSingleton(SampleJsonSerializerContext.Default);
		ServiceCollection.AddSingleton(SampleJsonSerializerContext.DefaultOptions);

		// HostBuilder.AddAppendStorageFile<StorableModel, (Guid, Guid)>(x => (, x.Key), x => x, x => x);
		Configuration["Storage:JsonLinesStorage:FileName"] = _file;
	}

	// JsonLines reads IAppendStorage's from itself: a cursor still runs on into later collections.
	protected override bool CursorStaysInCollection => false;
}

[InheritsTests]
public class TestsAppendStorageFile : AppendStorageTests
{
	string _folder;

	[Before(Test)]
	public void Setup()
	{
		_folder = CreateTestFolder();
	}

	protected override void Register(IHostApplicationBuilder hostApplicationBuilder)
	{
		base.Register(hostApplicationBuilder);
		// HostBuilder.AddAppendStorageFile<TestItem, int>(x => x.Id);
		HostBuilder.AddAppendStorageBlobFile<Event>(x => x.EventId);
		HostBuilder.AddAppendStorageBlobFile<StorableModel, string>(x => x.Key, x => x, x => x);
		HostBuilder.AddAppendStorageBlobFile<Item>(x => (x.CollectionId, x.ObjectId));
		// HostBuilder.AddAppendStorageFile<StorableModel, (Guid, Guid)>(x => (, x.Key), x => x, x => x);
		Configuration["Storage:BlobStorage:File:Folder"] = Path.Combine(_folder, "[Store]") + Path.DirectorySeparatorChar;
	}

	[Test]
	public async Task Should_F00_stringify_guid_in_portable_way()
	{
		var guid = new Guid("019ca6ce-d93b-7802-86bf-60d00e8ec15b");
		await Assert.That(guid.ToString()).IsEqualTo("019ca6ce-d93b-7802-86bf-60d00e8ec15b");
	}

	[Test]
	[Arguments(1, "alice", "al/ice")]
	[Arguments(2, "0709D3B1B1F64DF79BC941178E32E530", "070/9D3B1B1F64DF79BC941178E32E530")] // 3 chars 1.5 bytes - v4 high entropy
	[Arguments(3, "0709D3B1B1F64DF79BC941178E32E5300709D3B1B1F64DF79BC941178E32E530", "070/9D3B1B1F64DF79BC941178E32E530/070/9D3B1B1F64DF79BC941178E32E530")] // nested
	// 019ca6ce-d93b-7802-86bf-60d00e8ec15b
	[Arguments(4, "019ca6ced93b780286bf60d00e8ec15b", "019ca6/ced93b780286bf60d00e8ec15b")] // 6 chars 3.0 bytes - v7 gives a folder every 4.66h and 1880 folders a year
	[Arguments(5, "1EC9414C232A6B00B3C89F6BDECED846", "1EC94/14C232A6B00B3C89F6BDECED846")] // 5 chars 2.5 bytes - v6 gives a folder every  1.2d and  288 folders a year
	public async Task Should_F10_prepare_file_name(int num, string key, string expectedPath)
	{
		expectedPath = expectedPath.Replace('/', Path.DirectorySeparatorChar);
		var blobStorage = ServiceProvider.GetRequiredKeyedService<FileBlobStorage<string>>(nameof(StorableModel));
		await Assert.That(blobStorage.GetFileNameFor(key, false)).EndsWith(expectedPath);
	}

	[Test]
	public async Task Should_F20_enumerate_blobs_in_key_order_after_from()
	{
		var blobStorage = ServiceProvider.GetRequiredKeyedService<FileBlobStorage<string>>(nameof(StorableModel));
		await blobStorage.WriteBlobAsync("carol", new byte[] { 3 });
		await blobStorage.WriteBlobAsync("alice", new byte[] { 1 });
		await blobStorage.WriteBlobAsync("bob", new byte[] { 2 });

		var all = blobStorage.EnumerateBlobsAsync().ToBlockingEnumerable().ToList();
		var afterAlice = blobStorage.EnumerateBlobsAsync(after: "alice").ToBlockingEnumerable().ToList();
		var keysAfterAlice = blobStorage.EnumerateKeysAsync(after: "alice").ToBlockingEnumerable().ToList();

		await Assert.That(string.Join(",", all.Select(x => $"{x.Key}={x.Blob[0]}"))).IsEqualTo("alice=1,bob=2,carol=3");
		await Assert.That(string.Join(",", afterAlice.Select(x => $"{x.Key}={x.Blob[0]}"))).IsEqualTo("bob=2,carol=3"); // from is exclusive
		await Assert.That(string.Join(",", afterAlice.Select(x => x.Key))).IsEqualTo(string.Join(",", keysAfterAlice)); // the same range as EnumerateKeysAsync
	}
}

[NotInParallel]
public abstract class AppendStorageTests : BaseTest
//where T //: IIdentifiable<TKey>
{
	/// <summary>A two-part cursor reads within its collection (blob storages); otherwise it runs on to the store's end.</summary>
	protected virtual bool CursorStaysInCollection => true;

	// class
	protected override void Register(IHostApplicationBuilder hostApplicationBuilder)
	{
		base.Register(hostApplicationBuilder);
		hostApplicationBuilder.Services.AddSbxSerializer(ser =>
		{
			ser.Map(100, typeof(Event));
			ser.Map(101, typeof(ComponentAddedEvent));
			ser.Map(102, typeof(StorableModel));
			ser.Map(99, 3000.0, typeof(Item));
		});

		hostApplicationBuilder.Services.AddSingleton<JsonSerializerContext>(SampleJsonSerializerContext.Default); // im not sure yet, context or options
		hostApplicationBuilder.Services.AddSingleton(SampleJsonSerializerContext.DefaultOptions); // im not sure yet, context or options
	}

	protected virtual void Reopen()
	{
		Restart(); // restart host builder - useful with virtual Register()
		Console.WriteLine("Reopened");
	}

	protected IAppendStorage<T, TKey> Get<T, TKey>()
		where T : class
	{
		return ServiceProvider.GetRequiredService<IAppendStorage<T, TKey>>();
	}

	protected IAppendStorage<T, Guid> Get<T>()
		where T : class
	{
		return ServiceProvider.GetRequiredService<IAppendStorage<T, Guid>>();
	}

	[Test]
	public async Task Should_00_be_empty()
	{
		var storage = Get<Event>();
		await Assert.That(storage.GetAllAsync().ToBlockingEnumerable().Count()).IsEqualTo(0);
	}

	[Test]
	public async Task Should_10_add_and_read()
	{
		var storage = Get<Event>();
		var key = Guid.NewGuid();
		var item = new ComponentAddedEvent
		{
			CollectionId = Guid.NewGuid(),
			CommandId = Guid.NewGuid(),
			EventId = key,
			TargetId = Guid.NewGuid(),
			TargetTypeId = Guid.NewGuid(),
		};
		await storage.AppendAsync(item);

		var items = storage.GetAllAsync().ToBlockingEnumerable().ToArray();
		await Assert.That(items.Count()).IsEqualTo(1);
		var theItem = items[0];
		await Assert.That(theItem).IsEquivalentTo(item);

		Reopen();
		storage = Get<Event>();
		items = storage.GetAllAsync().ToBlockingEnumerable().ToArray();
		await Assert.That(items.Count()).IsEqualTo(1);
		theItem = items[0];
		await Assert.That(theItem).IsEquivalentTo(item);
	}

	[Test]
	public async Task Should_11_add_and_read_two_objects()
	{
		var storage = Get<Event>();

		// Only the command id uses the 0x100 spacing (its derived events fill the low node byte); the
		// derived EventId keeps that node +1 but carries the event's own class (9C01 command → 9E01
		// event). Other fields get small tails.
		var item1 = new ComponentAddedEvent
		{
			CollectionId = new Guid("C0DE0000-0000-8000-9002-000000000011"),
			CommandId    = new Guid("C0DE0000-0000-8000-9C01-000000000100"),
			EventId      = new Guid("C0DE0000-0000-8000-9E01-000000000101"),
			TargetId     = new Guid("C0DE0000-0000-8000-9001-000000000001"),
			TargetTypeId = new Guid("C0DE0000-0000-8000-9040-000000000000"),
		};
		await storage.AppendAsync(item1);

		var item2 = new ComponentAddedEvent
		{
			CollectionId = new Guid("C0DE0000-0000-8000-9002-000000000021"),
			CommandId    = new Guid("C0DE0000-0000-8000-9C01-000000000200"),
			EventId      = new Guid("C0DE0000-0000-8000-9E01-000000000201"),
			TargetId     = new Guid("C0DE0000-0000-8000-9001-000000000002"),
			TargetTypeId = new Guid("C0DE0000-0000-8000-9041-000000000000"),
		};
		await storage.AppendAsync(item2);

		var items = storage.GetAllAsync().ToBlockingEnumerable().ToArray();
		await Assert.That(items.Count()).IsEqualTo(2);
		var theItem1 = items[0];
		await Assert.That(theItem1).IsEquivalentTo(item1);
		await Assert.That(theItem1).IsEquivalentTo(item1);
		var theItem2 = items[1];
		await Assert.That(theItem2).IsEquivalentTo(item2);
		await Assert.That(theItem2).IsEquivalentTo(item2);

		Reopen();
		storage = Get<Event>();
		items = storage.GetAllAsync().ToBlockingEnumerable().ToArray();
		await Assert.That(items.Count()).IsEqualTo(2);
		theItem1 = items[0];
		await Assert.That(theItem1).IsEquivalentTo(item1);
		await Assert.That(theItem1).IsEquivalentTo(item1);
		theItem2 = items[1];
		await Assert.That(theItem2).IsEquivalentTo(item2);
		await Assert.That(theItem2).IsEquivalentTo(item2);

	}

	[Test]
	public async Task Should_13_allow_custom_string_not_guid()
	{
		var storage = Get<StorableModel, string>();

		await storage.AppendAsync(new StorableModel
		{
			Key = "alice",
			Title = "Alice",
		});

		await storage.AppendAsync(new StorableModel
		{
			Key = "bob",
			Title = "Bob",
		});
		Console.WriteLine();
	}

	[Test]
	public async Task Should_14_give_object_by_key()
	{
		var storage = Get<Event, Guid>();

		var ev = new ComponentAddedEvent
		{
			CollectionId = Ids.CreateCollectionId(),
			CommandId = Ids.CreateCommandId<AddComponentCommand>(),
			EventId = new Guid("C0DE0000-0000-8000-9E01-000000000100"),
			TargetId = Ids.CreateComponentId(),
			TargetTypeId = Ids.CreateComponentId(),
			StreamId = Ids.CreateStreamId(),
			Data = new StorableModel
			{
				Title = "Alice",
			},
		};
		await storage.AppendAsync(ev);

		var back = await storage.GetAsync(ev.EventId);
		await Assert.That(back.EventId).IsEqualTo(back.EventId);
		await Assert.That(back.StreamId).IsEqualTo(back.StreamId);
		await Assert.That(back.CommandId).IsEqualTo(back.CommandId);

		Reopen();
		storage = Get<Event, Guid>();
		back = await storage.GetAsync(ev.EventId);
		await Assert.That(back.EventId).IsEqualTo(back.EventId);
		await Assert.That(back.StreamId).IsEqualTo(default); // container id can not be persisted, it is ingnored on serialization
		await Assert.That(back.CommandId).IsEqualTo(back.CommandId);
	}

	[Test]
	public async Task Should_15_give_objecT_by_key_among_two()
	{
		var storage = Get<Event>();

		var ev = new ComponentAddedEvent
		{
			CollectionId = Ids.CreateCollectionId(),
			CommandId = Ids.CreateCommandId<AddComponentCommand>(),
			EventId = new Guid("C0DE0000-0000-8000-9E01-000000000100"),
			TargetId = Ids.CreateComponentId(),
			TargetTypeId = Ids.CreateComponentId(),
			StreamId = Ids.CreateStreamId(),
			Data = new StorableModel
			{
				Title = "Alice",
			},
		};
		await storage.AppendAsync(ev);

		var ev2 = new ComponentAddedEvent
		{
			CollectionId = Ids.CreateCollectionId(),
			CommandId = Ids.CreateCommandId<AddComponentCommand>(),
			EventId = new Guid("C0DE0000-0000-8000-9E01-000000000200"),
			TargetId = Ids.CreateComponentId(),
			TargetTypeId = Ids.CreateComponentId(),
			StreamId = Ids.CreateStreamId(),
			Data = new StorableModel
			{
				Title = "Bob",
			},
		};
		await storage.AppendAsync(ev2);

		var back = await storage.GetAsync(ev.EventId);
		await Assert.That(back.EventId).IsEqualTo(ev.EventId);
		await Assert.That(back.StreamId).IsEqualTo(ev.StreamId); // it should return same object reference, so streamId should be the same
		await Assert.That(back.CommandId).IsEqualTo(ev.CommandId);
		await Assert.That(back).IsSameReferenceAs(ev);

		var back2 = await storage.GetAsync(ev2.EventId);
		await Assert.That(back2.EventId).IsEqualTo(ev2.EventId);
		await Assert.That(back2.StreamId).IsEqualTo(ev2.StreamId);
		await Assert.That(back2.CommandId).IsEqualTo(ev2.CommandId); // it should return same object reference, so streamId should be the same
		await Assert.That(back2).IsSameReferenceAs(ev2);

		Reopen();
		storage = Get<Event>();

		var Rback = await storage.GetAsync(ev.EventId);
		await Assert.That(Rback).IsNotSameReferenceAs(back);
		await Assert.That(Rback.EventId).IsEqualTo(ev.EventId);
		await Assert.That(Rback.StreamId).IsEqualTo(default); // container id can not be persisted, it is ingnored on serialization
		await Assert.That(Rback.CommandId).IsEqualTo(ev.CommandId);

		var Rback2 = await storage.GetAsync(ev2.EventId);
		await Assert.That(Rback2).IsNotSameReferenceAs(back2);
		await Assert.That(Rback2.EventId).IsEqualTo(ev2.EventId);
		await Assert.That(Rback2.StreamId).IsEqualTo(default); // container id can not be persisted, it is ingnored on serialization
		await Assert.That(Rback2.CommandId).IsEqualTo(ev2.CommandId);
	}

	[Test]
	public async Task Should_16_give_from_to_range_query()
	{
		var storage = Get<Item, (Guid, Guid)>();

		var item0 = new Item
		{
			CollectionId = Ids.CreateCollectionId(), // different collection
			ObjectId = Ids.CreateComponentId(),
			Blob = new MyPocoTask
			{
				Subject = "task-item0",
			},
		};
		await storage.AppendAsync(item0);

		var collectionId1 = Ids.CreateCollectionId();
		var item1 = new Item
		{
			CollectionId = collectionId1,
			ObjectId = Ids.CreateComponentId(),
			Blob = new MyPocoTask
			{
				Subject = "task-item1",
			},
		};
		await storage.AppendAsync(item1);

		var item2 = new Item
		{
			CollectionId = collectionId1,
			ObjectId = Ids.CreateComponentId(),
			Blob = new MyPocoTask
			{
				Subject = "task-item2",
			},
		};
		await storage.AppendAsync(item2);

		var item3 = new Item
		{
			CollectionId = Ids.CreateCollectionId(), // different collection
			ObjectId = Ids.CreateComponentId(),
			Blob = new MyPocoTask
			{
				Subject = "task-item3",
			},
		};
		await storage.AppendAsync(item3);

		Reopen();

		Console.WriteLine("ByID");
		var back = await storage.GetAsync((collectionId1, item2.ObjectId));
		await Assert.That(((MyPocoTask)back.Blob).Subject).IsEqualTo(((MyPocoTask)item2.Blob).Subject);

		Console.WriteLine("ByPrefix");
		var allRange = storage.GetAllAsync((collectionId1, default)).ToBlockingEnumerable().ToArray();

		await Assert.That(allRange).HasCount(2);
		await Assert.That(((MyPocoTask)allRange[0].Blob).Subject).IsEqualTo(((MyPocoTask)item1.Blob).Subject);
		await Assert.That(((MyPocoTask)allRange[1].Blob).Subject).IsEqualTo(((MyPocoTask)item2.Blob).Subject);

		Console.WriteLine("AfterCursor");
		var afterCursor = storage.GetAllAsync((collectionId1, item2.ObjectId)).ToBlockingEnumerable().ToArray();
		foreach (var item in afterCursor)
		{
			EmergencyLog.Default.LogDebug($"AfterCursor: {item.CollectionId} {item.ObjectId} {item.Blob}");
		}
		// A full key is a cursor (point lookups are GetAsync, above): item2 is its collection's last, item3 is another collection's.
		var expected = CursorStaysInCollection ? "" : ((MyPocoTask)item3.Blob).Subject;
		await Assert.That(string.Join(",", afterCursor.Select(x => ((MyPocoTask)x.Blob).Subject))).IsEqualTo(expected);
	}
}

[NotInParallel]
public abstract class JsonAppendStorageTests<T, TKey> : BaseTest
	where T : class
	//where T //: IIdentifiable<TKey>
{
	// class 

	/*
	protected IAppendStorage<T, TKey> Get<T, TKey>()
	{
		return ServiceProvider.GetRequiredService<IAppendStorage<T, TKey>>();
	}

	protected IAppendStorage<T, Guid> Get<T>()
	{
		return ServiceProvider.GetRequiredService<IAppendStorage<T, Guid>>();
	}
	*/

	private IAppendStorage<T, TKey>? __storage;

	protected IAppendStorage<T, TKey> _storage => __storage ?? (__storage = ServiceProvider.GetRequiredService<IAppendStorage<T, TKey>>());

	protected string _fileName;

	public void SetupCore(string? fileName = null)
	{
		HostBuilder.AddAppendStorageJsonLines<TestItem, int>("Id", x => x.Id, x => x.ToString(), x => int.Parse(x));
		HostBuilder.AddAppendStorageJsonLines<Event>("EventId", x => x.EventId);
		// ServiceCollection.AddSingleton(SampleJsonSerializerContext.Default);
		ServiceCollection.AddSingleton(SampleJsonSerializerContext.DefaultOptions);

		Configuration["Storage:JsonLinesStorage:FileName"] = _fileName = fileName ?? CreateTestFileName(typeof(T).Name + ".jsonl");
	}

	[Before(Test)]
	public void Setup()
	{
		SetupCore();
	}

	[After(Test)]
	public void After()
	{
		 _storage?.Dispose();
	}

	protected async Task ReopenAsync()
	{
		_storage.Dispose();
		var fix = (JsonAppendStorageTests<T, TKey>)Activator.CreateInstance(GetType());
		fix.SetupCore(_fileName);
		__storage = fix._storage;
	}
}

[InheritsTests]
public class JsonLinesStorageRegistrationPerformance : BaseTest
{
	[Test]
	[Category("Performance")]
	[Property("CI", "false")]
	[Explicit]
	public async Task Should_register_quickly()
	{
		Configuration["Storage:JsonLinesStorage:FileName"] = "test1";

		var cnt = ServiceCollection.Count;

		HostBuilder.AddAppendStorageJsonLinesCore();

		await Assert.That(MeasureOps(() =>
		{
			HostBuilder.AddAppendStorageJsonLinesCore();
			/*
			for (int i = ServiceCollection.Count - 1; i >= cnt; i--)
			{
				ServiceCollection.RemoveAt(i);
			}
			*/
		})).IsGreaterThan(20_000_000);

		await Assert.That(ServiceCollection.Count).IsEqualTo(cnt + 2);

		var cfg = ServiceProvider.GetRequiredService<IOptions<JsonLinesStorageConfig>>();
		await Assert.That(cfg.Value.FileName).IsEqualTo("test1");
	}
}

[InheritsTests]
public class TestItemJsonlStorageTests : JsonAppendStorageTests<TestItem, int>
{
	[Test]
	public async Task Should_10_allow_append_and_read_items()
	{
		await _storage.AppendAsync(new TestItem { Id = 1, Name = "Test Item 1", });
		await _storage.AppendAsync(new TestItem { Id = 2, Name = "Test Item 2", });

		await ReopenAsync();

		var items = _storage.GetAllAsync().ToBlockingEnumerable().ToList();

		await Assert.That(items).HasCount(2);

		await Assert.That(items[0].Id).IsEqualTo(1);
		await Assert.That(items[0].Name).IsEqualTo("Test Item 1");
		await Assert.That(items[1].Id).IsEqualTo(2);
		await Assert.That(items[1].Name).IsEqualTo("Test Item 2");
	}

	[Test]
	public async Task Should_10_store_objects_as_jsonl()
	{
		await _storage.AppendAsync(new TestItem { Id = 1, Name = "Test Item 1", });
		await _storage.AppendAsync(new TestItem { Id = 2, Name = "Test Item 2", });

		_storage.Dispose();
		await Assert.That(FileReadAllText(_fileName).Replace("\r\n", "\n")).IsEqualTo("""
{"Synqra.Storage.Jsonl":"0.1","rootItemType":"Synqra.Tests.TestItem"}
1§{"Id":1,"Name":"Test Item 1"}
2§{"Id":2,"Name":"Test Item 2"}

""".Replace("\r\n", "\n"));
	}

	[Test]
	[Explicit]
	[Category("Performance")]
	[Property("CI", "false")]
	public async Task Should_write_quickly()
	{
		int id = 0;
		MeasurePerformance(async () => {
			await _storage.AppendAsync(new TestItem { Id = ++id, Name = "Test Item " + id });
		});
	}

	[Test]
	[Explicit]
	[Category("Performance")]
	[Property("CI", "false")]
	public async Task Should_write_quickly2()
	{
		var item = new TestItem { Id = 1, Name = "Test Item 1", };
		MeasurePerformance(async () => {
			await _storage.AppendAsync(item);
		});
	}

	[Test]
	public async Task Should_20_continue_reading_with_same_iterator()
	{
		await _storage.AppendAsync(new TestItem { Id = 1, Name = "For iterator", });

		var asyncEnumerable = _storage.GetAllAsync();
		var asyncEnumerator = asyncEnumerable.GetAsyncEnumerator();

		await Assert.That(await asyncEnumerator.MoveNextAsync()).IsTrue();
		await Assert.That(await asyncEnumerator.MoveNextAsync()).IsFalse(); // reached the end
		await Assert.That(await asyncEnumerator.MoveNextAsync()).IsFalse(); // reached the end

		await _storage.AppendAsync(new TestItem { Id = 2, Name = "For iterator" });

		await Assert.That(await asyncEnumerator.MoveNextAsync()).IsTrue(); // continued!!
		await Assert.That(await asyncEnumerator.MoveNextAsync()).IsFalse(); // reached the end again

		(asyncEnumerator as IDisposable)?.Dispose();
		(asyncEnumerable as IDisposable)?.Dispose();
	}
}

[InheritsTests]
public class EventsJsonlStorageTests : JsonAppendStorageTests<Event, Guid>
{
	[Test]
	public async Task Should_store_polimorfic_as_jsonl()
	{
		// Internal-test well-known guids (see docs/model.md §8): an AddComponentCommand instance 9C01-…100
		// and its derived ComponentAddedEvent 9E01-…101 — same node +1, but the event carries its own
		// semantic class. The root-component *type* is 9042-…000 (family 0 code 42, all-zero node) and its
		// instance is 9001-…103 (family 0 code 01).
		var ev = new ComponentAddedEvent
		{
			CollectionId    = new Guid("C0DE0000-0000-8000-9002-000000000101"),
			CommandId       = new Guid("C0DE0000-0000-8000-9C01-000000000100"),
			EventId         = new Guid("C0DE0000-0000-8000-9E01-000000000101"),
			TargetId        = new Guid("C0DE0000-0000-8000-9001-000000000103"),
			TargetTypeId    = new Guid("C0DE0000-0000-8000-9042-000000000000"),
			ComponentTypeId = new Guid("C0DE0000-0000-8000-9042-000000000000"),
			ComponentId     = new Guid("C0DE0000-0000-8000-9001-000000000103"),
		};
		await _storage.AppendAsync(ev);

		(_storage as IDisposable)?.Dispose();
		await Assert.That(FileReadAllText(_fileName).NormalizeNewLines()).IsEqualTo($$"""
{"Synqra.Storage.Jsonl":"0.1","rootItemType":"Synqra.Event"}
{{ev.EventId.ToString("N")}}§{"_t":"ComponentAddedEvent","ComponentTypeId":"{{ev.ComponentTypeId}}","ComponentId":"{{ev.ComponentId}}","TargetId":"{{ev.TargetId}}","TargetTypeId":"{{ev.TargetTypeId}}","CollectionId":"{{ev.CollectionId}}","EventId":"{{ev.EventId}}","CommandId":"{{ev.CommandId}}"}

""".NormalizeNewLines());
	}

	// Durable-log serialization of scalar-only events. A ComponentDeletedEvent's
	// whole shape is primitive (Guids only) — no polymorphic component payload.
	// This pins that such events survive a real serialize -> restart -> deserialize
	// cycle through the JSONL log, which is the concern that matters when picking a
	// durable backend (file today, Mongo next): the event body must round-trip
	// losslessly so replay can rebuild state.
	[Test]
	public async Task Should_round_trip_scalar_only_events_through_jsonl()
	{
		var targetId1      = new Guid("C0DE0000-0000-8000-9001-0000000000A1");
		var targetType1    = new Guid("C0DE0000-0000-8000-90A2-000000000000");
		var collection1    = new Guid("C0DE0000-0000-8000-9002-0000000000A3");
		var componentType1 = new Guid("C0DE0000-0000-8000-90A4-000000000000");
		var componentId1   = new Guid("C0DE0000-0000-8000-9001-0000000000A5");

		var targetId2      = new Guid("C0DE0000-0000-8000-9001-0000000000A6");
		var targetType2    = new Guid("C0DE0000-0000-8000-90A7-000000000000");
		var collection2    = new Guid("C0DE0000-0000-8000-9002-0000000000A8");
		var componentType2 = new Guid("C0DE0000-0000-8000-90A9-000000000000");
		var componentId2   = new Guid("C0DE0000-0000-8000-9001-0000000000AA");

		await _storage.AppendAsync(new ComponentDeletedEvent
		{
			EventId = Ids.CreateComponentId(),
			CommandId = Ids.CreateCommandId<DeleteComponentCommand>(),
			TargetId = targetId1,
			TargetTypeId = targetType1,
			CollectionId = collection1,
			ComponentTypeId = componentType1,
			ComponentId = componentId1,
		});
		await _storage.AppendAsync(new ComponentDeletedEvent
		{
			EventId = Ids.CreateComponentId(),
			CommandId = Ids.CreateCommandId<DeleteComponentCommand>(),
			TargetId = targetId2,
			TargetTypeId = targetType2,
			CollectionId = collection2,
			ComponentTypeId = componentType2,
			ComponentId = componentId2,
		});

		await ReopenAsync();

		var events = _storage.GetAllAsync().ToBlockingEnumerable().ToArray();
		await Assert.That(events).HasCount(2);

		var first = events[0] as ComponentDeletedEvent;
		await Assert.That(first).IsNotNull();
		await Assert.That(first!.TargetId).IsEqualTo(targetId1);
		await Assert.That(first.TargetTypeId).IsEqualTo(targetType1);
		await Assert.That(first.CollectionId).IsEqualTo(collection1);
		await Assert.That(first.ComponentTypeId).IsEqualTo(componentType1);
		await Assert.That(first.ComponentId).IsEqualTo(componentId1);

		var second = events[1] as ComponentDeletedEvent;
		await Assert.That(second).IsNotNull();
		await Assert.That(second!.TargetId).IsEqualTo(targetId2);
		await Assert.That(second.TargetTypeId).IsEqualTo(targetType2);
		await Assert.That(second.CollectionId).IsEqualTo(collection2);
		await Assert.That(second.ComponentTypeId).IsEqualTo(componentType2);
		await Assert.That(second.ComponentId).IsEqualTo(componentId2);
	}
}
