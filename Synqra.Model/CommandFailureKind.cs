namespace Synqra;

public enum CommandFailureKind
{
	/// <summary>
	/// The command was refused or its handler threw before any of its events was applied: the store's model is as it was. A
	/// generated setter has set its own field before it submitted; that field keeps the value.
	/// </summary>
	NotApplied = 1,

	/// <summary>
	/// The model shows the edit, or a part of it, and the log does not hold it: it lasts until the model is built from the log
	/// again (a reload). Nothing is rolled back.
	/// </summary>
	AppliedNotStored,
}
