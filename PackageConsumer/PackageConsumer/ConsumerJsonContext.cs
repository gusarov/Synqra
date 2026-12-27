using System.Text.Json;
using System.Text.Json.Serialization;
using Synqra;

namespace PackageConsumer;

// The event log writes JSON Lines: events and commands carry the note, so the context knows them all.
[JsonSourceGenerationOptions(
	  AllowTrailingCommas = true
	, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase
	, PropertyNameCaseInsensitive = true
	, Converters = [
		typeof(ObjectConverter),
	]
)]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Event))]
[JsonSerializable(typeof(CommandCreatedEvent))]
[JsonSerializable(typeof(ComponentAddedEvent))]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(AddComponentCommand))]
[JsonSerializable(typeof(ConsumerNote))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(object))]
public partial class ConsumerJsonContext : JsonSerializerContext
{
}
