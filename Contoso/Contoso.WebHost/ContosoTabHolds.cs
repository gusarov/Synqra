using System.Collections.Concurrent;

namespace Contoso.WebHost;

/// <summary>
/// A browser test stops a tab at a known point: the tab asks to be held (a synchronous request, so nothing else runs in it), the
/// test learns it is held, does what has to happen meanwhile in another tab, and lets it go. One hold per stream.
/// </summary>
public sealed class ContosoTabHolds
{
	readonly ConcurrentDictionary<Guid, Hold> _holds = new();

	/// <summary>The tab's request: answered once the test lets the tab go.</summary>
	public Task HoldAsync(Guid stream)
	{
		var hold = FindHold(stream);
		hold.Arrived.TrySetResult();
		return hold.Released.Task;
	}

	/// <summary>Completes once the tab is held.</summary>
	public Task WaitUntilHeldAsync(Guid stream) => FindHold(stream).Arrived.Task;

	public void Release(Guid stream) => FindHold(stream).Released.TrySetResult();

	Hold FindHold(Guid stream) => _holds.GetOrAdd(stream, _ => new Hold());

	sealed class Hold
	{
		public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}
}
