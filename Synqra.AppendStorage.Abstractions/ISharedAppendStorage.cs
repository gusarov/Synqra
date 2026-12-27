namespace Synqra.AppendStorage;

/// <summary>
/// Optional capability of an append storage other pages or processes on the same device may hold open at the same time (browser
/// tabs over one IndexedDB log): one holder may clear it while it alone holds it. Check with an <c>is</c> pattern.
/// </summary>
public interface ISharedAppendStorage
{
	/// <summary>
	/// Asks every other holder to let go (<see cref="YieldRequested"/>), waiting at most <see cref="ClearRequest.Wait"/>. Holding it
	/// alone: clears it when <see cref="ClearRequest.IsSafe"/> answers true, then runs <see cref="ClearRequest.Refill"/> before any
	/// other holder has it again.
	/// </summary>
	Task<ClearOutcome> ClearAloneAsync(ClearRequest request, CancellationToken cancellationToken = default);

	/// <summary>Another holder wants to clear the storage; answer through the request, before the handler's task ends.</summary>
	event Func<YieldRequest, Task>? YieldRequested;
}
