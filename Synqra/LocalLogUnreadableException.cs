namespace Synqra;

/// <summary>The local log holds a record that cannot be read. The log is kept as it is: nothing clears or steps over such a record.</summary>
internal sealed class LocalLogUnreadableException(string message, Exception inner) : InvalidOperationException(message, inner);
