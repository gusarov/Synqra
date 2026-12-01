using Synqra.BlobStorage.File;
using Synqra.Tests.TestHelpers;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>A partition reads one first GUID's keys and stops at its end; a cursor reads strictly after a key.</summary>
public class FileBlobStoragePartitionTests : BaseTest
{
	FileBlobStorage<(Guid, Guid)> CreateStorage()
		=> new(new FileBlobStorageOptions { Folder = CreateTestFolder() }, "blobs", x => x.Item1.ToString("N") + x.Item2.ToString("N"), x => (Guid.Parse(x[..32]), Guid.Parse(x[32..])));

	// Version 7 GUIDs made within one millisecond need not sort in creation order.
	List<Guid> CreateOrdered(int count)
		=> Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).OrderBy(x => x.ToString("N"), StringComparer.Ordinal).ToList();

	[Test]
	public async Task Should_read_a_partition_and_stop_at_its_end()
	{
		var (partitions, sequences) = (CreateOrdered(2), CreateOrdered(3));
		var first = partitions[0];
		using var storage = CreateStorage();
		await storage.WriteBlobAsync((partitions[1], sequences[0]), new byte[] { 9 });
		await storage.WriteBlobAsync((first, sequences[1]), new byte[] { 1 });
		await storage.WriteBlobAsync((first, sequences[2]), new byte[] { 2 });

		var blobs = storage.EnumerateBlobsAsync(first).ToBlockingEnumerable().ToList();
		var keys = storage.EnumerateKeysAsync(first).ToBlockingEnumerable().ToList();

		await Assert.That(string.Join(",", blobs.Select(x => x.Blob[0]))).IsEqualTo("1,2"); // never the later partition
		await Assert.That(keys).IsEquivalentTo(blobs.Select(x => x.Key).ToList());
	}

	[Test]
	public async Task Should_read_after_a_cursor_inside_a_partition()
	{
		var (partitions, sequences) = (CreateOrdered(2), CreateOrdered(3));
		var first = partitions[0];
		using var storage = CreateStorage();
		var cursor = (first, sequences[0]);
		await storage.WriteBlobAsync(cursor, new byte[] { 1 });
		await storage.WriteBlobAsync((first, sequences[1]), new byte[] { 2 });
		await storage.WriteBlobAsync((partitions[1], sequences[2]), new byte[] { 9 });

		var inPartition = storage.EnumerateBlobsAsync(first, cursor).ToBlockingEnumerable().Select(x => x.Blob[0]).ToList();
		var inStore = storage.EnumerateBlobsAsync(after: cursor).ToBlockingEnumerable().Select(x => x.Blob[0]).ToList();

		await Assert.That(string.Join(",", inPartition)).IsEqualTo("2");
		await Assert.That(string.Join(",", inStore)).IsEqualTo("2,9"); // without a partition a cursor runs on to the store's end
	}

	[Test]
	public async Task Should_refuse_a_partition_for_keys_without_one()
	{
		using var storage = new FileBlobStorage<Guid>(new FileBlobStorageOptions { Folder = CreateTestFolder() }, "blobs", x => x.ToString("N"), Guid.Parse);

		await Assert.ThrowsAsync<NotSupportedException>(async () => await storage.EnumerateKeysAsync(Guid.CreateVersion7()).ToListAsync());
	}
}
