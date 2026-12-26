namespace Synqra.AppendStorage;

/// <summary>
/// Optional capability of an append storage other pages or processes on the same device may hold open at the same time (browser
/// tabs over one IndexedDB log). Check with an <c>is</c> pattern.
/// </summary>
public interface ISharedAppendStorage
{
	/// <summary>Whether another page or process holds the storage open now. A storage that cannot tell answers true.</summary>
	Task<bool> IsOpenElsewhereAsync(CancellationToken cancellationToken = default);
}
