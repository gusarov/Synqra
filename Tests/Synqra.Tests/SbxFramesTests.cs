using System.Diagnostics.CodeAnalysis;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>
/// The SBX data header. A stored record used to name no schema versions, and a reader read it at its own latest: Quotaly's
/// IconComponent gained two members (2026.500 → 2026.873) and every older record holding one ran past its end, which left the
/// owner's page on "Opening your things…" (2026-11-17). Now a record's first byte says how its schemas are told, and a record
/// this build cannot read fails by name, never skipped.
/// </summary>
public class SbxFramesTests
{
	const int MapId = 246;
	readonly Guid _stream = Guid.NewGuid();
	readonly SharedBrowserLogTests.SharedTailStore _store = new SharedBrowserLogTests.SharedTailStore();

	[Test]
	public async Task Should_read_a_record_the_previous_build_wrote_under_an_older_schema()
	{
		await Previous().AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "🔥" }));

		var icon = (TestEvolvedComponent)((ComponentAddedEvent)(await ReadAllAsync(Current())).Single()).Data!;

		await Assert.That(icon.Glyph).IsEqualTo("🔥");
		await Assert.That(icon.IconKey).IsNull();
		await Assert.That(icon.IconId).IsEqualTo(Guid.Empty);
	}

	[Test]
	public async Task Should_write_a_pointer_record_with_a_one_byte_header()
	{
		var first = IconAdded(new TestEvolvedComponent { Glyph = "a", IconKey = "build-agent", IconId = Guid.NewGuid() });
		await Current().AppendAsync(first);

		var stored = await _store.ReadBlobAsync((first.StreamId, first.SequenceId));
		var bare = Serializers(latest: true).CreateSerializer().SerializeFrame<Event>(first, new byte[1024]);

		await Assert.That(stored[0]).IsEqualTo((byte)2).Because("the first byte is the pointer itself: slot 1, as a zigzag varint");
		await Assert.That(stored.AsSpan(1).SequenceEqual(bare)).IsTrue().Because("after the header the record is plain SBX");
	}

	[Test]
	public async Task Should_keep_one_schema_record_per_build_and_one_more_per_model_change()
	{
		await Current().AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "a" }));
		await Current().AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "b" })); // another tab of the same build
		await Assert.That(_store.SchemaRecords).IsEqualTo(2).Because("one schema record, and the upgrade mark");

		await Previous().AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "c" })); // a tab on another build

		await Assert.That(_store.SchemaRecords).IsEqualTo(3).Because("a second schema record");
		await Assert.That((await _store.ReadBlobAsync(SchemaKey(1)))[0]).IsEqualTo((byte)7).Because("-4 as a zigzag varint: a schema record, the metadata record \".schemas/1\"");
		await Assert.That(_store.Count).IsEqualTo(3).Because("a schema record is not a log record");
		await Assert.That((await ReadAllAsync(Current())).Count).IsEqualTo(3).Because("and is never read as one");
	}

	[Test]
	public async Task Should_let_two_builds_write_one_log_and_read_each_others_records()
	{
		var older = Previous();
		var newer = Current();
		await older.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "from the older build" }));
		await newer.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "from the newer build", IconKey = "k" }));
		await older.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "older again" }));

		var read = (await ReadAllAsync(newer)).Select(x => ((TestEvolvedComponent)((ComponentAddedEvent)x).Data!).Glyph).ToList();

		await Assert.That(read).IsEquivalentTo(new[] { "from the older build", "from the newer build", "older again" });
	}

	/// <summary>A tab that opened before a newer build stored its schema record learns it when it meets the first pointer to it.</summary>
	[Test]
	public async Task Should_learn_a_schema_record_stored_after_it_opened()
	{
		var newer = Current();
		await newer.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "mine" }));
		await ReadAllAsync(newer);
		await Previous().AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "theirs" }));

		var read = await ReadAllAsync(newer);

		await Assert.That(read.Count).IsEqualTo(2);
	}

	[Test]
	public async Task Should_claim_the_next_slot_when_another_writer_took_this_one_first()
	{
		var older = Previous();
		var newer = Current();
		_store.BeforeNextWrite = () => older.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "older" })); // lands between newer's read and its claim

		await newer.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "newer", IconKey = "k" }));

		await Assert.That(_store.SchemaRecords).IsEqualTo(3).Because("two schema records, and the upgrade mark");
		var read = (await ReadAllAsync(Current())).Select(x => ((TestEvolvedComponent)((ComponentAddedEvent)x).Data!).IconKey).ToList();
		await Assert.That(read).IsEquivalentTo(new string?[] { null, "k" }).Because("each record points at its own writer's schemas");
	}

	/// <summary>
	/// The records in every browser today start with a type id, a negative number: that reads as a system value this build does
	/// not know, never as a slot, so they fail by name. A host keeps the framed log under a new store name and deletes the old one.
	/// </summary>
	[Test]
	public async Task Should_fail_by_name_on_a_record_written_before_the_data_header()
	{
		await Current().AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "framed" })); // the store is open and marked: what follows is not upgraded
		var legacy = Serializers(latest: false).CreateSerializer().SerializeFrame<Event>(IconAdded(new TestEvolvedComponent { Glyph = "🔥" }), new byte[1024]).ToArray();
		var key = (_stream, Guid.CreateVersion7());
		await _store.AppendAtTailAsync(key, legacy, null, Guid.NewGuid().ToString("N"), await _store.ReadTailAsync(_stream));

		var failure = await Assert.ThrowsAsync<SbxDeserializationException>(async () => await ReadAllAsync(Current()));

		await Assert.That(failure!.Record).StartsWith(key.ToString());
		await Assert.That(failure.Schemas).IsNull().Because("83 01, ComponentAddedEvent's type id, is -66: a negative number is a system value, never a slot");
	}

	/// <summary>Read at this build's latest schema, a payload written at the older one runs past its end: the prod failure itself.</summary>
	[Test]
	public async Task Should_reproduce_the_prod_failure_when_an_older_payload_is_read_at_the_latest_schema()
	{
		var older = Serializers(latest: false).CreateSerializer().SerializeFrame<Event>(IconAdded(new TestEvolvedComponent { Glyph = "🔥" }), new byte[1024]).ToArray();
		var latest = Serializers(latest: true).CreateSerializer();

		Assert.Throws<IndexOutOfRangeException>(() =>
		{
			var pos = 0;
			latest.Deserialize<Event>(older, ref pos);
		});
		await Task.CompletedTask;
	}

	[Test]
	public async Task Should_fail_by_name_on_a_pointer_to_a_slot_nothing_holds()
	{
		var written = IconAdded(new TestEvolvedComponent { Glyph = "a" });
		await Current().AppendAsync(written);
		await _store.DeleteBlobAsync(SchemaKey(1));

		var failure = await Assert.ThrowsAsync<SbxDeserializationException>(async () => await ReadAllAsync(Current()));

		await Assert.That(failure!.Schemas).IsEqualTo("slot 1");
	}

	/// <summary>A version without a [Schema] line has no layout: nothing can be written (or read) at it.</summary>
	[Test]
	public async Task Should_not_write_at_a_version_it_has_no_layout_for()
	{
		var newer = new BlobEventStorage(_store, new MappedSerializers(ser => ser.Map(MapId, 2027.001, typeof(TestEvolvedComponent))));
		var failure = await Assert.ThrowsAsync<Exception>(async () => await newer.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "a" })));

		await Assert.That(failure!.Message).Contains("2027").Because("a build cannot even write at a version it has no layout for");
	}

	[Test]
	public async Task Should_write_inline_versions_without_a_place_for_schema_records_and_read_them_back_under_another_build()
	{
		var older = Inline(latest: false);
		var written = IconAdded(new TestEvolvedComponent { Glyph = "inline" });
		await older.AppendAsync(written);

		var stored = await _store.ReadBlobAsync((written.StreamId, written.SequenceId));
		var read = new List<Event>();
		await foreach (var ev in Inline(latest: true).GetAllAsync())
		{
			read.Add(ev);
		}

		await Assert.That(stored[0]).IsEqualTo((byte)3).Because("-2 as a zigzag varint: the versions travel in the record");
		await Assert.That(((TestEvolvedComponent)((ComponentAddedEvent)read.Single()).Data!).Glyph).IsEqualTo("inline");
	}

	[Test]
	public async Task Should_refuse_a_schema_record_that_names_another_type_for_a_map_id()
	{
		await new BlobEventStorage(_store, new MappedSerializers(ser => ser.Map(MapId, typeof(TestKeyedComponent)))).AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "a" }, mapped: false));

		var failure = await Assert.ThrowsAsync<SbxDeserializationException>(async () => await ReadAllAsync(Current()));

		await Assert.That(failure!.InnerException!.Message).Contains("Map id 246");
	}

	[Test]
	public async Task Should_keep_metadata_as_data_under_the_key_of_its_path()
	{
		await _store.WriteMetadataAsync(".example/1", new byte[] { 7 });

		var key = _store.CreateMetadataKey(".example/1");

		await Assert.That(key.Stream).IsEqualTo(SynqraGuids.SynqraMetadataPartitionId).Because("an event log files its metadata in the metadata partition, never under a stream's id or an empty one");
		await Assert.That(Blobs.IsMetadataKey((Guid.Empty, key.Sequence))).IsFalse().Because("an empty stream id is a mistake, not metadata");
		await Assert.That(key.Sequence.ToString("N")).IsEqualTo("0000" + GuidExtensions.CreateVersion5(SynqraGuids.SynqraMetadataKeyNamespaceId, ".example/1").ToString("N")[4..]).Because("the v5 of the path, its first two bytes zeroed: metadata keys list together");
		await Assert.That(key.Sequence.Version).IsEqualTo(5);
		await Assert.That(Blobs.IsMetadataKey(key)).IsTrue();
		await Assert.That(Blobs.IsMetadataKey((_stream, key.Sequence))).IsFalse();
		await Assert.That((await _store.ReadMetadataAsync(".example/1"))!.Single()).IsEqualTo((byte)7);
		await Assert.That(await _store.ReadMetadataAsync(".example/2")).IsNull().Because("a path the storage holds nothing under reads as nothing");
		await Assert.That(_store.MetadataPaths[key]).IsEqualTo(".example/1").Because("the storage is told the path, to keep it for browsing");
	}

	[Test]
	public async Task Should_never_read_the_system_page_as_a_record()
	{
		await _store.WriteSystemAsync("format=sbx"u8.ToArray());
		await Inline(latest: true).AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "a" }));

		var inline = new List<Event>();
		await foreach (var ev in Inline(latest: true).GetAllAsync())
		{
			inline.Add(ev);
		}
		await Current().AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "b" }));

		await Assert.That(inline.Count).IsEqualTo(1).Because("an engine that keeps no schema records skips the storage's metadata too");
		await Assert.That((await ReadAllAsync(Current())).Count).IsEqualTo(2);
		await Assert.That((await _store.ReadSystemAsync())!.AsSpan().SequenceEqual("format=sbx"u8)).IsTrue();
	}

	IBlobStorage<(Guid Stream, Guid Sequence)> Blobs => _store;

	BlobEventStorage Current() => new BlobEventStorage(_store, Serializers(latest: true));

	BlobEventStorage Previous() => new BlobEventStorage(_store, Serializers(latest: false));

	// A blob log with no place for schema records: its records carry their versions inline.
	BlobAppendStorage<Event, (Guid Stream, Guid Sequence)> Inline(bool latest)
		=> new BlobAppendStorage<Event, (Guid Stream, Guid Sequence)>(_store, Serializers(latest), ev => (ev.StreamId, ev.SequenceId));

	// Where the event log keeps the schema record of a slot: the key computed from the slot.
	(Guid Stream, Guid Sequence) SchemaKey(uint slot) => Blobs.CreateSchemaKey(slot);

	MappedSerializers Serializers(bool latest)
		=> latest
			? new MappedSerializers(ser => ser.Map(MapId, typeof(TestEvolvedComponent)))
			: new MappedSerializers(ser => ser.Map(MapId, 2026.500, typeof(TestEvolvedComponent)));

	async Task<List<Event>> ReadAllAsync(BlobEventStorage storage)
	{
		var read = new List<Event>();
		await foreach (var ev in storage.GetAllAsync())
		{
			read.Add(ev);
		}
		return read;
	}

	ComponentAddedEvent IconAdded(TestEvolvedComponent icon, bool mapped = true)
	{
		var node = Guid.NewGuid();
		return new ComponentAddedEvent
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.NewGuid(),
			StreamId = _stream,
			TargetTypeId = Guid.NewGuid(),
			CollectionId = Guid.NewGuid(),
			TargetId = node,
			ComponentTypeId = new Guid("C0DE0000-0000-8000-9046-000000000000"),
			ComponentId = node,
			Data = mapped ? icon : new TestKeyedComponent { Key = icon.Glyph },
		};
	}

	/// <summary>A build's serializers: the built-in mappings plus <paramref name="map"/>.</summary>
	internal sealed class MappedSerializers(Action<SbxSerializer> map) : ISbxSerializerFactory
	{
		// Read back through Activator only: the published (NativeAOT) run trims their constructors and setters otherwise.
		[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(TestEvolvedComponent))]
		[DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(TestKeyedComponent))]
		public ISbxSerializer CreateSerializer()
		{
			var serializer = new SbxSerializer();
			map(serializer);
			serializer.Snapshot();
			return serializer;
		}
	}
}
