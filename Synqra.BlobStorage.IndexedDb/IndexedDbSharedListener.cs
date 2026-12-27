using Microsoft.JSInterop;

namespace Synqra.BlobStorage.IndexedDb;

/// <summary>What the page's script calls when another page asks to clear the database, and once this page has it again (indexedDbJsInterop: listenForYieldRequests).</summary>
internal sealed class IndexedDbSharedListener(Func<Task<bool>> answer, Action<bool> back)
{
	/// <summary>True when this page keeps the database.</summary>
	[JSInvokable]
	public Task<bool> RequestYield() => answer();

	/// <summary>This page has the database again: true when it was cleared meanwhile.</summary>
	[JSInvokable]
	public void CompleteYield(bool wasReset) => back(wasReset);
}
