using Microsoft.Extensions.Logging;

namespace Synqra.BlobStorage;

/// <summary>
/// A hold on a blob storage's metadata lock (<see cref="BlobStorageMetadataExtensions.LockMetadataAsync"/>), for a storage
/// whose keys are (GUID, GUID). It asks of the storage only that a finished write is seen by every later read and listing: it
/// holds on a storage that overwrites a key as on one that refuses to.
/// <para>
/// A writer announces itself with a claim, a record of its own "{owner} {expires, unix ms}" in the storage's metadata
/// partition (under a GUID v7), and then lists that partition's claims. It holds the lock when it sees no other writer's: any
/// writer that announces later sees this one's. When writers see each other, the one with the lowest claim stays announced
/// and looks again, the others withdraw theirs and announce anew after a moment. Time matters in one place: a claim expires,
/// so a writer that died does not keep the lock; a holder that works for long keeps its claim (<see cref="KeepAsync"/>).
/// </para>
/// </summary>
public sealed class BlobStorageMetadataLock<TKey> : IAsyncDisposable
	where TKey : notnull, IComparable<TKey>
{
	private readonly IBlobStorage<TKey> _storage;
	private readonly string _owner = Guid.NewGuid().ToString("N");
	private readonly TimeSpan _lease;
	// A claim that cannot be read is being written, or was cut short: it counts as another writer's for one lease from when it
	// was first seen, then it is deleted.
	private readonly Dictionary<TKey, long> _unreadableSince = new();
	private TKey _claim = default!;
	private bool _announced;
	private long _expires;

	internal BlobStorageMetadataLock(IBlobStorage<TKey> storage, TimeSpan lease)
	{
		_storage = storage;
		_lease = lease;
	}

	/// <summary>Whether the hold has not expired: a holder that stalled past it has lost the lock.</summary>
	public bool IsHeld => _announced && Now < _expires;

	long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

	// The owner as the log names it.
	string Owner => _owner[..8];

	// One look: true when the lock is this writer's.
	internal async ValueTask<bool> TakeAsync(CancellationToken cancellationToken)
	{
		if (_announced)
		{
			await KeepAsync(cancellationToken);
		}
		else
		{
			await AnnounceAsync(cancellationToken);
		}
		var (others, lowest) = await ReadOthersAsync(cancellationToken);
		var taken = others == 0;
		if (taken)
		{
			EmergencyLog.Default.Stage($"metadata lock {Owner}: held");
		}
		else if (lowest.CompareTo(_claim) < 0)
		{
			EmergencyLog.Default.Stage($"metadata lock {Owner}: {others} other writers, a lower claim goes first; withdrawn");
			await WithdrawAsync(cancellationToken);
		}
		else
		{
			EmergencyLog.Default.Stage($"metadata lock {Owner}: {others} other writers, this claim is the lowest; waiting");
		}
		return taken;
	}

	/// <summary>Keeps the hold for a holder that works for long: once less than half of it is left, a new claim replaces the old.</summary>
	public async ValueTask KeepAsync(CancellationToken cancellationToken = default)
	{
		if (IsHeld && _expires - Now < (long)_lease.TotalMilliseconds / 2)
		{
			var old = _claim;
			await AnnounceAsync(cancellationToken); // the new claim is there before the old one goes
			await _storage.DeleteBlobAsync(old, cancellationToken);
		}
	}

	/// <summary>Releases the lock: this writer's claim is deleted.</summary>
	public async ValueTask DisposeAsync()
	{
		if (_announced)
		{
			EmergencyLog.Default.Stage($"metadata lock {Owner}: released");
			await WithdrawAsync(CancellationToken.None);
		}
	}

	async ValueTask AnnounceAsync(CancellationToken cancellationToken)
	{
		var claim = (object)(SynqraGuids.SynqraMetadataPartitionId, Guid.CreateVersion7()) is TKey key
			? key
			: throw new NotSupportedException($"The metadata lock needs (GUID, GUID) keys; {_storage.GetType().Name} has {typeof(TKey).Name} keys.");
		var expires = Now + (long)_lease.TotalMilliseconds;
		await _storage.WriteBlobAsync(claim, System.Text.Encoding.ASCII.GetBytes(FormattableString.Invariant($"{_owner} {expires}")), cancellationToken);
		_claim = claim;
		_expires = expires;
		_announced = true;
		EmergencyLog.Default.Stage($"metadata lock {Owner}: announced");
	}

	async ValueTask WithdrawAsync(CancellationToken cancellationToken)
	{
		_announced = false;
		_expires = 0;
		await _storage.DeleteBlobAsync(_claim, cancellationToken);
	}

	// The other writers' claims that count, and the lowest of them. Expired ones are deleted on the way.
	async ValueTask<(int Others, TKey Lowest)> ReadOthersAsync(CancellationToken cancellationToken)
	{
		var claims = new List<TKey>();
		await foreach (var key in _storage.EnumerateKeysAsync(SynqraGuids.SynqraMetadataPartitionId, cancellationToken: cancellationToken))
		{
			if (key is ValueTuple<Guid, Guid> filed && filed.Item2.Version == 7 && !key.Equals(_claim))
			{
				claims.Add(key);
			}
		}
		var others = 0;
		var lowest = _claim;
		foreach (var key in claims)
		{
			var record = await _storage.FindBlobAsync(key, cancellationToken);
			if (record is not null && await CountsAsync(key, record, cancellationToken))
			{
				lowest = others == 0 || key.CompareTo(lowest) < 0 ? key : lowest;
				others++;
			}
		}
		return (others, lowest);
	}

	// Whether a claim is another writer's and has not expired. One that has is deleted; so is one that stays unreadable for a lease.
	async ValueTask<bool> CountsAsync(TKey key, byte[] record, CancellationToken cancellationToken)
	{
		var counts = false;
		var now = Now;
		var text = System.Text.Encoding.ASCII.GetString(record);
		if (text.Split(' ') is [var owner, var expires] && long.TryParse(expires, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var at))
		{
			if (owner == _owner)
			{
				counts = false; // an earlier claim of this writer, on its way out
			}
			else if (at > now)
			{
				counts = true;
			}
			else
			{
				EmergencyLog.Default.LogWarning($"{_storage.GetType().Name}: the metadata lock claim of a writer that is gone has expired; it is deleted.");
				await _storage.DeleteBlobAsync(key, cancellationToken);
			}
		}
		else
		{
			if (!_unreadableSince.TryGetValue(key, out var since))
			{
				since = now;
				_unreadableSince[key] = since;
			}
			if (now - since < (long)_lease.TotalMilliseconds)
			{
				counts = true;
			}
			else
			{
				EmergencyLog.Default.LogWarning($"{_storage.GetType().Name}: a metadata lock claim stayed unreadable for a whole lease (a write cut short); it is deleted.");
				await _storage.DeleteBlobAsync(key, cancellationToken);
			}
		}
		return counts;
	}
}
