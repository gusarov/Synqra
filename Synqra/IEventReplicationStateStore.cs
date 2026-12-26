namespace Synqra;

/// <summary>
/// Where a client keeps its <see cref="EventReplicationState"/> between runs, keyed by the stream the connection
/// serves. The host decides the medium and the store its format; without one the state lives for the process only
/// and every start asks the server for the whole stream again.
/// </summary>
public interface IEventReplicationStateStore
{
	Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default);

	/// <remarks>Saves of one stream take effect in the order they were called: a Force Resync clears the cursors while an earlier save may still be under way.</remarks>
	Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default);
}
