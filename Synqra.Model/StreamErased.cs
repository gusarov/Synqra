namespace Synqra;

/// <summary>
/// Master → client: the stream was erased. A client holding it wipes its local log and cursors and ends its run
/// (<see cref="IEventReplicationService.IsStreamErased"/>), so a browser never offers the erased events again. Sent to every
/// connection subscribed to the stream when it is erased, and to any connection that subscribes to it afterwards.
/// </summary>
[SynqraModel("C0DEADD0-1032-8000-9A10-000000000000")] // family A = envelope/message (permanent); mode 9 = staging registry, pinned — this id is not committed yet
[Schema(2026.969, "1 StreamId Guid")]
public partial class StreamErased : TransportOperation
{
	public required partial Guid StreamId { get; set; }

	public override string ToString() => $"StreamErased({StreamId})";
}
