namespace Synqra.AppendStorage;

/// <summary>
/// Optional capability of a storage several writers share (browser tabs over one IndexedDB log): an item is appended only while its
/// partition's last record is still the one the caller saw, checked and written in one transaction. Check with an <c>is</c> pattern.
/// </summary>
public interface ITailAppendStorage<T, TKey>
{
	/// <summary>Whether this storage can append at an expected tail at all: a wrapper answers for what it wraps.</summary>
	bool CanAppendAtTail { get; }

	/// <summary>True when appended; false when another record came after <paramref name="expectedTail"/> first, or the item is stored already: nothing is written.</summary>
	Task<bool> AppendAtTailAsync(T item, TKey expectedTail, CancellationToken cancellationToken = default);
}
