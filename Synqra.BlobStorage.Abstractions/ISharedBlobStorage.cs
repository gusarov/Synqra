using Synqra.AppendStorage;

namespace Synqra.BlobStorage;

/// <summary>
/// Optional capability of a blob store other pages or processes on the same device may hold open at the same time (browser tabs
/// over one IndexedDB): one holder may clear it while it alone holds it. Check with an <c>is</c> pattern.
/// </summary>
public interface ISharedBlobStorage
{
	/// <inheritdoc cref="ISharedAppendStorage.ClearAloneAsync"/>
	Task<ClearOutcome> ClearAloneAsync(ClearRequest request, CancellationToken cancellationToken = default);

	/// <inheritdoc cref="ISharedAppendStorage.YieldRequested"/>
	event Func<YieldRequest, Task>? YieldRequested;
}
