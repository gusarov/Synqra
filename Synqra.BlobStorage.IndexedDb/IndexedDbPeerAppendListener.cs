using Microsoft.JSInterop;

namespace Synqra.BlobStorage.IndexedDb;

/// <summary>What the page's script calls when another tab of the browser appended to a store (indexedDbJsInterop: listenForPeerAppends).</summary>
public sealed class IndexedDbPeerAppendListener(Action tellStorage)
{
	[JSInvokable]
	public void NotifyPeerAppended() => tellStorage();
}
