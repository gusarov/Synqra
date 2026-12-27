namespace Synqra.AppendStorage;

/// <summary>
/// Another holder of a shared storage asks this one to let go so it can clear it (<see cref="ISharedAppendStorage.YieldRequested"/>).
/// A handler that does not decline lets go when its task ends.
/// </summary>
/// <param name="wasReset">Completes once this holder has the storage again: true when it was cleared meanwhile.</param>
public sealed class YieldRequest(Task<bool> wasReset)
{
	volatile bool _declined;

	/// <summary>Keeps the storage: this holder is busy, and the other one does not clear it.</summary>
	public void Decline() => _declined = true;

	/// <summary>Whether a handler declined.</summary>
	public bool IsDeclined => _declined;

	/// <summary>Completes once this holder has the storage again: true when it was cleared meanwhile, and then it refuses writes.</summary>
	public Task<bool> WasReset => wasReset;
}
