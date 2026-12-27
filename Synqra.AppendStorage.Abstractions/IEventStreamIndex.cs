namespace Synqra.AppendStorage;

/// <summary>
/// Optional capability of an event log or its storage: which streams it holds, read by key. An event read back does not name its
/// stream, and a clear takes every stream's.
/// </summary>
internal interface IEventStreamIndex
{
	IAsyncEnumerable<Guid> EnumerateStreamIdsAsync(CancellationToken cancellationToken = default);
}
