namespace Synqra;

/// <summary>How far an append got. The log sets <see cref="IsStored"/> once the store holds the events, before any listener is told.</summary>
class AppendProgress
{
	public bool IsStored { get; set; }
}
