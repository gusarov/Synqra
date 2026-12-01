using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BlobStorage.Sqlite;
using Synqra.BinarySerializer;
using Synqra.Tests.TestHelpers;
using System.Runtime.CompilerServices;
using System.Text;

namespace Synqra.Tests;

/// <summary>
/// Minimal serializer for testing SQLite storage in isolation.
/// Hand-rolls Guid+string so we avoid any reflection / source-gen dependency.
/// </summary>
file class TestBinarySerializer : ISbxSerializer
{
	public void Serialize<T>(in Span<byte> buffer, ref int pos, in T value)
	{
		if (value is SqliteTestItem item)
		{
			item.Id.TryWriteBytes(buffer.Slice(pos));
			pos += 16;
			var nameBytes = Encoding.UTF8.GetBytes(item.Name);
			BitConverter.TryWriteBytes(buffer.Slice(pos), nameBytes.Length);
			pos += 4;
			nameBytes.CopyTo(buffer.Slice(pos));
			pos += nameBytes.Length;
			return;
		}
		throw new NotSupportedException($"Cannot serialize {typeof(T)}");
	}

	public T Deserialize<T>(in ReadOnlySpan<byte> buffer, ref int pos)
	{
		if (typeof(T) == typeof(SqliteTestItem))
		{
			var id = new Guid(buffer.Slice(pos, 16));
			pos += 16;
			var nameLen = BitConverter.ToInt32(buffer.Slice(pos, 4));
			pos += 4;
			var name = Encoding.UTF8.GetString(buffer.Slice(pos, nameLen));
			pos += nameLen;
			return (T)(object)new SqliteTestItem { Id = id, Name = name };
		}
		throw new NotSupportedException($"Cannot deserialize {typeof(T)}");
	}

	public void Snapshot() { }
	public void Reset() { }

	//// SERIALIZE
	public void Serialize(in Span<byte> buffer, ref int pos, long value) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, ulong value) => throw new NotImplementedException();
	// public void Serialize(in Span<byte> buffer, ref int pos, string value) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, Guid data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, float data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, double data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, bool data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, long? value) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, ulong? value) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, string? data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, Guid? data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, float? data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, double? data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, bool? data) => throw new NotImplementedException();
	public void Serialize(in Span<byte> buffer, ref int pos, byte[]? data) => throw new NotImplementedException();

	//// DESERIALIZE
	public long DeserializeSigned(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public ulong DeserializeUnsigned(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public string DeserializeString(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public Guid DeserializeGuid(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public float DeserializeSingle(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public double DeserializeDouble(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public bool DeserializeBoolean(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();

	public long? DeserializeNullableSigned(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public ulong? DeserializeNullableUnsigned(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public string? DeserializeNullableString(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public Guid? DeserializeNullableGuid(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public float? DeserializeNullableSingle(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public double? DeserializeNullableDouble(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public bool? DeserializeNullableBoolean(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public byte[]? DeserializeBytes(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();

	public IList<T> DeserializeList<T>(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
	public IDictionary<TK, TV> DeserializeDict<TK, TV>(in ReadOnlySpan<byte> buffer, ref int pos) => throw new NotImplementedException();
}

file class TestSerializerFactory : ISbxSerializerFactory
{
	public ISbxSerializer CreateSerializer() => new TestBinarySerializer();
}

class SqliteTestItem
{
	public Guid Id { get; set; }
	public string Name { get; set; } = "";
}

[NotInParallel]
[Explicit] // Under construction
public class SqliteStorageTests : BaseTest
{
	private IAppendStorage<SqliteTestItem, Guid>? _storage;
	private string _dbPath = null!;

	[Before(Test)]
	public void Setup()
	{
		_dbPath = CreateTestFileName("sqlite_test.db");
		_storage = CreateStorage(_dbPath);
	}

	[After(Test)]
	public void Cleanup()
	{
		_storage?.Dispose();
	}

	private static BlobAppendStorage<SqliteTestItem, Guid> CreateStorage(string dbPath)
	{
		var options = new SqliteBlobStorageOptions
		{
			ConnectionString = $"Data Source={dbPath}",
		};
		var blobStorage = new SqliteBlobStorage<Guid>(options, nameof(SqliteTestItem));
		return new BlobAppendStorage<SqliteTestItem, Guid>(
			blobStorage,
			new TestSerializerFactory(),
			item => item.Id);
	}

	[Test]
	public async Task Should_append_and_read_single_item()
	{
		var id = GuidExtensions.CreateVersion7();
		await _storage!.AppendAsync(new SqliteTestItem { Id = id, Name = "Item1" });

		var items = _storage.GetAllAsync().ToBlockingEnumerable().ToList();

		await Assert.That(items).HasCount(1);
		await Assert.That(items[0].Id).IsEqualTo(id);
		await Assert.That(items[0].Name).IsEqualTo("Item1");
	}

	[Test]
	public async Task Should_append_and_read_multiple_items()
	{
		var id1 = GuidExtensions.CreateVersion7();
		await Task.Delay(1); // ensure distinct v7 timestamps
		var id2 = GuidExtensions.CreateVersion7();

		await _storage!.AppendAsync(new SqliteTestItem { Id = id1, Name = "First" });
		await _storage.AppendAsync(new SqliteTestItem { Id = id2, Name = "Second" });

		var items = _storage.GetAllAsync().ToBlockingEnumerable().ToList();

		await Assert.That(items).HasCount(2);
		await Assert.That(items[0].Name).IsEqualTo("First");
		await Assert.That(items[1].Name).IsEqualTo("Second");
	}

	[Test]
	public async Task Should_batch_append_items()
	{
		var id1 = GuidExtensions.CreateVersion7();
		await Task.Delay(1);
		var id2 = GuidExtensions.CreateVersion7();
		await Task.Delay(1);
		var id3 = GuidExtensions.CreateVersion7();

		await _storage!.AppendBatchAsync([
			new SqliteTestItem { Id = id1, Name = "A" },
			new SqliteTestItem { Id = id2, Name = "B" },
			new SqliteTestItem { Id = id3, Name = "C" },
		]);

		var items = _storage.GetAllAsync().ToBlockingEnumerable().ToList();

		await Assert.That(items).HasCount(3);
		await Assert.That(items[0].Name).IsEqualTo("A");
		await Assert.That(items[1].Name).IsEqualTo("B");
		await Assert.That(items[2].Name).IsEqualTo("C");
	}

	[Test]
	public async Task Should_batch_append_each_item_with_distinct_key()
	{
		var id1 = GuidExtensions.CreateVersion7();
		await Task.Delay(1);
		var id2 = GuidExtensions.CreateVersion7();

		// This must not throw - each item has its own unique key
		await _storage!.AppendBatchAsync([
			new SqliteTestItem { Id = id1, Name = "X" },
			new SqliteTestItem { Id = id2, Name = "Y" },
		]);

		var items = _storage.GetAllAsync().ToBlockingEnumerable().ToList();

		await Assert.That(items).HasCount(2);
		await Assert.That(items[0].Id).IsEqualTo(id1);
		await Assert.That(items[1].Id).IsEqualTo(id2);
	}

	[Test]
	public async Task Should_preserve_chronological_order_for_v7_guids()
	{
		var ids = new List<Guid>();
		for (int i = 0; i < 5; i++)
		{
			ids.Add(GuidExtensions.CreateVersion7());
			await Task.Delay(1);
		}

		// Insert in reverse order
		for (int i = ids.Count - 1; i >= 0; i--)
		{
			await _storage!.AppendAsync(new SqliteTestItem { Id = ids[i], Name = $"Item{i}" });
		}

		// Should come back sorted by GUID (chronological for v7)
		var items = _storage!.GetAllAsync().ToBlockingEnumerable().ToList();

		await Assert.That(items).HasCount(5);
		for (int i = 0; i < 5; i++)
		{
			await Assert.That(items[i].Id).IsEqualTo(ids[i]);
		}
	}

	[Test]
	public async Task Should_filter_by_from_key()
	{
		var id1 = GuidExtensions.CreateVersion7();
		await Task.Delay(1);
		var id2 = GuidExtensions.CreateVersion7();
		await Task.Delay(1);
		var id3 = GuidExtensions.CreateVersion7();

		await _storage!.AppendAsync(new SqliteTestItem { Id = id1, Name = "A" });
		await _storage.AppendAsync(new SqliteTestItem { Id = id2, Name = "B" });
		await _storage.AppendAsync(new SqliteTestItem { Id = id3, Name = "C" });

		var items = _storage.GetAllAsync(from: id2).ToBlockingEnumerable().ToList();

		await Assert.That(items).HasSingleItem(); // a cursor names an item the caller holds: the read starts after it
		await Assert.That(items[0].Name).IsEqualTo("C");
	}

	[Test]
	public async Task Should_enumerate_blobs_in_key_order_after_from()
	{
		var id1 = GuidExtensions.CreateVersion7();
		await Task.Delay(1);
		var id2 = GuidExtensions.CreateVersion7();
		await Task.Delay(1);
		var id3 = GuidExtensions.CreateVersion7();

		using var blobStorage = new SqliteBlobStorage<Guid>(new SqliteBlobStorageOptions { ConnectionString = $"Data Source={Path.Combine(Path.GetDirectoryName(_dbPath)!, "sqlite_blobs.db")}" }, "blobs");
		await blobStorage.WriteBlobAsync(id3, new byte[] { 3 });
		await blobStorage.WriteBlobAsync(id1, new byte[] { 1 });
		await blobStorage.WriteBlobAsync(id2, new byte[] { 2 });

		var all = blobStorage.EnumerateBlobsAsync().ToBlockingEnumerable().ToList();
		var afterFirst = blobStorage.EnumerateBlobsAsync(after: id1).ToBlockingEnumerable().ToList();

		await Assert.That(all.Select(x => x.Key).ToList()).IsEquivalentTo([id1, id2, id3]);
		await Assert.That(string.Join(",", all.Select(x => x.Blob[0]))).IsEqualTo("1,2,3"); // key order, each key with its own blob
		await Assert.That(string.Join(",", afterFirst.Select(x => x.Blob[0]))).IsEqualTo("2,3"); // from is exclusive
	}

	[Test]
	public async Task Should_refuse_a_partition()
	{
		using var blobStorage = new SqliteBlobStorage<Guid>(new SqliteBlobStorageOptions { ConnectionString = $"Data Source={Path.Combine(Path.GetDirectoryName(_dbPath)!, "sqlite_blobs.db")}" }, "blobs");

		await Assert.ThrowsAsync<NotSupportedException>(async () => await blobStorage.EnumerateBlobsAsync(GuidExtensions.CreateVersion7()).ToListAsync()); // single-GUID keys have no partition
	}

	[Test]
	public async Task Should_survive_reopen()
	{
		var id = GuidExtensions.CreateVersion7();
		await _storage!.AppendAsync(new SqliteTestItem { Id = id, Name = "Persisted" });
		_storage.Dispose();

		using var reopened = CreateStorage(_dbPath);
		var items = reopened.GetAllAsync().ToBlockingEnumerable().ToList();

		await Assert.That(items).HasCount(1);
		await Assert.That(items[0].Id).IsEqualTo(id);
		await Assert.That(items[0].Name).IsEqualTo("Persisted");
	}

	[Test]
	public async Task Should_reject_duplicate_key()
	{
		var id = GuidExtensions.CreateVersion7();
		await _storage!.AppendAsync(new SqliteTestItem { Id = id, Name = "First" });

		var ex = await Assert.ThrowsAsync(() =>
			_storage.AppendAsync(new SqliteTestItem { Id = id, Name = "Duplicate" }));
	}
}
