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

	/// <summary>
	/// <see cref="AppendAtTailAsync"/> for a run of records with ascending keys in one partition, after <paramref name="expectedTail"/>:
	/// one result per record, <see cref="TailAppendResult.Appended"/> or <see cref="TailAppendResult.Duplicate"/> (left out), and
	/// <see cref="TailAppendResult.TailMoved"/> for every record from the first one the tail moved under (none of those is written).
	/// A storage that writes the run in one transaction moves the tail for all of it or for none; this default writes one at a time.
	/// </summary>
	async ValueTask<IReadOnlyList<TailAppendResult>> AppendBatchAtTailAsync(IReadOnlyList<TailAppendRecord<TKey>> records, TKey expectedTail, CancellationToken cancellationToken = default)
	{
		var results = new TailAppendResult[records.Count];
		var tail = expectedTail;
		var moved = false;
		for (var i = 0; i < records.Count; i++)
		{
			var record = records[i];
			results[i] = moved ? TailAppendResult.TailMoved : await AppendAtTailAsync(record.Key, record.Blob, record.Json, record.UniqueTag, tail, cancellationToken);
			moved = results[i] == TailAppendResult.TailMoved;
			if (results[i] == TailAppendResult.Appended)
			{
				tail = record.Key;
			}
		}
		return results;
	}
}

/// <summary>One record of <see cref="ITailAppendBlobStorage{TKey}.AppendBatchAtTailAsync"/>.</summary>
public readonly record struct TailAppendRecord<TKey>(TKey Key, ReadOnlyMemory<byte> Blob, string? Json, string UniqueTag);
