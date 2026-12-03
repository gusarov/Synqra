namespace Synqra.AppendStorage;

/// <summary>
/// Optional capability of an append storage several writers share (browser tabs over one IndexedDB log): each writer hears of
/// the others' appends, so what it keeps over the storage (a model) follows writes it did not make. A storage only one writer
/// has does not implement it, or never raises it. Check with an <c>is</c> pattern.
/// </summary>
public interface IPeerAppendStorage
{
	/// <summary>Another writer appended to the storage, and the item is there to read. Never raised for this writer's own appends.</summary>
	event Action? PeerAppended;
}
