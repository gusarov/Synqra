using System.Web;
using Synqra;

namespace Contoso.Wasm;

/// <summary>
/// The stream a page load replicates, named by its URL (<c>?stream=</c>) and fixed for the whole load. Its events live in a log of
/// its own, as Quotaly pins its browser log to the signed-in stream: a browser log serves one stream (an SBX record does not keep
/// its stream). Without a stream the page replicates nothing.
/// </summary>
public sealed class SeedingStream
{
	readonly Uri _page;

	public SeedingStream(string pageUrl)
	{
		_page = new Uri(pageUrl);
		var query = HttpUtility.ParseQueryString(_page.Query);
		StreamId = Guid.TryParse(query["stream"], out var stream) ? stream : default;
		Build = int.TryParse(query["build"], out var build) ? build : 2;
		TracesStages = query["trace"] == "1";
		KeepsState = query["keep"] == "1";
		CompactAfter = int.TryParse(query["compact"], out var compact) ? compact : 0;
	}

	/// <summary>
	/// The build this load plays (<c>?build=</c>): 1 is the build before the last model change, with FooContosoEvent at its
	/// earlier schema; anything else is this build. No page writes a FooContosoEvent, so the two builds read each other's
	/// records and differ only in their schemas, as a deploy with a model change does.
	/// </summary>
	public int Build { get; }

	/// <summary>Whether this load traces the stages of its start (<c>?trace=1</c>), for a test that reads the sequence.</summary>
	public bool TracesStages { get; }

	/// <summary>Whether this load keeps its replication state between loads (<c>?keep=1</c>), as Quotaly's browser does.</summary>
	public bool KeepsState { get; }

	/// <summary>The log's records past its snapshot that make this load compact it (<c>?compact=</c>); 0, the default, never does.</summary>
	public int CompactAfter { get; }

	public Guid StreamId { get; }

	public bool IsSelected => StreamId != default;

	/// <summary>The IndexedDB store of this load's log: one per stream.</summary>
	public string StoreName => IsSelected ? $"Events-{StreamId:N}" : "Event";

	/// <summary>Where this tab records a stream it created (sessionStorage) until that stream's own page load, in this tab, seeds it.</summary>
	public string CreationRecordKey => ComposeCreationRecordKey(StreamId);

	public string ComposeCreationRecordKey(Guid stream) => $"synqra-contoso-created-{stream:N}";

	/// <summary>The replication client's config: the page's own origin, scoped by the server to this stream. A cold load asks for the stream's state (a snapshot).</summary>
	public EventReplicationConfig CreateReplicationConfig()
	{
		var scheme = _page.Scheme == "https" ? "wss" : "ws";
		var port = _page.IsDefaultPort ? "" : $":{_page.Port}";
		return new EventReplicationConfig
		{
			Endpoint = $"{scheme}://{_page.Host}{port}/api/synqra/ws?stream={StreamId:D}",
			HelloKind = ReplicationHelloKind.UserDefaultMainStream,
			InitialSubscribeStreamId = StreamId, // the stream it serves: a cold load asks for its state rather than its history
			CompactAfter = CompactAfter,
		};
	}
}
