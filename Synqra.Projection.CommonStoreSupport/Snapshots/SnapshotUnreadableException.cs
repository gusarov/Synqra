namespace Synqra;

/// <summary>
/// A stream snapshot in the log could not be read, or holds a record the projection cannot take: the load stops instead of going on
/// without that state. Not an <see cref="InvalidOperationException"/>, which a catch-up steps over.
/// </summary>
public sealed class SnapshotUnreadableException : Exception
{
	public SnapshotUnreadableException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}
