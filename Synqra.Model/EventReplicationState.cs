namespace Synqra;

/// <summary>
/// Per-node replication bookkeeping. <see cref="ServerWatermark"/> is the server's watermark this node has caught up
/// to (every committed sequence at or below it is in the local log); it is what HELLO sends, so a persisted state
/// (IEventReplicationStateStore) resumes with the delta instead of the whole stream. The server
/// dedups by EventId regardless, so a stale or cold value only costs re-sent frames, never correctness.
/// <para>A member added here halts the open clients of older builds until they reload: the type is never sent, but the schemas compared at HELLO include it (docs/replication-version.md).</para>
/// </summary>
[SynqraModel("C0DEADD0-1032-8000-8A01-000000000000")] // committed: every schema record a build writes names it, so it never changes
[Schema(2026.982, "1 MyNodeId Guid LastEventIdFromMe Guid LastSequenceFromMe Guid ServerWatermark Guid")]
public partial class EventReplicationState
{
	public EventReplicationState()
	{
		MyNodeId = Guid.NewGuid();
	}

	public partial Guid MyNodeId { get; set; }

	public partial Guid LastEventIdFromMe { get; set; }

	/// <summary>Where <see cref="LastEventIdFromMe"/> sits in the local log: a connection reads only what follows it. Empty: not known, the log is walked once.</summary>
	public partial Guid LastSequenceFromMe { get; set; }

	public partial Guid ServerWatermark { get; set; }
}
