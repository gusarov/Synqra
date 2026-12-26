namespace Synqra.BlobStorage;

/// <summary>
/// Optional capability of a blob store other pages or processes on the same device may hold open at the same time (browser tabs
/// over one IndexedDB). Check with an <c>is</c> pattern.
/// </summary>
public interface ISharedBlobStorage
{
	/// <summary>Whether another page or process holds the store open now. A store that cannot tell answers true.</summary>
	Task<bool> IsOpenElsewhereAsync(CancellationToken cancellationToken = default);
}
