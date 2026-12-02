using Microsoft.Extensions.Logging;

namespace Synqra.BlobStorage;

/// <summary>
/// A blob storage's metadata, kept as data in the storage itself. A metadata record is named by a path (".system",
/// ".schemas/1", ".upgrade/1") and stored under the GUID v5 of that path in <see cref="SynqraGuids.SynqraMetadataKeyNamespaceId"/>,
/// its first two bytes zeroed so that metadata keys sort and list together ("0000…"), shaped into a key by the storage (<see cref="IBlobStorage{TKey}.CreateMetadataKey"/>). Every blob storage holds it the same
/// way; an engine over one skips such keys when it reads its records.
/// <para>
/// Records are safe to write from many writers because they are only ever added. Metadata is not, so these methods give it
/// what a storage's plain reads and writes do not, on any storage, one that overwrites a key as much as one that refuses to:
/// a record that changes is kept in two copies and is never left torn (<see cref="WriteMetadataAsync"/>), and what must be one
/// writer's at a time is done under the metadata lock (<see cref="LockMetadataAsync"/>), which depends on no timing but the
/// expiry of a dead writer's hold. A storage implements none of it.
/// </para>
/// <para>
/// Schema records are the exception to paths: the key of the schema record of a slot is computed from the slot
/// (<see cref="CreateSchemaKey"/>), so the schema of a record is one read. They are written once and never change.
/// </para>
/// </summary>
public static class BlobStorageMetadataExtensions
{
	// The well-known page about the storage itself: its properties, configs, format.
	private const string SystemPath = ".system";

	/// <summary>The key the metadata record at <paramref name="path"/> is stored under.</summary>
	public static TKey CreateMetadataKey<TKey>(this IBlobStorage<TKey> storage, string path)
		where TKey : notnull, IComparable<TKey>
	{
		Span<byte> id = stackalloc byte[16];
		GuidExtensions.CreateVersion5(SynqraGuids.SynqraMetadataKeyNamespaceId, path).TryWriteBytes(id, bigEndian: true, out _);
		id[..2].Clear(); // the mark of a metadata key: it groups them in any storage
		return storage.CreateMetadataKey(new Guid(id, bigEndian: true));
	}

	// The second copy of the record at a path is kept under the path with this after it.
	private const string SecondCopySuffix = "~";

	/// <summary>The metadata record at <paramref name="path"/>, or null when the storage holds none: the whole copy written last.</summary>
	public static async ValueTask<byte[]?> ReadMetadataAsync<TKey>(this IBlobStorage<TKey> storage, string path, CancellationToken cancellationToken = default)
		where TKey : notnull, IComparable<TKey>
		=> (await storage.ReadMetadataCopiesAsync(path, cancellationToken)).Current?.Payload;

	/// <summary>
	/// Writes the metadata record at <paramref name="path"/>. The record is kept in two copies, each with a sequence number and a
	/// check: this writes the copy that is not the current one, so a write cut short leaves the record as it was. Writers that
	/// may write the same record at once take the metadata lock first (<see cref="LockMetadataAsync"/>). The storage is told the
	/// path of the copy before it is written, to keep it for browsing.
	/// </summary>
	public static async ValueTask WriteMetadataAsync<TKey>(this IBlobStorage<TKey> storage, string path, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default)
		where TKey : notnull, IComparable<TKey>
	{
		var (current, index) = await storage.ReadMetadataCopiesAsync(path, cancellationToken);
		var copyPath = current is null || index == 1 ? path : path + SecondCopySuffix;
		var key = storage.CreateMetadataKey(copyPath);
		await storage.DeleteBlobAsync(key, cancellationToken); // the copy that is not current; a storage that refuses a taken key needs it gone
		storage.RememberMetadataPath(key, copyPath);
		await storage.WriteBlobAsync(key, new BlobStorageMetadataCopy((current?.Sequence ?? 0) + 1, blob.Span).ToBytes(), cancellationToken);
	}

	// The whole copy with the highest sequence, and which of the two it is; (null, -1) when there is none.
	static async ValueTask<(BlobStorageMetadataCopy? Current, int Index)> ReadMetadataCopiesAsync<TKey>(this IBlobStorage<TKey> storage, string path, CancellationToken cancellationToken)
		where TKey : notnull, IComparable<TKey>
	{
		BlobStorageMetadataCopy? current = null;
		var index = -1;
		for (var i = 0; i < 2; i++)
		{
			var stored = await storage.FindBlobAsync(storage.CreateMetadataKey(i == 0 ? path : path + SecondCopySuffix), cancellationToken);
			if (stored is not null)
			{
				var copy = new BlobStorageMetadataCopy(stored);
				if (!copy.IsValid)
				{
					EmergencyLog.Default.LogWarning($"{storage.GetType().Name}: a copy of the metadata record {path} is not whole (a write was cut short); the other copy is the record.");
				}
				else if (current is null || copy.Sequence > current.Sequence)
				{
					current = copy;
					index = i;
				}
			}
		}
		return (current, index);
	}

	/// <summary>The ".system" page: metadata about the storage itself, or null when it has none.</summary>
	public static ValueTask<byte[]?> ReadSystemAsync<TKey>(this IBlobStorage<TKey> storage, CancellationToken cancellationToken = default)
		where TKey : notnull, IComparable<TKey>
		=> storage.ReadMetadataAsync(SystemPath, cancellationToken);

	/// <summary>Writes the ".system" page.</summary>
	public static ValueTask WriteSystemAsync<TKey>(this IBlobStorage<TKey> storage, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default)
		where TKey : notnull, IComparable<TKey>
		=> storage.WriteMetadataAsync(SystemPath, blob, cancellationToken);

	/// <summary>
	/// The key of the schema record of <paramref name="slot"/>: <see cref="SynqraGuids.SynqraSchemaRecordId"/> with the slot's
	/// SBX header value (the slot as a zigzag number) as its node. Slot 2 ends in 04, the first byte of its records.
	/// </summary>
	public static TKey CreateSchemaKey<TKey>(this IBlobStorage<TKey> storage, uint slot)
		where TKey : notnull, IComparable<TKey>
	{
		if (slot == 0)
		{
			throw new ArgumentOutOfRangeException(nameof(slot), "A schema slot is 1 or more.");
		}
		Span<byte> id = stackalloc byte[16];
		SynqraGuids.SynqraSchemaRecordId.TryWriteBytes(id, bigEndian: true, out _);
		System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(id[8..], System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(id[8..]) | ((ulong)slot << 1));
		return storage.CreateMetadataKey(new Guid(id, bigEndian: true));
	}

	/// <summary>The schema record of <paramref name="slot"/>, or null when the storage holds none.</summary>
	public static ValueTask<byte[]?> ReadSchemaAsync<TKey>(this IBlobStorage<TKey> storage, uint slot, CancellationToken cancellationToken = default)
		where TKey : notnull, IComparable<TKey>
		=> storage.FindBlobAsync(storage.CreateSchemaKey(slot), cancellationToken);

	/// <summary>
	/// The slot whose schema record equals <paramref name="record"/>; when none does, <paramref name="record"/> is written at
	/// the next slot, under the metadata lock. Slots are handed out in order from 1 and a slot's record never changes.
	/// </summary>
	public static async ValueTask<uint> ClaimSchemaSlotAsync<TKey>(this IBlobStorage<TKey> storage, ReadOnlyMemory<byte> record, CancellationToken cancellationToken = default)
		where TKey : notnull, IComparable<TKey>
	{
		// A slot that exists is found without the lock: slots are only ever added.
		var (slot, found) = await storage.FindSchemaSlotAsync(1, record, cancellationToken);
		if (!found)
		{
			await using var hold = await storage.LockMetadataAsync(cancellationToken);
			(slot, found) = await storage.FindSchemaSlotAsync(slot, record, cancellationToken); // what was added before the lock was taken
			if (!found)
			{
				var key = storage.CreateSchemaKey(slot);
				storage.RememberMetadataPath(key, FormattableString.Invariant($".schemas/{slot}"));
				await storage.WriteBlobAsync(key, record, cancellationToken);
				EmergencyLog.Default.LogInformation($"{storage.GetType().Name}: schema slot {slot} written: the first writer of this build's schemas in this store.");
				EmergencyLog.Default.Stage($"schema slot {slot}: written");
			}
			else
			{
				EmergencyLog.Default.Stage($"schema slot {slot}: found under the lock (another writer of this build wrote it first)");
			}
		}
		else
		{
			EmergencyLog.Default.Stage($"schema slot {slot}: found");
		}
		return slot;
	}

	// From a slot on: the slot whose record equals the record (found), else the first slot that holds none.
	static async ValueTask<(uint Slot, bool Found)> FindSchemaSlotAsync<TKey>(this IBlobStorage<TKey> storage, uint from, ReadOnlyMemory<byte> record, CancellationToken cancellationToken)
		where TKey : notnull, IComparable<TKey>
	{
		var slot = from;
		var found = false;
		var held = await storage.ReadSchemaAsync(slot, cancellationToken);
		while (!found && held is not null)
		{
			if (held.AsSpan().SequenceEqual(record.Span))
			{
				found = true;
			}
			else
			{
				slot++;
				held = await storage.ReadSchemaAsync(slot, cancellationToken);
			}
		}
		return (slot, found);
	}

	/// <summary>
	/// Takes the storage's metadata lock, waiting while another writer holds it (see <see cref="BlobStorageMetadataLock{TKey}"/>);
	/// it is released by disposing what is returned. <paramref name="lease"/> is how long a hold lasts unless it is kept
	/// (30 seconds when not said): how long a writer that died is waited for.
	/// </summary>
	public static async ValueTask<BlobStorageMetadataLock<TKey>> LockMetadataAsync<TKey>(this IBlobStorage<TKey> storage, CancellationToken cancellationToken = default, TimeSpan? lease = null)
		where TKey : notnull, IComparable<TKey>
	{
		var hold = new BlobStorageMetadataLock<TKey>(storage, lease ?? TimeSpan.FromSeconds(30));
		try
		{
			while (!await hold.TakeAsync(cancellationToken))
			{
				await Task.Delay(Random.Shared.Next(10, 40), cancellationToken); // another writer holds it: a moment, then again
			}
		}
		catch
		{
			await hold.DisposeAsync(); // what this writer announced does not stay behind
			throw;
		}
		return hold;
	}
}
