namespace Synqra;

/// <summary>
/// Where a client keeps its <see cref="EventReplicationState"/> between runs, keyed by the stream the connection
/// serves. A browser keeps it beside its log (<see cref="BlobReplicationStateStore"/>, a metadata record of the log's own
/// storage); without one the state lives for the process only and every start asks the server for the whole stream again.
/// </summary>
public interface IEventReplicationStateStore
{
	Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default);

	Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default);
}
