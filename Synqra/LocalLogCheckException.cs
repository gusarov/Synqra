namespace Synqra;

/// <summary>The local log could not be read where it had to be, at start or before a clear: a record, the saved state or the storage itself failed. The log is kept as it is; the inner exception says what failed.</summary>
internal sealed class LocalLogCheckException(string message, Exception inner) : InvalidOperationException(message, inner);
