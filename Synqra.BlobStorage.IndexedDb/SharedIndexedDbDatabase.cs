using Microsoft.Extensions.Options;

namespace Synqra.BlobStorage.IndexedDb;

/// <summary>
/// The IndexedDB database every store of a stream shared before each store had a database of its own ({db} or
/// {db}-{streamId:N}). Nothing reads it any more; a host that is done with what it holds deletes it.
/// </summary>
public class SharedIndexedDbDatabase
{
	private readonly IndexedDbJsInterop _indexedDbInterop;
	private readonly string _databaseName;

	public SharedIndexedDbDatabase(IndexedDbJsInterop indexedDbInterop, IOptions<IndexedDbBlobStorageOptions> options, StreamPin? streamPin = null)
	{
		_indexedDbInterop = indexedDbInterop;
		_databaseName = IndexedDbBlobStorage<Guid>.ComposeSharedDatabaseName(options.Value.DatabaseName, streamPin);
	}

	public string DatabaseName => _databaseName;

	/// <summary>Deletes the database: "absent", "deleted", or "blocked" while a tab of an earlier build holds it (it then goes when that tab closes).</summary>
	public Task<string> DeleteAsync() => _indexedDbInterop.DeleteDatabaseAsync(_databaseName);
}
