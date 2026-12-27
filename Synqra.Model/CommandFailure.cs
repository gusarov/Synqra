namespace Synqra;

/// <summary>A submitted command whose events are in no log.</summary>
public sealed class CommandFailure
{
	public CommandFailure(ISynqraCommand command, Exception exception, CommandFailureKind kind)
	{
		Command = command;
		Exception = exception;
		Kind = kind;
	}

	/// <summary>The command object the caller submitted.</summary>
	public ISynqraCommand Command { get; }

	/// <summary>What was thrown, itself: not a copy of its text.</summary>
	public Exception Exception { get; }

	public CommandFailureKind Kind { get; }
}
