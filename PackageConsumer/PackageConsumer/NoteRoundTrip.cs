using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synqra;
using Synqra.AppendStorage.JsonLines;
using Synqra.BinarySerializer;
using Synqra.Projection.InMemory;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace PackageConsumer;

/// <summary>Writes a note through a store over an on-disk event log, then reads it back in a host that starts cold.</summary>
public sealed class NoteRoundTrip
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "PackageConsumer", Guid.NewGuid().ToString("N"));
	readonly Guid _stream = Guid.NewGuid();

	public async Task RunAsync()
	{
		Directory.CreateDirectory(_folder);
		CheckSbxRoundTrip();
		var id = await WriteNoteAsync();
		var read = await ReadNoteAsync(id);
		Expect(read.Title == "packed" && read.Count == 42, $"read back {read.Title}/{read.Count}, wrote packed/42");
		Console.WriteLine($"OK: note {id} survived a restart ({read.Title}, {read.Count})");
		Directory.Delete(_folder, true); // kept when the run fails, to look at the log it wrote
	}

	void CheckSbxRoundTrip()
	{
		using var host = BuildHost();
		var serializer = host.Services.GetRequiredService<ISbxSerializerFactory>().CreateSerializer();
		var buffer = new byte[1024];
		var pos = 0;
		serializer.Serialize(buffer, ref pos, new ConsumerNote { Title = "sbx", Count = 7 });
		var readPos = 0;
		var copy = serializer.Deserialize<ConsumerNote>(buffer.AsSpan(0, pos), ref readPos);
		Expect(copy.Title == "sbx" && copy.Count == 7 && readPos == pos, $"SBX read back {copy.Title}/{copy.Count} at {readPos} of {pos}");
	}

	async Task<Guid> WriteNoteAsync()
	{
		using var host = BuildHost();
		var store = await OpenStoreAsync(host);
		var note = store.TypeMetadataProvider.GetTypeMetadata(typeof(ConsumerNote));
		var id = store.IdProvider.CreateComponentId();
		await store.SubmitCommandAsync(new AddComponentCommand
		{
			TargetTypeId = note.TypeId,
			CollectionId = note.CollectionId,
			TargetId = id,
			ComponentTypeId = note.TypeId,
			ComponentId = id,
			Data = new ConsumerNote { Title = "packed", Count = 42 },
		});
		return id;
	}

	async Task<ConsumerNote> ReadNoteAsync(Guid id)
	{
		using var host = BuildHost();
		var store = await OpenStoreAsync(host);
		var notes = store.GetCollection<ConsumerNote>().ToList();
		Expect(notes.Count == 1, $"the restarted store holds {notes.Count} notes, expected 1");
		Expect(store.GetId(notes[0]) == id, $"the note read back has id {store.GetId(notes[0])}, expected {id}");
		return notes[0];
	}

	async Task<IObjectStore> OpenStoreAsync(IHost host)
	{
		return (IObjectStore)await host.Services.GetRequiredService<IProjectionProvider>().GetAsync(_stream);
	}

	IHost BuildHost()
	{
		var builder = Host.CreateApplicationBuilder();
		builder.Configuration["Storage:JsonLinesStorage:FileName"] = Path.Combine(_folder, "[TypeName].jsonl");
		builder.AddAppendStorageJsonLines<Event>("", e => (e.StreamId, e.SequenceId));
		builder.Services.AddClientEventLog();
		builder.Services.AddSbxSerializer(ser =>
		{
			ser.Map(100, typeof(ConsumerNote));
		});
		builder.Services.AddTypeMetadataProvider([
			typeof(ConsumerNote),
		]);
		builder.Services.AddSingleton<JsonSerializerContext>(ConsumerJsonContext.Default);
		builder.Services.AddSingleton(new JsonSerializerOptions(ConsumerJsonContext.Default.Options)
		{
			TypeInfoResolver = JsonTypeInfoResolver.Combine(new SynqraJsonTypeInfoResolver(), ConsumerJsonContext.Default),
		});
		builder.Services.AddInMemorySynqraStore();
		return builder.Build();
	}

	void Expect(bool condition, string failure)
	{
		if (!condition)
		{
			throw new InvalidOperationException(failure);
		}
	}
}
