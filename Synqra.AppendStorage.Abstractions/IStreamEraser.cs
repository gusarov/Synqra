namespace Synqra.AppendStorage;

/// <summary>
/// A store that can erase one stream completely: every record it holds for the stream (events, documents, cached state) is
/// removed, so nothing of the stream can be read back from it. Idempotent: erasing a stream it holds nothing of succeeds. The
/// host erases a stream through <c>StreamErasure</c>, which tombstones it first and runs every store's erase
/// (docs/model.md §11).
/// </summary>
public interface IStreamEraser
{
	Task EraseStreamAsync(Guid streamId, CancellationToken cancellationToken = default);
}
