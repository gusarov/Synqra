namespace Synqra;

/// <summary>A request to clear a shared storage while holding it alone.</summary>
/// <param name="Wait">How long the other holders have to let go.</param>
/// <param name="IsSafe">Run while holding it alone, before the clear: true lets it clear.</param>
/// <param name="Refill">
/// Run after the clear, still holding it alone: true once what the empty storage needs first is stored. The other holders have it
/// again when it returns, throws or is cancelled, or when this holder's process ends.
/// </param>
public sealed record ClearRequest(TimeSpan Wait, Func<CancellationToken, Task<bool>> IsSafe, Func<CancellationToken, Task<bool>> Refill)
{
	/// <summary>
	/// Whether this holder is done with the storage once it is cleared (a Force Resync: the page reloads). Its own writes are then refused
	/// after the clear, and one that waits before it stops it. Otherwise they wait for the refill and land after it.
	/// </summary>
	internal bool EndsHolder { get; init; }
}
