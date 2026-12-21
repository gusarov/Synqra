using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Synqra;

namespace Contoso.Wasm;

/// <summary>
/// The page's replication state between loads, in localStorage, one entry per stream, as Quotaly keeps it: a reload asks the master
/// for what came after its watermark instead of everything after its snapshot. Only a load that asks for it (<c>?keep=1</c>).
/// </summary>
public sealed class LocalStorageReplicationStateStore(IJSRuntime js) : IEventReplicationStateStore
{
	public async Task<EventReplicationState?> LoadAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		EventReplicationState? state = null;
		var stored = await js.InvokeAsync<string?>("localStorage.getItem", cancellationToken, ComposeKey(streamId));
		if (stored is not null)
		{
			var parts = stored.Split(':');
			if (parts.Length is 3 or 4 && Guid.TryParse(parts[0], out var node) && Guid.TryParse(parts[1], out var sent) && Guid.TryParse(parts[2], out var watermark))
			{
				// a fourth id is where the acknowledged event sits in the log; without it the log is walked once
				state = new EventReplicationState { MyNodeId = node, LastEventIdFromMe = sent, ServerWatermark = watermark, LastSequenceFromMe = parts.Length == 4 && Guid.TryParse(parts[3], out var at) ? at : default, };
			}
			else
			{
				EmergencyLog.Default.LogWarning($"Replication state for stream {streamId} is unreadable ({stored}); starting from the log."); // tolerable: it only costs a resend
			}
		}
		return state;
	}

	public async Task SaveAsync(Guid streamId, EventReplicationState state, CancellationToken cancellationToken = default)
	{
		await js.InvokeVoidAsync("localStorage.setItem", cancellationToken, ComposeKey(streamId), $"{state.MyNodeId:N}:{state.LastEventIdFromMe:N}:{state.ServerWatermark:N}:{state.LastSequenceFromMe:N}");
	}

	string ComposeKey(Guid streamId) => $"synqra-contoso-replication-{streamId:N}";
}
