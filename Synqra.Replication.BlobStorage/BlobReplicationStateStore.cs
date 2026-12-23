using Microsoft.Extensions.Logging;
using Synqra.BlobStorage;

namespace Synqra.Replication.BlobStorage;

/// <summary>
/// The replication state of each stream as a metadata record of the blob storage that holds the client's log (<c>.replication/</c>
/// and the stream): one database, so clearing the log clears its cursors. The replicator saves it after what it describes is stored,
/// so a state lost with the tab costs a resend at most, and the records a resend repeats are dropped by their tags.
/// <para>
/// The record: a version byte, then <see cref="EventReplicationState.MyNodeId"/>, <see cref="EventReplicationState.LastEventIdFromMe"/>,
/// <see cref="EventReplicationState.LastSequenceFromMe"/> and <see cref="EventReplicationState.ServerWatermark"/>, 16 big-endian bytes
/// each. It only grows at the end, under the same version: a reader ignores the bytes past those it knows, and a field added
/// later takes its default when the record ends before it. The version changes only when the layout of these 65 bytes does.
/// </para>
/// </summary>
public sealed class BlobReplicationStateStore(IBlobStorage<(Guid Stream, Guid Sequence)> storage) : IEventReplicationStateStore
{
	const byte FormatVersion = 1;
	const int GuidLength = 16;
	const int RecordLength = 1 + 4 * GuidLength;

	public async Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		EventReplicationState? state = null;
		var stored = await storage.ReadMetadataAsync(ComposePath(streamId), cancellationToken);
		if (stored is not null)
		{
			if (stored.Length >= RecordLength && stored[0] == FormatVersion)
			{
				state = ReadRecord(stored);
			}
			else
			{
				// Tolerable: a state that cannot be read costs a walk of the log and a resend, never an event.
				EmergencyLog.Default.LogWarning($"BlobReplicationStateStore: the replication state of stream {streamId} is unreadable ({stored.Length} bytes, version {(stored.Length > 0 ? stored[0] : 0)}); resuming without it.");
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
		var record = new byte[RecordLength]; // on the heap: the storage writes it asynchronously
		WriteRecord(state, record); // as it stands now
		lock (_pending)
		{
			_pending[streamId] = record;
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

	EventReplicationState ReadRecord(ReadOnlySpan<byte> record)
	{
		var fields = record[1..];
		return new EventReplicationState
		{
			MyNodeId = new Guid(fields[..GuidLength], bigEndian: true),
			LastEventIdFromMe = new Guid(fields.Slice(GuidLength, GuidLength), bigEndian: true),
			LastSequenceFromMe = new Guid(fields.Slice(2 * GuidLength, GuidLength), bigEndian: true),
			ServerWatermark = new Guid(fields.Slice(3 * GuidLength, GuidLength), bigEndian: true),
		};
	}

	void WriteRecord(EventReplicationState state, Span<byte> record)
	{
		record[0] = FormatVersion;
		var fields = record[1..];
		state.MyNodeId.TryWriteBytes(fields[..GuidLength], bigEndian: true, out _);
		state.LastEventIdFromMe.TryWriteBytes(fields.Slice(GuidLength, GuidLength), bigEndian: true, out _);
		state.LastSequenceFromMe.TryWriteBytes(fields.Slice(2 * GuidLength, GuidLength), bigEndian: true, out _);
		state.ServerWatermark.TryWriteBytes(fields.Slice(3 * GuidLength, GuidLength), bigEndian: true, out _);
	}

	string ComposePath(Guid streamId) => $".replication/{streamId:N}";
}
