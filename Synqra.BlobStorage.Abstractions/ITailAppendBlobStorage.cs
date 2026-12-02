namespace Synqra.BlobStorage;

/// <summary>What <see cref="ITailAppendBlobStorage{TKey}.AppendAtTailAsync"/> did.</summary>
public enum TailAppendResult
{
	/// <summary>The blob was written under its key.</summary>
	Appended,

	/// <summary>A record with the same unique tag is stored already; nothing was written.</summary>
	Duplicate,

	/// <summary>The partition's last key is no longer the expected tail; nothing was written. Read the tail and try again.</summary>
	TailMoved,
}

/// <summary>
/// A blob store several writers may share without talking to each other (browser tabs sharing one IndexedDB): a write
/// lands only at the current tail of its partition and only once per unique tag, both checked and written in one transaction.
/// A tail is a partition's own: the first part of a (GUID, GUID) key names the partition, and what other partitions hold, or
/// where a storage keeps them, does not move it. A storage whose keys have no partition has one tail, the store's.
/// </summary>
public interface ITailAppendBlobStorage<TKey> : IBlobStorage<TKey>
	where TKey : notnull, IComparable<TKey>
{
	/// <summary>The last key of <paramref name="partition"/>, or default when it holds none; null reads the whole store's.</summary>
	ValueTask<TKey> ReadTailAsync(Guid? partition = null, CancellationToken cancellationToken = default);

	/// <summary>
	/// Writes <paramref name="blob"/> under <paramref name="key"/> if the last key of the key's partition is still
	/// <paramref name="expectedTail"/> (default: the partition is empty) and no record carries <paramref name="uniqueTag"/>.
	/// </summary>
	ValueTask<TailAppendResult> AppendAtTailAsync(TKey key, ReadOnlyMemory<byte> blob, string? json, string uniqueTag, TKey expectedTail, CancellationToken cancellationToken = default);
}
