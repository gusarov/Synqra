using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.BlobStorage;
using Synqra.BlobStorage.File;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>
/// The upgrade, proven on a real folder (File blob storage), through three builds:
/// <list type="number">
/// <item>today's build writes its event log with no data header: bare SBX at its models' versions;</item>
/// <item>the build that brings the header opens that folder: every record is stamped in place with the slot of its schemas, the
/// schemas are kept as the schema record of slot 1, and ".upgrade/1" says "done";</item>
/// <item>later builds, whose model gained members twice, open the same folder: they read every older record at the versions it
/// was written with and write their own under new slots.</item>
/// </list>
/// With SYNQRA_UPGRADE_PROOF_DIR set, the folder is copied there after each step ("1-before", "2-after-auto-upgrade",
/// "3-future-build"), each with a _contents.txt that says what every file is.
/// </summary>
public class FileStoreUpgradeTests
{
	const int MapId = 246;
	const string StoreName = "Events";
	readonly string _folder = Path.Combine(Path.GetTempPath(), "synqra-upgrade-" + Guid.NewGuid().ToString("N"));
	readonly Guid _stream = Guid.NewGuid();
	readonly GuidExtensions.Generator _sequence = GuidExtensions.CreateGenerator(); // in write order even within a millisecond

	[After(Test)]
	public void DeleteFolder()
	{
		if (Directory.Exists(_folder))
		{
			Directory.Delete(_folder, recursive: true);
		}
	}

	[Test]
	public async Task Should_upgrade_a_folder_written_before_the_data_header_and_serve_it_to_later_builds()
	{
		// 1. Today's build: bare SBX, the model at its only schema (Glyph).
		var before = new[] { "written by today's build, 1", "written by today's build, 2", "written by today's build, 3" };
		var today = Serializers(2026.500).CreateSerializer();
		foreach (var glyph in before)
		{
			var ev = IconAdded(new TestEvolvedComponent { Glyph = glyph });
			await Blobs().WriteBlobAsync((ev.StreamId, ev.SequenceId), today.SerializeFrame<Event>(ev, new byte[1024]).ToArray());
		}
		var bare = await ReadFilesAsync();
		CopyFolder("1-before");

		// 2. The build that brings the header, the model unchanged: opening the folder upgrades it.
		var upgraded = await ReadGlyphsAsync(Log(2026.500));
		var stamped = await ReadFilesAsync();
		CopyFolder("2-after-auto-upgrade");

		await Assert.That(upgraded).IsEquivalentTo(before);
		await Assert.That(System.Text.Encoding.ASCII.GetString((await Blobs().ReadMetadataAsync(".upgrade/1"))!)).IsEqualTo("done");
		IBlobStorage<(Guid Stream, Guid Sequence)> storage = Blobs();
		await Assert.That(await storage.ReadSchemaAsync(1)).IsNotNull();
		var schemasKey = storage.CreateSchemaKey(1);
		await Assert.That(schemasKey.Sequence).IsEqualTo(new Guid("C0DEADD0-1032-8000-8006-000000000002")).Because("the key of a schema record is computed from its slot: the node is the header byte of its records");
		await Assert.That(File.ReadAllText(Path.Combine(_folder, StoreName, "metadata", ".schemas", "1"))).IsEqualTo(schemasKey.Stream.ToString("N") + schemasKey.Sequence.ToString("N")).Because("the folder keeps each metadata path as a file that holds the record's key");
		await Assert.That(File.Exists(Path.Combine(_folder, StoreName, "metadata", ".upgrade", "1"))).IsTrue();
		foreach (var (key, blob) in bare)
		{
			await Assert.That(stamped[key][0]).IsEqualTo((byte)2).Because("each record now starts with its pointer: slot 1");
			await Assert.That(stamped[key].AsSpan(1).SequenceEqual(blob)).IsTrue().Because("and is otherwise the bytes today's build wrote");
		}
		await Assert.That(await ReadGlyphsAsync(Log(2026.500))).IsEquivalentTo(before).Because("a second open upgrades nothing");
		await Assert.That((await ReadFilesAsync()).Values.Sum(x => x.Length)).IsEqualTo(stamped.Values.Sum(x => x.Length));

		// 3. Later builds: the model gains IconKey and IconId, then Tint. Each reads everything and writes under its own slot.
		await Log(2026.873).AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "written after the model gained IconKey", IconKey = "build-agent", IconId = Guid.NewGuid() }));
		var future = Log(2026.915);
		await future.AppendAsync(IconAdded(new TestEvolvedComponent { Glyph = "written by the future build", IconKey = "session", IconId = Guid.NewGuid(), Tint = "amber" }));
		var all = await ReadIconsAsync(future);
		CopyFolder("3-future-build");

		await Assert.That(all.Count).IsEqualTo(5);
		await Assert.That(all.Take(3).Select(x => x.Glyph)).IsEquivalentTo(before);
		await Assert.That(all.Take(3).All(x => x.IconKey is null && x.Tint is null)).IsTrue().Because("records of the first schema carry no later member");
		await Assert.That(all[3].IconKey).IsEqualTo("build-agent");
		await Assert.That(all[3].Tint).IsNull();
		await Assert.That(all[4].Tint).IsEqualTo("amber");
		await Assert.That(await storage.ReadSchemaAsync(3)).IsNotNull().Because("one schema record per model change");
		await Assert.That(await storage.ReadSchemaAsync(4)).IsNull();
		await Assert.That(await CountLockClaimsAsync()).IsEqualTo(0).Because("the metadata lock is released");
		await Assert.That((await ReadIconsAsync(Log(2026.873))).Take(4).Select(x => x.Glyph).Count()).IsEqualTo(4).Because("an earlier build still reads what it and its predecessors wrote");
	}

	/// <summary>An upgrade cut short goes on from the record it was at, and stamps none twice.</summary>
	[Test]
	public async Task Should_finish_an_upgrade_that_was_interrupted()
	{
		var today = Serializers(2026.500).CreateSerializer();
		var keys = new List<(Guid Stream, Guid Sequence)>();
		foreach (var glyph in new[] { "a", "b", "c" })
		{
			var ev = IconAdded(new TestEvolvedComponent { Glyph = glyph });
			keys.Add((ev.StreamId, ev.SequenceId));
			await Blobs().WriteBlobAsync(keys[^1], today.SerializeFrame<Event>(ev, new byte[1024]).ToArray());
		}
		// As an upgrade that stamped the first record, noted the second, stamped it, and stopped.
		var frames = new SbxFrames(Serializers(2026.500));
		await Blobs().ClaimSchemaSlotAsync(frames.SchemaRecord);
		var second = await Blobs().ReadBlobAsync(keys[1]);
		await Blobs().WriteBlobAsync(keys[0], frames.StampPointer(await Blobs().ReadBlobAsync(keys[0]), 1));
		await Blobs().WriteMetadataAsync(".upgrade/1", System.Text.Encoding.ASCII.GetBytes($"at 1 {second.Length}"));
		await Blobs().WriteBlobAsync(keys[1], frames.StampPointer(second, 1));

		var glyphs = await ReadGlyphsAsync(Log(2026.500));

		await Assert.That(glyphs).IsEquivalentTo(new[] { "a", "b", "c" });
		await Assert.That(System.Text.Encoding.ASCII.GetString((await Blobs().ReadMetadataAsync(".upgrade/1"))!)).IsEqualTo("done");
	}

	/// <summary>The upgrade is one writer's at a time: another writer's unexpired lock is waited out, then the work is carried on.</summary>
	[Test]
	public async Task Should_wait_until_another_writers_upgrade_lock_expires_and_then_finish()
	{
		var today = Serializers(2026.500).CreateSerializer();
		foreach (var glyph in new[] { "a", "b" })
		{
			var ev = IconAdded(new TestEvolvedComponent { Glyph = glyph });
			await Blobs().WriteBlobAsync((ev.StreamId, ev.SequenceId), today.SerializeFrame<Event>(ev, new byte[1024]).ToArray());
		}
		var expires = DateTimeOffset.UtcNow.AddMilliseconds(700).ToUnixTimeMilliseconds();
		await Blobs().WriteBlobAsync((SynqraGuids.SynqraMetadataPartitionId, Guid.CreateVersion7()), System.Text.Encoding.ASCII.GetBytes($"anotherwriter {expires}")); // another writer's claim

		var glyphs = await ReadGlyphsAsync(Log(2026.500));

		await Assert.That(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).IsGreaterThanOrEqualTo(expires).Because("nothing is stamped while another writer holds the lock");
		await Assert.That(glyphs).IsEquivalentTo(new[] { "a", "b" });
		await Assert.That(System.Text.Encoding.ASCII.GetString((await Blobs().ReadMetadataAsync(".upgrade/1"))!)).IsEqualTo("done");
	}

	/// <summary>Schema slots are handed out under the metadata lock: the same record gets its slot back, another the next.</summary>
	[Test]
	public async Task Should_claim_the_slot_of_an_equal_record_or_the_next_free_one()
	{
		IBlobStorage<(Guid Stream, Guid Sequence)> first = Blobs();
		IBlobStorage<(Guid Stream, Guid Sequence)> second = Blobs();

		await Assert.That(await first.ClaimSchemaSlotAsync(new byte[] { 1 })).IsEqualTo(1u);
		await Assert.That(await second.ClaimSchemaSlotAsync(new byte[] { 2 })).IsEqualTo(2u);
		await Assert.That(await second.ClaimSchemaSlotAsync(new byte[] { 1 })).IsEqualTo(1u);
		await Assert.That((await first.ReadSchemaAsync(2))!.Single()).IsEqualTo((byte)2);
		await Assert.That(await first.ReadSchemaAsync(3)).IsNull();
		await Assert.That(File.Exists(Path.Combine(_folder, StoreName, "metadata", ".schemas", "2"))).IsTrue().Because("the folder still names the record for browsing");
		await Assert.That(await CountLockClaimsAsync()).IsEqualTo(0);
	}

	/// <summary>A schema record is asked for when the first frame pointing at its slot is read, and only that one.</summary>
	[Test]
	public async Task Should_ask_for_the_schema_record_of_a_slot_only_when_a_frame_points_at_it()
	{
		var writer = new SbxFrames(Serializers(2026.500));
		var kept = new Dictionary<uint, byte[]>
		{
			[1] = new SbxFrames(Serializers(2026.873)).SchemaRecord,
			[2] = writer.SchemaRecord,
			[3] = new SbxFrames(Serializers(2026.915)).SchemaRecord,
		};
		var asked = new List<uint>();
		var reader = new SbxFrames(Serializers(2026.915), (slot, _) =>
		{
			asked.Add(slot);
			return ValueTask.FromResult(kept.GetValueOrDefault(slot));
		});
		var frame = writer.WritePointerFrame<Event>(IconAdded(new TestEvolvedComponent { Glyph = "lazy" }), 2);

		var read = (TestEvolvedComponent)((ComponentAddedEvent)await reader.ReadAsync<Event>(frame, "the frame")).Data!;
		await reader.ReadAsync<Event>(frame, "the frame");

		await Assert.That(read.Glyph).IsEqualTo("lazy");
		await Assert.That(asked).IsEquivalentTo(new[] { 2u }).Because("slots 1 and 3 are never read, and slot 2 once");
	}

	/// <summary>On a storage that overwrites a key, as this folder does: the lock is one writer's until it is released.</summary>
	[Test]
	public async Task Should_give_the_metadata_lock_to_one_writer_at_a_time()
	{
		IBlobStorage<(Guid Stream, Guid Sequence)> first = Blobs();
		IBlobStorage<(Guid Stream, Guid Sequence)> second = Blobs();
		var held = await first.LockMetadataAsync();
		var waiting = second.LockMetadataAsync().AsTask();

		await Task.Delay(300);
		var tookItMeanwhile = waiting.IsCompleted;
		await held.DisposeAsync();
		await using var then = await waiting;

		await Assert.That(tookItMeanwhile).IsFalse().Because("the second writer sees the first one's claim");
		await Assert.That(then.IsHeld).IsTrue();
		await Assert.That(await CountLockClaimsAsync()).IsEqualTo(1).Because("only the holder's claim is left");
	}

	/// <summary>A metadata record that changes is kept in two copies: a write cut short leaves the record as it was.</summary>
	[Test]
	public async Task Should_keep_a_metadata_record_whole_when_a_write_is_cut_short()
	{
		IBlobStorage<(Guid Stream, Guid Sequence)> storage = Blobs();
		await storage.WriteMetadataAsync(".example", "one"u8.ToArray());
		await storage.WriteMetadataAsync(".example", "two"u8.ToArray());
		await storage.WriteMetadataAsync(".example", "three"u8.ToArray());
		// "three" went to the first copy; as a write of it that stopped halfway.
		var firstCopy = storage.CreateMetadataKey(".example");
		await storage.WriteBlobAsync(firstCopy, (await storage.ReadBlobAsync(firstCopy)).AsMemory(0, 9));

		var read = await storage.ReadMetadataAsync(".example");
		await storage.WriteMetadataAsync(".example", "four"u8.ToArray());

		await Assert.That(System.Text.Encoding.ASCII.GetString(read!)).IsEqualTo("two").Because("the copy that is whole is the record");
		await Assert.That(System.Text.Encoding.ASCII.GetString((await storage.ReadMetadataAsync(".example"))!)).IsEqualTo("four");
		await Assert.That(new BlobStorageMetadataCopy(await storage.ReadBlobAsync(firstCopy)).IsValid).IsTrue().Because("the next write goes over the copy that was cut short");
	}

	// The claims on the metadata lock: the keys of the metadata partition whose second part is a GUID v7.
	async Task<int> CountLockClaimsAsync()
	{
		var claims = 0;
		await foreach (var key in ((IBlobStorage<(Guid Stream, Guid Sequence)>)Blobs()).EnumerateKeysAsync(SynqraGuids.SynqraMetadataPartitionId))
		{
			if (key.Sequence.Version == 7)
			{
				claims++;
			}
		}
		return claims;
	}

	FileBlobStorage<(Guid Stream, Guid Sequence)> Blobs()
		=> new FileBlobStorage<(Guid Stream, Guid Sequence)>(
			  new FileBlobStorageOptions { Folder = _folder }
			, StoreName
			, key => key.Stream.ToString("N") + key.Sequence.ToString("N")
			, hex => (Guid.Parse(hex[..32]), Guid.Parse(hex[32..]))
			);

	// A build: the event log over the folder, the model mapped at the version that build has.
	BlobEventStorage Log(double version) => new BlobEventStorage(Blobs(), Serializers(version));

	SbxFramesTests.MappedSerializers Serializers(double version) => new SbxFramesTests.MappedSerializers(ser => ser.Map(MapId, version, typeof(TestEvolvedComponent)));

	async Task<List<TestEvolvedComponent>> ReadIconsAsync(BlobEventStorage log)
	{
		var icons = new List<TestEvolvedComponent>();
		await foreach (var ev in log.GetAllAsync())
		{
			icons.Add((TestEvolvedComponent)((ComponentAddedEvent)ev).Data!);
		}
		return icons;
	}

	async Task<List<string?>> ReadGlyphsAsync(BlobEventStorage log) => (await ReadIconsAsync(log)).Select(x => x.Glyph).ToList();

	// Every record's bytes, by key; the storage's metadata apart.
	async Task<Dictionary<(Guid Stream, Guid Sequence), byte[]>> ReadFilesAsync()
	{
		var files = new Dictionary<(Guid Stream, Guid Sequence), byte[]>();
		IBlobStorage<(Guid Stream, Guid Sequence)> blobs = Blobs();
		await foreach (var (key, blob) in blobs.EnumerateBlobsAsync())
		{
			if (!blobs.IsMetadataKey(key))
			{
				files[key] = blob;
			}
		}
		return files;
	}

	ComponentAddedEvent IconAdded(TestEvolvedComponent icon)
	{
		var node = Guid.NewGuid();
		return new ComponentAddedEvent
		{
			EventId = Guid.CreateVersion7(),
			CommandId = Guid.NewGuid(),
			StreamId = _stream,
			SequenceId = _sequence.CreateVersion7(),
			TargetTypeId = Guid.NewGuid(),
			CollectionId = Guid.NewGuid(),
			TargetId = node,
			ComponentTypeId = new Guid("C0DE0000-0000-8000-9046-000000000000"),
			ComponentId = node,
			Data = icon,
		};
	}

	// With SYNQRA_UPGRADE_PROOF_DIR set: the folder as it stands, copied for a look, with a note on what each file is.
	void CopyFolder(string step)
	{
		if (Environment.GetEnvironmentVariable("SYNQRA_UPGRADE_PROOF_DIR") is { Length: > 0 } proof)
		{
			var target = Path.Combine(proof, step);
			if (Directory.Exists(target))
			{
				Directory.Delete(target, recursive: true);
			}
			// The storage's own "metadata" folder says which keys are metadata records, and of what path.
			var pointers = Path.Combine(_folder, StoreName, "metadata");
			var metadata = Directory.Exists(pointers)
				? Directory.EnumerateFiles(pointers, "*", SearchOption.AllDirectories).ToDictionary(x => File.ReadAllText(x), x => Path.GetRelativePath(pointers, x).Replace(Path.DirectorySeparatorChar, '/'))
				: new Dictionary<string, string>();
			var notes = new List<string> { $"{step}: the File blob storage folder \"{StoreName}\", one file per blob, named by its key (stream + sequence, in hex).", "" };
			foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
			{
				var relative = Path.GetRelativePath(_folder, file);
				Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(target, relative))!);
				File.Copy(file, Path.Combine(target, relative));
				var bytes = File.ReadAllBytes(file);
				var inStore = Path.GetRelativePath(Path.Combine(_folder, StoreName), file);
				var what = inStore.StartsWith("metadata" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? "metadata path: holds the key of its record, never the data"
					: metadata.TryGetValue(string.Concat(inStore.Split(Path.DirectorySeparatorChar)), out var path)
					? path.StartsWith(".schemas/", StringComparison.Ordinal) ? $"metadata {path}: a schema record (first byte 07 = -4)" : $"metadata {path}: a copy of the record, sequence {new BlobStorageMetadataCopy(bytes).Sequence}, \"{System.Text.Encoding.ASCII.GetString(new BlobStorageMetadataCopy(bytes).Payload)}\""
					: bytes[0] is 2 or 4 or 6 ? $"record, pointer to schema slot {bytes[0] / 2}, then the SBX payload" : $"record, bare SBX (first byte {bytes[0]:X2} is its type id)";
				notes.Add($"{relative}  ({bytes.Length} bytes)  {what}");
			}
			File.WriteAllLines(Path.Combine(target, "_contents.txt"), notes);
		}
	}
}
