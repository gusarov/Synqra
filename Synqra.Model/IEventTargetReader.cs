namespace Synqra;

/// <summary>
/// A log storage that reads one object's events through an index (Mongo: <c>_sid</c>, <c>TargetId</c>, <c>_id</c>), so an
/// object's history never scans its stream.
/// </summary>
public interface IEventTargetReader
{
	/// <summary>The events of the stream whose <see cref="SingleObjectEvent.TargetId"/> is <paramref name="targetId"/>, strictly after <paramref name="after"/> (default: from the start), in sequence order.</summary>
	IAsyncEnumerable<Event> ReadTargetAsync(Guid streamId, Guid targetId, Guid after = default, CancellationToken cancellationToken = default);
}
