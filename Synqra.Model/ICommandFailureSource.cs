namespace Synqra;

/// <summary>
/// A store that tells of a submitted command it did not keep: the command's events are in no log. An app gets it with
/// <c>store as ICommandFailureSource</c>; a store that does not implement it tells nothing.
/// </summary>
public interface ICommandFailureSource
{
	/// <summary>
	/// Raised once per failed command, before the submit's own task fails, on the thread the submit failed on. The synchronous
	/// write path (generated setters, collection Add, links) cannot wait in a browser: there this is the only word of the failure.
	/// A listener runs while the failed submit may still hold the store's write gate (a command submitted from inside another): it
	/// must not wait for another submit to the same store.
	/// </summary>
	event Action<CommandFailure>? CommandFailed;
}
