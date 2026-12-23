using Microsoft.Extensions.Logging;
using System.Text.Json;
using Synqra.BlobStorage;

namespace Synqra;

/// <summary>
/// The replication state of each stream as a metadata record of the blob storage that holds the client's log (<c>.replication/</c>
/// and the stream): one database, so clearing the log clears its cursors. The replicator saves it after what it describes is stored,
/// so a state lost with the tab costs a resend at most, and the records a resend repeats are dropped by their tags.
/// </summary>
public sealed class BlobReplicationStateStore(IBlobStorage<(Guid Stream, Guid Sequence)> storage) : IEventReplicationStateStore
{
	public async Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		EventReplicationState? state = null;
		var stored = await storage.ReadMetadataAsync(ComposePath(streamId), cancellationToken);
		if (stored is not null)
		{
			try
			{
				state = JsonSerializer.Deserialize(stored, EventReplicationStateJsonContext.Default.EventReplicationState);
			}
			catch (JsonException ex)
			{
				// Tolerable: a state that cannot be read costs a walk of the log and a resend, never an event.
				EmergencyLog.Default.LogWarning(ex, $"BlobReplicationStateStore: the replication state of stream {streamId} is unreadable; resuming without it.");
			}
		}
		return state;
	}

	public async Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
		=> await storage.WriteMetadataAsync(ComposePath(streamId), JsonSerializer.SerializeToUtf8Bytes(state, EventReplicationStateJsonContext.Default.EventReplicationState), cancellationToken);

	string ComposePath(Guid streamId) => $".replication/{streamId:N}";
}
