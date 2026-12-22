namespace Synqra;

/// <summary>A write or a read named a stream that was erased: its id is never served or written again (docs/model.md §11).</summary>
public sealed class StreamErasedException : InvalidOperationException
{
	public StreamErasedException(Guid streamId)
		: base($"Stream {streamId} was erased: nothing is read from it or written to it again.")
	{
		StreamId = streamId;
	}

	public Guid StreamId { get; }
}
