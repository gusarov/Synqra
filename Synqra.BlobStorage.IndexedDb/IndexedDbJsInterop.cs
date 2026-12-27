using Microsoft.JSInterop;

namespace Synqra.BlobStorage.IndexedDb;

// Thin, stateless wrapper over the JS module. Every call names the database explicitly so a
// single shared interop instance can serve the several per-stream databases the browser opens
// over its lifetime (one per stream — see IndexedDbBlobStorage). The database name already
// encodes the stream id; the object store name partitions blob kinds within a stream.
public class IndexedDbJsInterop : IAsyncDisposable
{
	private readonly Lazy<Task<IJSObjectReference>> _moduleTask;

	public IndexedDbJsInterop(IJSRuntime jsRuntime)
	{
		_moduleTask = new Lazy<Task<IJSObjectReference>>(() => jsRuntime
			.InvokeAsync<IJSObjectReference>("import", "./_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js")
			.AsTask());
	}

	public async Task InitializeAsync(string databaseName, string objectStoreName)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("initialize", databaseName, objectStoreName);
	}

	/// <summary>The database's version: 1 when new, N + 1 once upgrade N of its records is done.</summary>
	public async Task<int> GetVersionAsync(string databaseName, string objectStoreName)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<int>("getVersion", databaseName, objectStoreName);
	}

	/// <summary>Moves the database up to <paramref name="version"/> unless it is there already; returns the version it has afterwards.</summary>
	public async Task<int> RaiseVersionAsync(string databaseName, string objectStoreName, int version)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<int>("raiseVersion", databaseName, objectStoreName, version);
	}

	/// <summary>Deletes a whole database: "absent", "deleted", or "blocked" while another tab holds it (it then goes when that tab closes).</summary>
	public async Task<string> DeleteDatabaseAsync(string databaseName)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<string>("deleteDatabase", databaseName);
	}

	public async Task CloseDatabaseAsync(string databaseName)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("closeDatabase", databaseName);
	}

	public async Task AddBlobAsync(string databaseName, string objectStoreName, string storeName, string keyText, ReadOnlyMemory<byte> blob, string? json)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("addBlob", databaseName, objectStoreName, storeName, keyText, blob.ToArray(), json);
	}

	/// <summary>The last key text of the partition (of the store when it is null), or null when it holds none.</summary>
	public async Task<string?> GetTailKeyAsync(string databaseName, string objectStoreName, string storeName, string? partitionText)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<string?>("getTailKey", databaseName, objectStoreName, storeName, partitionText);
	}

	/// <summary>One transaction: writes the record and its tag only while the tag is new and the tail of the partition is <paramref name="expectedTailText"/> (null = empty).</summary>
	public async Task<string> AppendAtTailAsync(string databaseName, string objectStoreName, string storeName, string keyText, ReadOnlyMemory<byte> blob, string? json, string uniqueTag, string? expectedTailText, string? partitionText)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<string>("appendAtTail", databaseName, objectStoreName, storeName, keyText, blob.ToArray(), json, uniqueTag, expectedTailText, partitionText);
	}

	/// <summary>One transaction for a run of records: "tailMoved" alone, or "appended" / "duplicate" per record (see appendBatchAtTail).</summary>
	public async Task<string[]> AppendBatchAtTailAsync(string databaseName, string objectStoreName, string storeName, string[] keyTexts, byte[][] blobs, string?[] jsons, string[] uniqueTags, string? expectedTailText, string? partitionText)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<string[]>("appendBatchAtTail", databaseName, objectStoreName, storeName, keyTexts, blobs, jsons, uniqueTags, expectedTailText, partitionText);
	}

	/// <summary>Holds the database's lock alone once every other page let go within the wait; the hold's handle, or null when given up (see acquireAlone).</summary>
	internal async Task<string?> AcquireAloneAsync(string databaseName, string objectStoreName, int waitMilliseconds)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<string?>("acquireAlone", databaseName, objectStoreName, waitMilliseconds);
	}

	/// <summary>While holding it alone: the store's records and tags go, and the database's reset count moves. False when the hold was given up.</summary>
	internal async Task<bool> ClearAloneAsync(string databaseName, string objectStoreName, string storeName, string handle)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<bool>("clearAlone", databaseName, objectStoreName, storeName, handle);
	}

	/// <summary>Ends a hold alone: this page holds the lock shared again.</summary>
	internal async Task ReleaseAloneAsync(string databaseName, string handle)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("releaseAlone", databaseName, handle);
	}

	/// <summary>From now on <paramref name="listener"/> answers other pages' requests to clear the database, and hears the outcome.</summary>
	internal async Task ListenForYieldRequestsAsync(string databaseName, string objectStoreName, DotNetObjectReference<IndexedDbSharedListener> listener)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("listenForYieldRequests", databaseName, objectStoreName, listener);
	}

	/// <summary>From now on <paramref name="listener"/> is told of every append another tab makes to the store (see appendAtTail).</summary>
	public async Task ListenForPeerAppendsAsync(string databaseName, string storeName, DotNetObjectReference<IndexedDbPeerAppendListener> listener)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("listenForPeerAppends", databaseName, storeName, listener);
	}

	public async Task<byte[]?> GetBlobAsync(string databaseName, string objectStoreName, string storeName, string keyText)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<byte[]?>("getBlob", databaseName, objectStoreName, storeName, keyText);
	}

	public async Task<IEnumerable<string>> GetKeysAsync(string databaseName, string objectStoreName, string storeName, string? fromKeyText = default, bool fromExclusive = false, int pageSize = 1024)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<IEnumerable<string>>("getKeys", databaseName, objectStoreName, storeName, fromKeyText, fromExclusive, pageSize);
	}

	/// <summary>One page of records packed by getBlobsPage: per record a 4-byte key length, the key's UTF-8, a 4-byte blob length, the blob.</summary>
	public async Task<byte[]> GetBlobsPageAsync(string databaseName, string objectStoreName, string storeName, string? fromKeyText = default, bool fromExclusive = false, int pageSize = 1024)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<byte[]>("getBlobsPage", databaseName, objectStoreName, storeName, fromKeyText, fromExclusive, pageSize);
	}

	/// <summary>One transaction, keys only: up to <paramref name="pageSize"/> key texts of the store after the key.</summary>
	public async Task<string[]> GetKeyPageAsync(string databaseName, string objectStoreName, string storeName, string? fromKeyText, bool fromExclusive, int pageSize)
	{
		var module = await _moduleTask.Value;
		return await module.InvokeAsync<string[]>("getKeyPage", databaseName, objectStoreName, storeName, fromKeyText, fromExclusive, pageSize);
	}

	public async Task DeleteAsync(string databaseName, string objectStoreName, string storeName, string keyText)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("deleteByKey", databaseName, objectStoreName, storeName, keyText);
	}

	/// <summary>Wipes every record for this storeName within the named database only — used by resync recovery.</summary>
	public async Task ClearStoreAsync(string databaseName, string objectStoreName, string storeName)
	{
		var module = await _moduleTask.Value;
		await module.InvokeVoidAsync("clearStore", databaseName, objectStoreName, storeName);
	}

	public async ValueTask DisposeAsync()
	{
		if (_moduleTask.IsValueCreated)
		{
			var module = await _moduleTask.Value;
			await module.DisposeAsync();
		}
	}
}
