namespace Synqra;

/// <summary>
/// Log compaction on a client (plans/snapshot.md §6), in two halves: replication offers a cut (a snapshot of now at the log's tail,
/// with nothing of its own in flight before it), and the projection keeper drops the records before it once its projection has
/// folded past it, so no fold ever reads past a record that is gone.
/// </summary>
public interface IEventLogCompaction
{
	/// <summary>Whether the log can drop records at all (a client's IndexedDB log; never JSON-lines or a server's log).</summary>
	bool CanCompact { get; }

	/// <summary>Replication: the stream's records before <paramref name="sequence"/> (its snapshot record) may go.</summary>
	void OfferCut(Guid streamId, Guid sequence);

	/// <summary>A projection could not fold the snapshot at <paramref name="sequence"/>: the records before it stay, whether its cut was offered yet or not.</summary>
	void WithdrawCut(Guid streamId, Guid sequence);

	/// <summary>The keeper: drops the records before the offered cut once <paramref name="foldedTo"/> is at or past it; true when it did.</summary>
	Task<bool> CompactFoldedAsync(Guid streamId, Guid foldedTo, CancellationToken cancellationToken = default);
}
