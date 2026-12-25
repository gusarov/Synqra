using Synqra.AppendStorage;

namespace Synqra;

/// <summary>
/// The replication state of each stream as a metadata record of the storage that holds the client's log (<c>.replication/</c> and
/// the stream), so clearing the log clears its cursors. The replicator saves it after what it describes is stored, so a state lost
/// with the process costs a resend at most, and the records a resend repeats are dropped by their ids.
/// </summary>
public sealed class MetadataReplicationStateStore(IMetadataStorage metadata) : IEventReplicationStateStore
{
	// One write at a time: a storage may replace a record in steps (delete, then add), so two at once would add one key twice.
	readonly SemaphoreSlim _writes = new(1, 1);

	// The newest state of each stream not yet written: saves that queue behind a write are written once, as the newest of them.
	readonly Dictionary<Guid, EventReplicationState> _pending = new();

	public async Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default)
		=> await metadata.ReadMetadataAsync<EventReplicationState>(ComposePath(streamId), cancellationToken);

	public async Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
	{
		var copy = Copy(state); // as it stands now: the replicator goes on changing its own
		lock (_pending)
		{
			_pending[streamId] = copy;
		}
		await _writes.WaitAsync(cancellationToken);
		try
		{
			EventReplicationState? newest;
			lock (_pending)
			{
				_pending.Remove(streamId, out newest);
			}
			if (newest is not null) // null: a write since this save took its state, or a newer one
			{
				try
				{
					await metadata.WriteMetadataAsync(ComposePath(streamId), newest, cancellationToken);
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

	EventReplicationState Copy(EventReplicationState state) => new()
	{
		MyNodeId = state.MyNodeId,
		LastEventIdFromMe = state.LastEventIdFromMe,
		LastSequenceFromMe = state.LastSequenceFromMe,
		ServerWatermark = state.ServerWatermark,
	};

	string ComposePath(Guid streamId) => $".replication/{streamId:N}";
}
