using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;
using Synqra.BlobStorage;

namespace Synqra.BlobStorage.File;

public class FileBlobStorage<TKey> : IBlobStorage<TKey>
	where TKey : notnull, IComparable<TKey>
{
	private readonly Func<TKey, string> _getPathFromKey;
	private readonly Func<string, TKey> _getKeyFromPath;
	private readonly string _folderPath;
	// The store's own folder of metadata paths: a file per path (".schemas/1" is "metadata/.schemas/1") that holds the key of
	// the metadata record, never its data. No key's file can sit under it: a key's first folder is 2 to 6 characters long.
	private const string MetadataFolder = "metadata";
	private bool _created;

	public FileBlobStorage(
		  FileBlobStorageOptions options
		, string storeName
		, Func<TKey, string> getPathFromKey
		, Func<string, TKey> getKeyFromPath
		)
	{
		_getPathFromKey = getPathFromKey;
		_getKeyFromPath = getKeyFromPath;
		_folderPath = ResolveFolder(options.Folder, storeName);
	}

	public bool SupportsSyncOperations => true;

	private static string ResolveFolder(string rootFolder, string storeName)
	{
		var path = string.IsNullOrWhiteSpace(rootFolder)
			? Path.Combine("storage", "[Store]")
			: rootFolder;

		if (path.Contains("[Store]", StringComparison.Ordinal))
		{
			path = path.Replace("[Store]", storeName, StringComparison.Ordinal);
		}
		else
		{
			path = Path.Combine(path, storeName);
		}

		return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
	}

	private void EnsureCreated()
	{
		if (_created)
		{
			return;
		}

		Directory.CreateDirectory(_folderPath);
		_created = true;
	}

	public ValueTask<byte[]> ReadBlobAsync(TKey key, CancellationToken cancellationToken = default)
	{
		var fileName = GetFileNameFor(_getPathFromKey(key), create: false);
		if (!System.IO.File.Exists(fileName))
		{
			throw new FileNotFoundException("Blob is not found", fileName);
		}

		return ValueTask.FromResult(System.IO.File.ReadAllBytes(fileName));
	}

	public ValueTask<byte[]?> FindBlobAsync(TKey key, CancellationToken cancellationToken = default)
	{
		var fileName = GetFileNameFor(_getPathFromKey(key), create: false);
		return ValueTask.FromResult(System.IO.File.Exists(fileName) ? System.IO.File.ReadAllBytes(fileName) : null);
	}

	/// <summary>Keeps the path of a metadata record as a file under "metadata" that holds the record's key: the folder is browsable by name.</summary>
	public void RememberMetadataPath(TKey key, string path)
	{
		var segments = path.Split('/');
		if (segments.Any(x => x.Length == 0 || x == "." || x == ".." || x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
		{
			throw new ArgumentException($"\"{path}\" is not a metadata path a folder can hold.", nameof(path));
		}
		var fileName = Path.Combine([_folderPath, MetadataFolder, .. segments]);
		if (!System.IO.File.Exists(fileName))
		{
			Directory.CreateDirectory(Path.GetDirectoryName(fileName)!);
			System.IO.File.WriteAllText(fileName, _getPathFromKey(key));
		}
	}

	public ValueTask WriteBlobAsync(TKey key, ReadOnlyMemory<byte> blob, CancellationToken cancellationToken = default)
	{
		EnsureCreated();
		var fileName = GetFileNameFor(_getPathFromKey(key), create: true);
#if NET9_0_OR_GREATER
		return new ValueTask(System.IO.File.WriteAllBytesAsync(fileName, blob, cancellationToken));
#else
		return new ValueTask(System.IO.File.WriteAllBytesAsync(fileName, blob.ToArray(), cancellationToken));
#endif
	}

	public ValueTask DeleteBlobAsync(TKey key, CancellationToken cancellationToken = default)
	{
		var fileName = GetFileNameFor(_getPathFromKey(key), create: false);
		if (System.IO.File.Exists(fileName))
		{
			System.IO.File.Delete(fileName);
		}

		return ValueTask.CompletedTask;
	}

	public async IAsyncEnumerable<TKey> EnumerateKeysAsync(Guid? partition = null, TKey? after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		foreach (var (keyHex, _) in EnumerateFilesIn(partition, after, cancellationToken))
		{
			yield return _getKeyFromPath(keyHex);
		}

		await Task.CompletedTask;
	}

	public async IAsyncEnumerable<(TKey Key, byte[] Blob)> EnumerateBlobsAsync(Guid? partition = null, TKey? after = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		foreach (var (keyHex, fileInfo) in EnumerateFilesIn(partition, after, cancellationToken))
		{
			var blob = await System.IO.File.ReadAllBytesAsync(fileInfo.FullName, cancellationToken);
			yield return (_getKeyFromPath(keyHex), blob);
		}
	}

	// The files of the partition (of the store when null) whose keys follow after, in key order, until cancelled.
	private IEnumerable<(string KeyHex, FileInfo File)> EnumerateFilesIn(Guid? partition, TKey? after, CancellationToken cancellationToken)
	{
		if (partition is not null && typeof(TKey) != typeof((Guid, Guid)))
		{
			throw new NotSupportedException($"{GetType().Name} keys of {typeof(TKey).Name} have no partition; only (Guid, Guid) keys do.");
		}

		// A partition's keys all live under its own folder: the walk never leaves it.
		var partitionHex = partition?.ToString("N");
		var rootInfo = new DirectoryInfo(partitionHex is null ? _folderPath : Path.Combine(_folderPath, GetFileNameForRec(partitionHex)));
		if (rootInfo.Exists)
		{
			var afterHex = after is null || Equals(after, default(TKey)) ? null : _getPathFromKey(after);
			foreach (var fileInfo in EnumerateFilesRecursive(rootInfo, skip: MetadataFolder).TakeWhile(_ => !cancellationToken.IsCancellationRequested))
			{
				var keyHex = GetKeyHexFromPath(fileInfo.FullName);
				var admitted = (partitionHex is null || keyHex.StartsWith(partitionHex, StringComparison.OrdinalIgnoreCase))
					&& (afterHex is null || string.CompareOrdinal(keyHex, afterHex) > 0);
				if (admitted)
				{
					yield return (keyHex, fileInfo);
				}
			}
		}
	}

	private IEnumerable<FileInfo> EnumerateFilesRecursive(DirectoryInfo directoryInfo, string? skip = null)
	{
		foreach (var objectFileInfo in directoryInfo.EnumerateFiles().OrderBy(x => x.Name, StringComparer.Ordinal))
		{
			yield return objectFileInfo;
		}

		foreach (var subDirectoryInfo in directoryInfo.EnumerateDirectories().Where(x => x.Name != skip).OrderBy(x => x.Name, StringComparer.Ordinal))
		{
			foreach (var nested in EnumerateFilesRecursive(subDirectoryInfo))
			{
				yield return nested;
			}
		}
	}

	private string GetKeyHexFromPath(string fullPath)
	{
		var relative = fullPath.Substring(_folderPath.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		relative = relative.Replace(Path.DirectorySeparatorChar.ToString(), string.Empty);
		relative = relative.Replace(Path.AltDirectorySeparatorChar.ToString(), string.Empty);
		return relative;
	}

	internal string GetFileNameFor(string key, bool create)
	{
		var originalKey = key;
		if (!key.Contains(Path.DirectorySeparatorChar) && !key.Contains(Path.AltDirectorySeparatorChar))
		{
			key = GetFileNameForRec(key);
		}

		key = Path.Combine(_folderPath, key);
		if (EmergencyLog.Default.IsEnabled(LogLevel.Debug)) // the message is built per call; off, nothing is
		{
			EmergencyLog.Default.LogDebug("GetFileNameFor: " + originalKey + " -> " + key);
		}
		if (create)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(key)!);
		}

		return key;
	}

	public static string GetFileNameForRec(string key)
	{
		int prefLen;
		if (key.Length >= 32 && Guid.TryParse(key[..32], out var guid))
		{
			if (guid.GetVersion() == 7)
			{
				prefLen = 6;
			}
			else if (guid.GetVersion() == 6)
			{
				prefLen = 5;
			}
			else
			{
				prefLen = 3;
			}

			var objPref = key[..prefLen];
			var objPath = Path.Combine(objPref, key[prefLen..32]);
			if (key.Length <= 32)
			{
				return objPath;
			}

			return Path.Combine(objPath, GetFileNameForRec(key[32..]));
		}

		prefLen = 2;
		var prefix = key[..prefLen];
		return Path.Combine(prefix, key[prefLen..]);
	}

	public void WriteBlob(TKey key, ReadOnlySpan<byte> blob)
	{
		EnsureCreated();
		var fileName = GetFileNameFor(_getPathFromKey(key), create: true);

#if NET9_0_OR_GREATER
		System.IO.File.WriteAllBytes(fileName, blob);
#else
		System.IO.File.WriteAllBytes(fileName, blob.ToArray());
#endif
	}

	public void DeleteBlob(TKey key)
	{
		var fileName = GetFileNameFor(_getPathFromKey(key), create: false);
		if (System.IO.File.Exists(fileName))
		{
			System.IO.File.Delete(fileName);
		}
	}

	public void Dispose()
	{
	}

	public ValueTask DisposeAsync()
	{
		return ValueTask.CompletedTask;
	}
}
