using System.Runtime.CompilerServices;

namespace Synqra.BlobStorage;

#pragma warning disable CS8424 // The EnumeratorCancellationAttribute will have no effect. It is still useful for tooling.

public interface IBlobStorage<TKey> : IDisposable, IAsyncDisposable
	where TKey : notnull, IComparable<TKey>
{
	/// <summary>
	/// Every key in key order. A null <paramref name="partition"/> reads the whole store; a partition reads only the keys
	/// whose first part is that GUID and stops at the partition's end. A storage whose keys have no partition (single-GUID
	/// keys) throws <see cref="NotSupportedException"/> for a partition. <paramref name="after"/> is a cursor: the read
	/// starts strictly after that key; default starts at the beginning of the partition, or of the store. No key is ever
	/// read as a prefix.
	/// </summary>
	IAsyncEnumerable<TKey> EnumerateKeysAsync(Guid? partition = null, TKey? after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default);

	ValueTask<byte[]> ReadBlobAsync(TKey key, CancellationToken cancellationToken = default);
	ValueTask WriteBlobAsync(TKey key, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default);
	ValueTask DeleteBlobAsync(TKey key, CancellationToken cancellationToken = default);

	/// <summary>
	/// Every key with its blob, in key order. <paramref name="partition"/> and <paramref name="after"/> read as they do in
	/// <see cref="EnumerateKeysAsync"/>.
	/// </summary>
	IAsyncEnumerable<(TKey Key, byte[] Blob)> EnumerateBlobsAsync(Guid? partition = null, TKey? after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default);

	/// <summary>The blob under <paramref name="key"/>, or null when there is none. A storage that can tell by key overrides this scan.</summary>
	async ValueTask<byte[]?> FindBlobAsync(TKey key, CancellationToken cancellationToken = default)
	{
		byte[]? found = null;
		await foreach (var (held, blob) in EnumerateBlobsAsync(cancellationToken: cancellationToken))
		{
			if (held.Equals(key))
			{
				found = blob;
				break;
			}
		}
		return found;
	}

	/// <summary>
	/// The key of the metadata record <paramref name="id"/> names (a GUID v5 of its path with its first two bytes zeroed, see
	/// <see cref="BlobStorageMetadataExtensions"/>): metadata is data, kept under keys of the storage's own. A GUID key is the id
	/// itself; a (GUID, GUID) key files it in the metadata partition (<see cref="SynqraGuids.SynqraMetadataPartitionId"/>). A storage keyed otherwise overrides both
	/// this and <see cref="IsMetadataKey"/>.
	/// </summary>
	TKey CreateMetadataKey(Guid id)
		=> id is TKey plain ? plain
		: (object)(SynqraGuids.SynqraMetadataPartitionId, id) is TKey filed ? filed
		: throw new NotSupportedException($"{GetType().Name} has no metadata key for {typeof(TKey).Name} keys.");

	/// <summary>
	/// Whether <paramref name="key"/> is a metadata record's: a (GUID, GUID) key in the metadata partition, or a GUID that is
	/// the v5 of a metadata path (its first two bytes zero) or a schema record's key. A storage keyed
	/// otherwise has no metadata keys unless it overrides this.
	/// </summary>
	bool IsMetadataKey(TKey key)
	{
		bool metadata;
		if (key is Guid plain)
		{
			Span<byte> id = stackalloc byte[16];
			plain.TryWriteBytes(id, bigEndian: true, out _);
			Span<byte> schemas = stackalloc byte[16];
			SynqraGuids.SynqraSchemaRecordId.TryWriteBytes(schemas, bigEndian: true, out _);
			metadata = plain.Version == 5 && id[0] == 0 && id[1] == 0
				|| id[..10].SequenceEqual(schemas[..10]) // a schema record: the code, then the slot as the node
				;
		}
		else if (key is ValueTuple<Guid, Guid> filed)
		{
			metadata = filed.Item1 == SynqraGuids.SynqraMetadataPartitionId;
		}
		else
		{
			throw new NotSupportedException($"{GetType().Name} has no metadata key for {typeof(TKey).Name} keys.");
		}
		return metadata;
	}


	/// <summary>
	/// Told the path a metadata key was made from, before its record is written. A key does not give its path back, so a
	/// storage that can keep the pointer beside the record does, and its metadata is browsable by name; the others keep nothing.
	/// </summary>
	void RememberMetadataPath(TKey key, string path)
	{
	}

	bool SupportsSyncOperations
#if NETCOREAPP3_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
		=> false
#endif
		;

	void WriteBlob(TKey key, ReadOnlySpan<byte> blob)
#if NETCOREAPP3_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
		=> throw new NotSupportedException($"Synchronous blob writes are not supported by {GetType().Name}.")
#endif
		;

	void DeleteBlob(TKey key)
#if NETCOREAPP3_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
		=> throw new NotSupportedException($"Synchronous blob deletes are not supported by {GetType().Name}.")
#endif
		;
}

/// <summary>
/// Optional capability — implemented only by backends where "wipe everything and resync
/// fresh from the server" is a meaningful, safe recovery action (currently just IndexedDb,
/// a disposable client-local cache). File/Sqlite/Mongo backends are the durable source of
/// truth themselves, so they don't implement this; check with an `is` pattern match rather
/// than adding it to <see cref="IBlobStorage{TKey}"/> itself.
/// </summary>
public interface IClearableBlobStorage
{
	Task ClearAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>A blob store that drops a partition's records before a key in one call, with their unique tags: log compaction.</summary>
public interface IRangeDeletableBlobStorage<TKey>
{
	Task DeleteBeforeAsync(Guid partition, TKey before, CancellationToken cancellationToken = default);
}
