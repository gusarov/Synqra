namespace Synqra;

/// <summary>
/// Client → master: a warm client compacting its log asks for the stream's state as of now (plans/snapshot.md §6). Answered like a
/// cold HELLO's snapshot, with this connection's pushes held: <see cref="SnapshotBegin"/>, its chunks and <see cref="SnapshotEnd"/>, or
/// <see cref="SnapshotDeclined"/>; what the master writes after the cut follows as ordinary pushes.
/// </summary>
[SynqraModel("C0DEADD0-1032-8000-9A10-000000000000")] // family A = envelope/message (permanent); mode 9 = staging registry, pinned — this id is not committed yet
[Schema(2026.972, "1 RequestId Guid StreamId Guid")]
public partial class SnapshotRequest : TransportOperation
{
	public required partial Guid RequestId { get; set; }

	public required partial Guid StreamId { get; set; }

	public override string ToString() => $"SnapshotRequest({StreamId}, {RequestId})";
}
