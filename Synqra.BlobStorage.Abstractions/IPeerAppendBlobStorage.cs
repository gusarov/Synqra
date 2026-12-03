namespace Synqra.BlobStorage;

/// <summary>
/// Optional capability of a blob store several writers share (browser tabs over one IndexedDB): each writer hears of the
/// others' appends, so what it keeps over the store (a model) follows writes it did not make. Check with an <c>is</c> pattern.
/// </summary>
public interface IPeerAppendBlobStorage
{
	/// <summary>Another writer appended to the store, and the record is there to read. Never raised for this writer's own appends.</summary>
	event Action? PeerAppended;
}
