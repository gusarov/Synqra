namespace Synqra.AppendStorage;

/// <summary>
/// Optional capability: single typed records an append storage keeps beside its items, each under a path. They are no items (no
/// read of the storage returns one), a write replaces the record, and clearing the storage clears them. How a value is stored is the
/// storage's own matter.
/// </summary>
public interface IMetadataStorage
{
	/// <summary>
	/// The record at <paramref name="path"/>; null when there is none, or when this build cannot read it (a newer build wrote it),
	/// which the storage logs. So only what the caller can do without belongs here.
	/// </summary>
	ValueTask<T?> ReadMetadataAsync<T>(string path, CancellationToken cancellationToken = default) where T : class;

	/// <summary>Replaces the record at <paramref name="path"/>. The storage may keep the instance itself: it must not change afterwards.</summary>
	ValueTask WriteMetadataAsync<T>(string path, T value, CancellationToken cancellationToken = default) where T : class;
}
