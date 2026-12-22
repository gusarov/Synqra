namespace Synqra.AppendStorage;

/// <summary>
/// The tombstones of erased streams, kept by the store that holds the stream's log: an erased stream id is never written again
/// (docs/model.md §11). A tombstone keeps the id only, nothing of the stream's content.
/// </summary>
public interface IErasedStreams
{
	/// <summary>Whether the stream was erased.</summary>
	Task<bool> IsErasedAsync(Guid streamId, CancellationToken cancellationToken = default);

	/// <summary>Records the stream as erased; marking it again is a no-op.</summary>
	Task MarkErasedAsync(Guid streamId, CancellationToken cancellationToken = default);
}
