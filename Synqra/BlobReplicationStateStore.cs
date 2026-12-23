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

	// One write at a time: a write replaces the copy that is not current (delete, then add), so two at once would add one key twice.
	readonly SemaphoreSlim _writes = new(1, 1);

	// The newest state of each stream not yet written: saves that queue behind a write are written once, as the newest of them.
	readonly Dictionary<Guid, byte[]> _pending = new();

	public async Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
	{
		lock (_pending)
		{
			_pending[streamId] = JsonSerializer.SerializeToUtf8Bytes(state, EventReplicationStateJsonContext.Default.EventReplicationState); // as it stands now
		}
		await _writes.WaitAsync(cancellationToken);
		try
		{
			byte[]? newest;
			lock (_pending)
			{
				_pending.Remove(streamId, out newest);
			}
			if (newest is not null) // null: a write since this save took its state, or a newer one
			{
				try
				{
					await storage.WriteMetadataAsync(ComposePath(streamId), newest, cancellationToken);
				}
				catch
				{
					lock (_pending)
					{
						_pending.TryAdd(streamId, newest); // the next save writes it, unless a newer one is waiting
					}
					throw;
				}
			}
		}
		finally
		{
			_writes.Release();
		}
	}

	string ComposePath(Guid streamId) => $".replication/{streamId:N}";
}
