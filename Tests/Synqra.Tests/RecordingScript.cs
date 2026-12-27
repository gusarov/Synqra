using Microsoft.JSInterop;

namespace Synqra.Tests;

/// <summary>A stand-in for the page's IndexedDB script: every call is recorded; "initialize" fails while <see cref="FailuresLeft"/> lasts.</summary>
sealed class RecordingScript : IJSObjectReference
{
	readonly List<string> _calls = [];

	public int FailuresLeft { get; set; }

	public IReadOnlyList<string> Calls
	{
		get
		{
			lock (_calls)
			{
				return [.. _calls];
			}
		}
	}

	public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

	public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
	{
		bool fails;
		lock (_calls)
		{
			_calls.Add(identifier);
			fails = identifier == "initialize" && FailuresLeft-- > 0;
		}
		return fails
			? ValueTask.FromException<TValue>(new InvalidOperationException("the database was not to be had within 30000 ms"))
			: ValueTask.FromResult(default(TValue)!);
	}

	public ValueTask DisposeAsync() => default;
}

/// <summary>Hands out the one script, whatever is imported.</summary>
sealed class ScriptRuntime(RecordingScript script) : IJSRuntime
{
	public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult((TValue)(object)script);

	public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult((TValue)(object)script);
}
