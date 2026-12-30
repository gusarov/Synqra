using System.Reflection;

namespace Synqra.Replication.AspNetCore;

/// <summary>
/// Tunes the replication endpoint (<see cref="SynqraReplicationEndpointExtensions.MapSynqraReplicationEndpoint"/>):
/// <c>services.Configure&lt;SynqraReplicationEndpointOptions&gt;(...)</c>.
/// </summary>
public sealed class SynqraReplicationEndpointOptions
{
	/// <summary>
	/// How long a connecting client's backlog read may yield nothing before the endpoint aborts the connection with a logged
	/// error, so the client reconnects instead of waiting on a silent socket (a hung Mongo getMore held one open with no
	/// <see cref="CaughtUp"/> ever sent). Every item read resets it, one the client's cursor skips too; the time a frame takes to
	/// reach a slow client does not count. Shorter than the client's <see cref="EventReplicationConfig.CatchUpTimeout"/> (20 s), so
	/// the side with the server's logs reports a hung read first. Zero or less turns it off.
	/// </summary>
	public TimeSpan BacklogReadTimeout { get; set; } = TimeSpan.FromSeconds(15);

	/// <summary>Whether a connection scoped to a stream is closed (policy violation) when its HELLO names a stream it may not read, before any of its events is read. Off, it is left subscribed to nothing and its events are stored under the stream it is scoped to.</summary>
	public bool RefuseUngrantedHelloStream { get; set; } = true;

	/// <summary>
	/// The build this master names in its HELLO reply to a client that asks (docs/replication-version.md): a client on another
	/// build is asked to reload. Defaults to the entry assembly's informational version; null or empty names none.
	/// </summary>
	public string? Build { get; set; } = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
}
