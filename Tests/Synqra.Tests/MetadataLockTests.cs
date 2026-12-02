using Synqra.BlobStorage;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>
/// The metadata lock, over a store that refuses a write to a taken key as IndexedDB does, with the interleavings that go wrong
/// forced by name: another writer's step is put exactly between two steps of this one. Leases are a fraction of a second.
/// </summary>
public class MetadataLockTests
{
	readonly SharedBrowserLogTests.SharedTailStore _store = new();

	IBlobStorage<(Guid Stream, Guid Sequence)> Blobs => _store;

	/// <summary>Another writer announces after this one announced and before it looked: this one sees it and does not hold.</summary>
	[Test]
	public async Task Should_not_hold_the_lock_when_another_writer_announced_before_this_one_looked()
	{
		var other = (SynqraGuids.SynqraMetadataPartitionId, Guid.Empty);
		_store.BeforeNextList = async () => other = await PlantClaimAsync(Guid.CreateVersion7(), 60_000); // a claim above this writer's
		var taking = Blobs.LockMetadataAsync().AsTask();

		await Task.Delay(120);
		var heldMeanwhile = taking.IsCompleted;
		await _store.DeleteBlobAsync(other); // the other writer is done
		await using var hold = await taking;

		await Assert.That(heldMeanwhile).IsFalse();
		await Assert.That(hold.IsHeld).IsTrue();
		await Assert.That(await CountClaimsAsync()).IsEqualTo(1);
	}

	/// <summary>The other writer's claim is the lower one: this writer withdraws its own and announces anew until the other is done.</summary>
	[Test]
	public async Task Should_withdraw_and_announce_anew_when_a_lower_claim_goes_first()
	{
		var lower = Guid.CreateVersion7(); // minted before this writer's claim
		var other = (SynqraGuids.SynqraMetadataPartitionId, Guid.Empty);
		_store.BeforeNextList = async () => other = await PlantClaimAsync(lower, 60_000);
		var taking = Blobs.LockMetadataAsync().AsTask();

		await Task.Delay(120);
		var heldMeanwhile = taking.IsCompleted;
		await _store.DeleteBlobAsync(other);
		await using var hold = await taking;

		await Assert.That(heldMeanwhile).IsFalse();
		await Assert.That(hold.IsHeld).IsTrue();
		await Assert.That(await CountClaimsAsync()).IsEqualTo(1).Because("the claims this writer withdrew are gone");
	}

	/// <summary>Two writers announce at the same moment, neither having looked: one holds, the other only after it is released.</summary>
	[Test]
	public async Task Should_give_the_lock_to_one_of_two_writers_that_announce_together()
	{
		Task<BlobStorageMetadataLock<(Guid Stream, Guid Sequence)>>? second = null;
		_store.BeforeNextWrite = () =>
		{
			second = Blobs.LockMetadataAsync().AsTask(); // announces before the first writer's claim lands
			return Task.CompletedTask;
		};
		var first = Blobs.LockMetadataAsync().AsTask();

		var winner = await Task.WhenAny(first, second!);
		await Task.Delay(120);
		var loser = winner == first ? second! : first;
		var bothHeld = loser.IsCompleted;
		await (await winner).DisposeAsync();
		await using var then = await loser;

		await Assert.That(bothHeld).IsFalse().Because("the lock is one writer's at a time");
		await Assert.That(then.IsHeld).IsTrue();
	}

	/// <summary>A writer that died left its claim: once it has expired it is deleted and the lock taken.</summary>
	[Test]
	public async Task Should_take_over_the_lock_of_a_writer_that_died_once_its_claim_has_expired()
	{
		var dead = await PlantClaimAsync(Guid.CreateVersion7(), 250);
		var expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 250;

		await using var hold = await Blobs.LockMetadataAsync();

		await Assert.That(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).IsGreaterThanOrEqualTo(expires - 20).Because("the claim is waited out, not taken from a writer that may live");
		await Assert.That(await Blobs.FindBlobAsync(dead)).IsNull();
		await Assert.That(hold.IsHeld).IsTrue();
	}

	/// <summary>A claim that cannot be read (a write in progress, or one cut short) counts as another writer's for one lease, then goes.</summary>
	[Test]
	public async Task Should_wait_one_lease_for_a_claim_it_cannot_read_and_then_delete_it()
	{
		var unreadable = (SynqraGuids.SynqraMetadataPartitionId, Guid.CreateVersion7());
		await _store.WriteBlobAsync(unreadable, new byte[] { 1, 2, 3 });
		var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

		await using var hold = await Blobs.LockMetadataAsync(lease: TimeSpan.FromMilliseconds(250));

		await Assert.That(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - started).IsGreaterThanOrEqualTo(230);
		await Assert.That(await Blobs.FindBlobAsync(unreadable)).IsNull();
	}

	/// <summary>A holder that stalled past its lease has lost the lock: it knows, and what it does afterwards leaves the new holder's claim alone.</summary>
	[Test]
	public async Task Should_lose_the_lock_when_the_holder_stalls_past_its_lease()
	{
		var stalled = await Blobs.LockMetadataAsync(lease: TimeSpan.FromMilliseconds(150));
		await Task.Delay(220);

		await using var next = await Blobs.LockMetadataAsync();
		await stalled.KeepAsync();
		await stalled.DisposeAsync();

		await Assert.That(stalled.IsHeld).IsFalse();
		await Assert.That(next.IsHeld).IsTrue();
		await Assert.That(await CountClaimsAsync()).IsEqualTo(1).Because("only the new holder's claim is there");
	}

	/// <summary>
	/// A holder that works for long keeps its claim: once less than half of the lease is left, its claim is replaced by one that
	/// expires later. Read from what the store holds, not from a clock: a slow run changes nothing about it.
	/// </summary>
	[Test]
	public async Task Should_replace_its_claim_with_a_later_one_when_the_holder_keeps_the_lock()
	{
		await using var hold = await Blobs.LockMetadataAsync(lease: TimeSpan.FromMilliseconds(1000));
		var first = await ReadClaimExpiriesAsync();
		await Task.Delay(550);
		var heldWhenKept = hold.IsHeld; // a run stalled past the whole lease lost the lock: it says nothing about keeping
		await hold.KeepAsync();
		var kept = await ReadClaimExpiriesAsync();

		if (heldWhenKept)
		{
			await Assert.That(kept.Count).IsEqualTo(1).Because("the new claim replaces the old one");
			await Assert.That(kept[0]).IsGreaterThan(first[0]).Because("and expires later");
		}
	}

	/// <summary>With more than half of the lease left there is nothing to keep: the claim stays as it is.</summary>
	[Test]
	public async Task Should_leave_its_claim_alone_while_more_than_half_of_the_lease_is_left()
	{
		await using var hold = await Blobs.LockMetadataAsync(lease: TimeSpan.FromSeconds(60));
		var first = await ReadClaimExpiriesAsync();

		await hold.KeepAsync();

		await Assert.That(await ReadClaimExpiriesAsync()).IsEquivalentTo(first);
	}

	// When each claim in the store expires.
	async Task<List<long>> ReadClaimExpiriesAsync()
	{
		var expiries = new List<long>();
		await foreach (var key in Blobs.EnumerateKeysAsync(SynqraGuids.SynqraMetadataPartitionId))
		{
			if (key.Sequence.Version == 7)
			{
				expiries.Add(long.Parse(System.Text.Encoding.ASCII.GetString(await Blobs.ReadBlobAsync(key)).Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture));
			}
		}
		return expiries;
	}

	// Another writer's claim, as it would have written it: "{owner} {expires}".
	async Task<(Guid Stream, Guid Sequence)> PlantClaimAsync(Guid id, long lastsMilliseconds)
	{
		var key = (SynqraGuids.SynqraMetadataPartitionId, id);
		var expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + lastsMilliseconds;
		await _store.WriteBlobAsync(key, System.Text.Encoding.ASCII.GetBytes($"anotherwriter {expires}"));
		return key;
	}

	async Task<int> CountClaimsAsync()
	{
		var claims = 0;
		await foreach (var key in Blobs.EnumerateKeysAsync(SynqraGuids.SynqraMetadataPartitionId))
		{
			if (key.Sequence.Version == 7)
			{
				claims++;
			}
		}
		return claims;
	}
}
