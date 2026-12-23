using System.Text.Json.Serialization;

namespace Synqra;

/// <summary>
/// The replication state as <see cref="BlobReplicationStateStore"/> keeps it: UTF-8 JSON, source-generated for AOT.
/// A field this build does not know is skipped and one it misses keeps its default, so builds either side of a new field read each other.
/// </summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(EventReplicationState))]
internal partial class EventReplicationStateJsonContext : JsonSerializerContext
{
}
