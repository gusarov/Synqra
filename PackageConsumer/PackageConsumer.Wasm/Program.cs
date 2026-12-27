using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using PackageConsumer;
using Synqra;
using Synqra.AppendStorage.BlobStorage.IndexedDb;
using Synqra.BinarySerializer;
using Synqra.Projection.InMemory;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.Services.AddEventStorageBlobIndexedDb(builder.Configuration, "package-consumer");
builder.Services.AddClientEventLog();
builder.Services.AddSbxSerializer(ser =>
{
	ser.Map(100, typeof(ConsumerNote));
});
builder.Services.AddTypeMetadataProvider([
	typeof(ConsumerNote),
]);
builder.Services.AddInMemorySynqraStore();
await builder.Build().RunAsync();
