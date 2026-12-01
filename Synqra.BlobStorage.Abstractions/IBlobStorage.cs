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
