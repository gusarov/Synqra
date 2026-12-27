namespace Synqra.AppendStorage;

/// <summary>What <see cref="ISharedAppendStorage.ClearAloneAsync"/> did. No zero: an unset outcome is never read as cleared.</summary>
public enum ClearOutcome
{
	/// <summary>Cleared while no other holder had it; the refill ran before any had it again.</summary>
	Cleared = 1,
	/// <summary>Not cleared: another holder declined, or did not let go in time.</summary>
	Busy,
	/// <summary>Not cleared: the safety check, run while holding it alone, answered false.</summary>
	NotSafe,
}
