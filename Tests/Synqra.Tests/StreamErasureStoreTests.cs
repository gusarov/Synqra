using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.AppendStorage.InMemory;
using Synqra.AppendStorage.MongoDb;
using Synqra.BlobStorage.File;
using Synqra.Tests.TestHelpers;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>
/// Every log storage that can hold a server's streams erases one stream and keeps its tombstone (docs/model.md §11): the stream's
/// events are gone, the other streams' stay, a later append to the erased stream is refused, and erasing again succeeds. The
/// file and Mongo tombstones outlive the process that wrote them.
/// </summary>
[NotInParallel] // the Mongo case shares one mongod
public class StreamErasureStoreTests : BaseTest
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "synqra-erase-" + Guid.NewGuid().ToString("N"));

	[After(Test)]
	public void DeleteFolder()
	{
		if (Directory.Exists(_folder))
		{
			Directory.Delete(_folder, recursive: true);
		}
	}

	[Test]
	public async Task An_in_memory_log_erases_one_stream_and_refuses_it_afterwards()
	{
		var services = new ServiceCollection().AddAppendStorageInMemory<Event, (Guid, Guid)>(x => (x.StreamId, x.SequenceId)).BuildServiceProvider();
		var log = CreateLog(services.GetRequiredService<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>());
		await ExpectEraseAsync(log);
	}

	[Test]
	public async Task A_file_log_erases_one_stream_and_its_tombstone_outlives_the_process()
	{
		var first = new BlobEventStorage(CreateBlobs(), new SbxFramesTests.MappedSerializers(_ => { }));
		var erased = await ExpectEraseAsync(CreateLog(first));

		var restarted = new BlobEventStorage(CreateBlobs(), new SbxFramesTests.MappedSerializers(_ => { }));
		await Assert.That(await restarted.IsErasedAsync(erased)).IsTrue().Because("the tombstone is a record of the folder");
		await Assert.ThrowsAsync<StreamErasedException>(async () => await CreateLog(restarted).AppendAsync(CreateEvent(erased)));
	}

	[Test]
	public async Task A_mongo_log_erases_one_stream_and_its_tombstone_outlives_the_process()
	{
		var database = new ServiceCollection().AddTestMongoDatabase(_connectionString).BuildServiceProvider().GetRequiredService<IMongoDatabase>();
		MongoEventClassMaps.Register(); // as AddMongoEventStorage does, before the driver serializes anything
		var first = new MongoEventStorage(database.GetCollection<Event>("Event"));
		var erased = await ExpectEraseAsync(CreateLog(first));

		var restarted = new MongoEventStorage(database.GetCollection<Event>("Event"));
		await Assert.That(await restarted.IsErasedAsync(erased)).IsTrue().Because("the tombstone is a document beside the log");
		await Assert.ThrowsAsync<StreamErasedException>(async () => await CreateLog(restarted).AppendAsync(CreateEvent(erased)));
	}

	[Test]
	public async Task A_log_whose_storage_cannot_erase_a_stream_says_so()
	{
		var erasure = new StreamErasure(CreateLog(new UnerasableStorage()), []);

		await Assert.ThrowsAsync<NotSupportedException>(async () => await erasure.EraseStreamAsync(Guid.NewGuid()));
	}

	/// <summary>Two streams written, one erased twice through <see cref="StreamErasure"/>: returns the erased one.</summary>
	async Task<Guid> ExpectEraseAsync(ServerEventLog log)
	{
		var erased = Guid.NewGuid();
		var kept = Guid.NewGuid();
		foreach (var stream in new[] { erased, kept, erased, kept })
		{
			await log.AppendAsync(CreateEvent(stream));
		}
		var erasure = new StreamErasure(log, []);

		await erasure.EraseStreamAsync(erased);
		await erasure.EraseStreamAsync(erased); // again: a no-op
		await erasure.EraseStreamAsync(Guid.NewGuid()); // a stream the log never held

		await Assert.That(await CountAsync(log, erased)).IsEqualTo(0);
		await Assert.That(await CountAsync(log, kept)).IsEqualTo(2).Because("another stream keeps its events");
		await Assert.That(await erasure.IsErasedAsync(erased)).IsTrue();
		await Assert.That(await erasure.IsErasedAsync(kept)).IsFalse();
		await Assert.ThrowsAsync<StreamErasedException>(async () => await log.AppendAsync(CreateEvent(erased)));
		await Assert.ThrowsAsync<StreamErasedException>(async () => await log.AppendBatchAsync([CreateEvent(erased), CreateEvent(erased)]));
		await log.AppendAsync(CreateEvent(kept)); // the other stream is still written
		await Assert.That(await CountAsync(log, kept)).IsEqualTo(3);
		return erased;
	}

	ServerEventLog CreateLog(IAppendStorage<Event, (Guid Stream, Guid Sequence)> storage)
		=> new ServerEventLog(storage, new EventSequencer(Options.Create(new EventSequencerOptions())));

	FileBlobStorage<(Guid Stream, Guid Sequence)> CreateBlobs()
		=> new FileBlobStorage<(Guid Stream, Guid Sequence)>(
			  new FileBlobStorageOptions { Folder = _folder }
			, "Events"
			, key => key.Stream.ToString("N") + key.Sequence.ToString("N")
			, hex => (Guid.Parse(hex[..32]), Guid.Parse(hex[32..]))
			);

	Event CreateEvent(Guid stream) => new ObjectDeletedEvent
	{
		EventId = Guid.CreateVersion7(),
		CommandId = Guid.NewGuid(),
		StreamId = stream,
		TargetId = Guid.NewGuid(),
		TargetTypeId = Guid.NewGuid(),
		CollectionId = Guid.NewGuid(),
	};

	async Task<int> CountAsync(IEventLog log, Guid stream)
	{
		var count = 0;
		await foreach (var _ in log.ReadStreamAsync(stream))
		{
			count++;
		}
		return count;
	}

	/// <summary>A storage keyed like a log that has no way to erase one stream (as JSON lines, which drop the stream on write).</summary>
	sealed class UnerasableStorage : IAppendStorage<Event, (Guid Stream, Guid Sequence)>, IErasedStreams
	{
		public Task AppendAsync(Event item, CancellationToken cancellationToken = default) => Task.CompletedTask;

		public Task<Event> GetAsync((Guid Stream, Guid Sequence) key, CancellationToken cancellationToken = default) => throw new KeyNotFoundException();

		public async IAsyncEnumerable<Event> GetAllAsync((Guid Stream, Guid Sequence) from = default, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			await Task.CompletedTask;
			yield break;
		}

		public Task<bool> IsErasedAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(false);

		public Task MarkErasedAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.CompletedTask;

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => default;
	}
}
