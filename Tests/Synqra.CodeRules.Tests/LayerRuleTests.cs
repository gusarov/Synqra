using System.Reflection;

namespace Synqra.CodeRules.Tests;

// Owner rule (AGENTS.md "Code rules as tests"): the core and abstraction layers are puristic, generic types or ref structs;
// no serializer is assumed (not JSON, not SBX), no browser or JS interop, no storage driver.
public class LayerRuleTests
{
	readonly string[] _layers =
	[
		"Synqra",
		"Synqra.Model",
		"Synqra.Abstractions",
		"Synqra.AppendStorage.Abstractions",
		"Synqra.BlobStorage.Abstractions",
		"Synqra.Projection.Abstractions",
	];

	// SBX's own contract: it is the serializer the layers must not assume, not a layer.
	readonly string[] _serializerContracts = ["Synqra.BinarySerializer.Abstractions"];

	// Assembly name (or its prefix up to a dot) a layer must not reference, and why.
	readonly Dictionary<string, string> _forbiddenAssemblies = new()
	{
		["System.Text.Json"] = "a serializer (JSON)",
		["Newtonsoft.Json"] = "a serializer (JSON)",
		["System.Runtime.Serialization.Json"] = "a serializer (JSON)",
		["System.Runtime.Serialization.Xml"] = "a serializer (XML)",
		["System.Xml.XmlSerializer"] = "a serializer (XML)",
		["System.Private.DataContractSerialization"] = "a serializer (DataContract)",
		["Synqra.BinarySerializer"] = "a serializer (SBX)",
		["MessagePack"] = "a serializer (MessagePack)",
		["MemoryPack"] = "a serializer (MemoryPack)",
		["protobuf-net"] = "a serializer (protobuf)",
		["Google.Protobuf"] = "a serializer (protobuf)",
		["MongoDB"] = "a storage driver (MongoDB, BSON)",
		["Microsoft.Data.Sqlite"] = "a storage driver (SQLite)",
		["SQLitePCLRaw"] = "a storage driver (SQLite)",
		["Microsoft.EntityFrameworkCore"] = "a storage driver (EF Core)",
		["Microsoft.JSInterop"] = "browser or JS interop",
		["System.Runtime.InteropServices.JavaScript"] = "browser or JS interop",
		["Microsoft.AspNetCore.Components"] = "browser or JS interop (Blazor)",
	};

	// A Synqra adapter project ending like this is a storage driver or a browser host.
	readonly string[] _adapterSuffixes = [".MongoDb", ".Sqlite", ".File", ".IndexedDb", ".JsonLines", ".InMemory", ".BlobStorage"];

	// References that broke the rule before it was a test, as "layer -> assembly". Only shrinks.
	readonly HashSet<string> _existingReferences =
	[
		"Synqra -> Synqra.BinarySerializer",
		"Synqra -> Synqra.BinarySerializer.Abstractions",
		"Synqra -> System.Text.Json",
		"Synqra.Model -> Synqra.BinarySerializer.Abstractions",
		"Synqra.Model -> System.Text.Json",
	];

	// Public types whose signatures broke the rule before it was a test, as "type -> assembly". Only shrinks.
	readonly HashSet<string> _existingSignatures =
	[
		"Synqra.AppJsonContext -> System.Text.Json",
		"Synqra.BindableModelConverter -> System.Text.Json",
		"Synqra.ObjectConverter -> System.Text.Json",
		"Synqra.SynqraJsonTypeInfoResolver -> System.Text.Json",
		"Synqra.Command -> Synqra.BinarySerializer.Abstractions",
		"Synqra.Event -> Synqra.BinarySerializer.Abstractions",
		"Synqra.EventReplicationState -> Synqra.BinarySerializer.Abstractions",
		"Synqra.IBindableModel -> Synqra.BinarySerializer.Abstractions",
		"Synqra.IModelBinder -> Synqra.BinarySerializer.Abstractions",
		"Synqra.IModelBinder`1 -> Synqra.BinarySerializer.Abstractions",
		"Synqra.Link -> Synqra.BinarySerializer.Abstractions",
		"Synqra.SnapshotType -> Synqra.BinarySerializer.Abstractions",
		"Synqra.TransportOperation -> Synqra.BinarySerializer.Abstractions",
		"Synqra.EventReplicationService -> System.Text.Json",
		"Synqra.EventReplicationService -> Synqra.BinarySerializer.Abstractions",
		"Synqra.JsonNetworkSerializationService -> System.Text.Json",
		"Synqra.SbxNetworkSerializationService -> Synqra.BinarySerializer.Abstractions",
	];

	string RepositoryRoot => typeof(LayerRuleTests).Assembly
		.GetCustomAttributes<AssemblyMetadataAttribute>()
		.Single(attribute => attribute.Key == "RepositoryRoot")
		.Value!
		;

	[Test]
	public async Task EveryAbstractionsProjectIsALayer()
	{
		var missing = Directory.EnumerateFiles(RepositoryRoot, "*.Abstractions.csproj", SearchOption.AllDirectories)
			.Select(Path.GetFileNameWithoutExtension)
			.Where(name => !_layers.Contains(name) && !_serializerContracts.Contains(name))
			.Select(name => $"{name} is an abstraction layer: add it to {nameof(LayerRuleTests)}._layers and as a ProjectReference of Synqra.CodeRules.Tests.")
			.ToList()
			;
		await Assert.That(missing).IsEmpty().Because(Environment.NewLine + string.Join(Environment.NewLine, missing));
	}

	[Test]
	public async Task LayersReferenceNoSerializerBrowserOrStorageDriver()
	{
		var found = _layers
			.SelectMany(layer => System.Reflection.Assembly.Load(layer)
				.GetReferencedAssemblies()
				.Where(reference => DescribeForbidden(reference.Name!) is not null)
				.Select(reference => $"{layer} -> {reference.Name}"))
			.Distinct()
			.ToList()
			;
		var problems = found
			.Where(entry => !_existingReferences.Contains(entry))
			.Select(entry => $"{entry}: {DescribeForbidden(entry.Split(" -> ")[1])}. Fix: move the code that needs it to an adapter project; the layer keeps a generic type or interface.")
			.Concat(DescribeStaleEntries(found, _existingReferences, nameof(_existingReferences)))
			.ToList()
			;
		Console.WriteLine($"{found.Count} forbidden references from {_layers.Length} layers, {_existingReferences.Count} listed.");
		await Assert.That(problems).IsEmpty().Because(Environment.NewLine + string.Join(Environment.NewLine, problems));
	}

	[Test]
	public async Task LayersExposeNoSerializerBrowserOrStorageTypes()
	{
		var leaks = _layers
			.SelectMany(layer => System.Reflection.Assembly.Load(layer).GetExportedTypes())
			.SelectMany(DescribeSignatureLeaks)
			.Distinct()
			.ToList()
			;
		var found = leaks
			.Select(leak => $"{leak.Type} -> {leak.Assembly}")
			.Distinct()
			.ToList()
			;
		var problems = leaks
			.Where(leak => !_existingSignatures.Contains($"{leak.Type} -> {leak.Assembly}"))
			.Select(leak => $"{leak.Member} -> {leak.Assembly}: {DescribeForbidden(leak.Assembly)} in a public signature. Fix: expose a generic type, bytes or an interface the layer owns.")
			.Concat(DescribeStaleEntries(found, _existingSignatures, nameof(_existingSignatures)))
			.ToList()
			;
		Console.WriteLine($"{leaks.Count} public members of {found.Count} types expose a forbidden assembly, {_existingSignatures.Count} types listed.");
		await Assert.That(problems).IsEmpty().Because(Environment.NewLine + string.Join(Environment.NewLine, problems));
	}

	string? DescribeForbidden(string assembly)
	{
		var known = _forbiddenAssemblies
			.Where(pair => assembly == pair.Key || assembly.StartsWith(pair.Key + ".", StringComparison.Ordinal))
			.Select(pair => pair.Value)
			.FirstOrDefault()
			;
		var adapter = assembly.StartsWith("Synqra.", StringComparison.Ordinal)
			&& _adapterSuffixes.Any(suffix => assembly.EndsWith(suffix, StringComparison.Ordinal))
			? "a storage driver (Synqra adapter)"
			: null;
		return known ?? adapter;
	}

	IEnumerable<(string Type, string Member, string Assembly)> DescribeSignatureLeaks(Type type)
	{
		var visible = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
		// An override repeats its base's signature: the type that declares it first reports the leak.
		var members = type.GetMembers(visible).Where(member => IsVisibleOutside(member) && !IsOverride(member) && !IsAccessor(member));
		var own = new[] { type.BaseType }
			.Concat(type.GetInterfaces())
			.OfType<Type>()
			.Select(used => (Member: type.FullName!, Used: used))
			;
		return own
			.Concat(members.SelectMany(member => ListSignatureTypes(member).Select(used => (Member: $"{type.FullName}.{member.Name}", Used: used))))
			.SelectMany(pair => ExpandType(pair.Used).Select(used => (pair.Member, Assembly: used.Assembly.GetName().Name!)))
			.Where(pair => DescribeForbidden(pair.Assembly) is not null)
			.Select(pair => (type.FullName!, pair.Member, pair.Assembly))
			;
	}

	// Property and event accessors are checked through their property or event; operators stay.
	bool IsAccessor(MemberInfo member)
		=> member is MethodInfo method && method.IsSpecialName && !method.Name.StartsWith("op_", StringComparison.Ordinal);

	bool IsOverride(MemberInfo member)
		=> member is MethodInfo method && method.GetBaseDefinition().DeclaringType != method.DeclaringType;

	bool IsVisibleOutside(MemberInfo member)
		=> member switch
		{
			MethodBase method => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly,
			FieldInfo field => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly,
			PropertyInfo property => property.GetAccessors(true).Any(IsVisibleOutside),
			EventInfo @event => @event.AddMethod is { } add && (add.IsPublic || add.IsFamily || add.IsFamilyOrAssembly),
			_ => false,
		};

	IEnumerable<Type> ListSignatureTypes(MemberInfo member)
		=> member switch
		{
			MethodInfo method => method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType),
			ConstructorInfo constructor => constructor.GetParameters().Select(parameter => parameter.ParameterType),
			FieldInfo field => [field.FieldType],
			PropertyInfo property => property.GetIndexParameters().Select(parameter => parameter.ParameterType).Append(property.PropertyType),
			EventInfo @event => @event.EventHandlerType is { } handler ? [handler] : [],
			_ => [],
		};

	// A type and everything it is built from: element types and generic arguments.
	IEnumerable<Type> ExpandType(Type type)
		=> type.HasElementType
			? ExpandType(type.GetElementType()!)
			: type.IsGenericParameter
				? []
				: type.IsGenericType
					? type.GetGenericArguments().SelectMany(ExpandType).Prepend(type.GetGenericTypeDefinition())
					: [type];

	IEnumerable<string> DescribeStaleEntries(IReadOnlyList<string> found, HashSet<string> listed, string listName)
		=> listed
			.Where(entry => !found.Contains(entry))
			.Select(entry => $"{entry} no longer breaks the rule: remove it from {nameof(LayerRuleTests)}.{listName}.")
			;
}
