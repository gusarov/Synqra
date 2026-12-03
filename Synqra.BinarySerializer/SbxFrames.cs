using System.Buffers.Binary;
using System.Reflection;

namespace Synqra.BinarySerializer;

/// <summary>
/// The SBX data header. An SBX payload names no schema versions, so a top-level frame starts with a signed (zigzag) varint that
/// says how its schemas are told. A positive value is a pointer: the slot of the schema record the payload was written with, so
/// a pointer frame's whole header is one byte for slots 1 to 63. A negative value is a system value: -2 = inline (the versions
/// of the types the payload uses), -4 = a schema record (a writer's whole map id → type, version and type name mapping, immutable, kept by a
/// storage beside its records under its slot). -1 is retired and never assigned: nothing writes it, and a record from before
/// the header may start with it (SBX's "same type as requested"). -3 is unassigned. Zero is reserved. A system value keeps its
/// meaning for good: a changed layout takes the next unassigned one. A frame this build cannot read fails with one <see cref="SbxDeserializationException"/>; nothing is guessed and nothing is read past.
/// </summary>
public sealed class SbxFrames
{
	// System values of the header's first varint; a positive one is a slot, zero is reserved, -1 is retired, -3 is unassigned.
	private const int InlineKind = -2;
	private const int SchemaRecordKind = -4;

	private readonly ISbxSerializerFactory _factory;
	private readonly SbxSerializer _writer;
	private readonly object _gate = new object();
	// A reader per schema record (by slot) and per inline header (by its bytes): SBX is reset per frame anyway.
	private readonly Dictionary<uint, ISbxSerializer> _readersBySlot = new();
	private readonly Dictionary<string, ISbxSerializer> _readersByInlineHeader = new();

	// Asked for the schema record of a slot a pointer frame names and this instance has not read yet; null when there is none.
	private readonly Func<uint, CancellationToken, ValueTask<byte[]?>>? _resolveSchema;

	/// <param name="resolveSchema">
	/// Gives the schema record kept under a slot (null when none is). It is asked once per slot, when the first frame pointing
	/// at it is read: schema records are never loaded ahead.
	/// </param>
	public SbxFrames(ISbxSerializerFactory factory, Func<uint, CancellationToken, ValueTask<byte[]?>>? resolveSchema = null)
	{
		_resolveSchema = resolveSchema;
		_factory = factory;
		_writer = factory.CreateSerializer() as SbxSerializer
			?? throw new NotSupportedException($"{factory.GetType().Name} makes serializers other than SbxSerializer: their frames cannot name schemas.");
		_writer.TrackUsage();
		SchemaRecord = WriteSchemaRecord(_writer);
	}

	/// <summary>This build's schema record: every versioned map id, its Synqra type id and the version it is written at.</summary>
	public byte[] SchemaRecord { get; }

	/// <summary>
	/// What keeps this build from reading frames written with another writer's <paramref name="schemaRecord"/>, or the writer from
	/// reading this build's: one line per map id both map at another version or as another type. A map id only one side maps is
	/// none: a payload that uses it fails when read. Empty when the shared schemas agree.
	/// </summary>
	public IReadOnlyList<string> FindConflicts(ReadOnlySpan<byte> schemaRecord)
	{
		var mine = ReadSchemaRecord(SchemaRecord).ToDictionary(x => x.MapId);
		var conflicts = new List<string>();
		foreach (var (mapId, typeId, version, name) in ReadSchemaRecord(schemaRecord))
		{
			if (mine.TryGetValue(mapId, out var own))
			{
				if (own.TypeId != typeId)
				{
					conflicts.Add($"map id {mapId} is {name} ({typeId}) there and {own.Name} ({own.TypeId}) here");
				}
				else if (own.Version != version)
				{
					conflicts.Add(FormattableString.Invariant($"map id {mapId} ({name}) is at version {version} there and {own.Version} here"));
				}
			}
		}
		return conflicts;
	}

	/// <summary>A pointer frame: <paramref name="value"/> written with this build's schemas, which the storage keeps under <paramref name="slot"/>.</summary>
	public byte[] WritePointerFrame<T>(in T value, uint slot)
	{
		Span<byte> header = stackalloc byte[5];
		var pos = 0;
		WriteVarint(header, ref pos, ZigZag(checked((int)RequireSlot(slot))));
		return WriteFrame(value, header[..pos]);
	}

	/// <summary>
	/// A pointer frame over a payload that exists already: a record stored before the data header, stamped with the slot of the
	/// schemas it was written with. The payload is not read.
	/// </summary>
	public byte[] StampPointer(ReadOnlySpan<byte> payload, uint slot)
	{
		Span<byte> header = stackalloc byte[5];
		var pos = 0;
		WriteVarint(header, ref pos, ZigZag(checked((int)RequireSlot(slot))));
		var frame = new byte[pos + payload.Length];
		header[..pos].CopyTo(frame);
		payload.CopyTo(frame.AsSpan(pos));
		return frame;
	}

	/// <summary>An inline frame: <paramref name="value"/> behind the versions of the types it uses; it needs no schema record.</summary>
	public byte[] WriteInlineFrame<T>(in T value)
	{
		byte[] frame;
		lock (_gate)
		{
			_writer.ForgetUsage();
			var payload = WritePayload(value);
			var used = _writer.UsedMappings.OrderBy(x => x.MapId).ToArray();
			var header = new byte[1 + 5 + used.Length * 9];
			var pos = 0;
			WriteVarint(header, ref pos, ZigZag(InlineKind));
			WriteVarint(header, ref pos, (uint)used.Length);
			foreach (var mapping in used)
			{
				WriteVarint(header, ref pos, ZigZag(mapping.MapId));
				BinaryPrimitives.WriteSingleLittleEndian(header.AsSpan(pos), mapping.SchemaVersion);
				pos += 4;
			}
			frame = new byte[pos + payload.Count];
			header.AsSpan(0, pos).CopyTo(frame);
			payload.AsSpan().CopyTo(frame.AsSpan(pos));
		}
		return frame;
	}

	/// <summary>
	/// Whether <paramref name="frame"/> starts with a header value this format defines for stored data (a slot, inline, a schema
	/// record): the rule <see cref="Read{T}"/> goes by. A record from before the header starts with its type id, which is none of them.
	/// </summary>
	public bool HasHeader(ReadOnlySpan<byte> frame)
	{
		var headed = false;
		if (frame.Length > 0)
		{
			var pos = 0;
			var first = ReadMapId(frame, ref pos);
			headed = first > 0 || first == InlineKind || first == SchemaRecordKind;
		}
		return headed;
	}

	/// <summary>The slot a pointer frame points at, or null for any other frame.</summary>
	public uint? FindSlot(ReadOnlySpan<byte> frame)
	{
		uint? slot = null;
		if (frame.Length > 0)
		{
			var pos = 0;
			var first = ReadMapId(frame, ref pos);
			slot = first > 0 ? (uint)first : null;
		}
		return slot;
	}

	// Whether the schema record of the slot has been learned.
	bool Knows(uint slot)
	{
		lock (_gate)
		{
			return _readersBySlot.ContainsKey(slot);
		}
	}

	// Takes in the schema record kept under the slot: frames pointing at it are read at its versions. A record that is not a
	// schema record, or that names another type for a map id this build maps, is refused by name.
	void Learn(uint slot, ReadOnlySpan<byte> schemaRecord)
	{
		ISbxSerializer reader;
		try
		{
			reader = ConfigureReader(ReadSchemaRecord(schemaRecord));
		}
		catch (Exception ex)
		{
			throw new SbxDeserializationException($"schema record of slot {slot}", $"slot {slot}", ex);
		}
		lock (_gate)
		{
			_readersBySlot[slot] = reader;
		}
	}

	/// <summary>
	/// Reads an inline or pointer frame at the versions it names; the schema record of a slot not read yet is asked for first.
	/// <paramref name="record"/> is how the caller's store names the frame.
	/// </summary>
	public async ValueTask<T> ReadAsync<T>(ReadOnlyMemory<byte> frame, string record, CancellationToken cancellationToken = default)
	{
		if (_resolveSchema is not null && FindSlot(frame.Span) is { } slot && !Knows(slot))
		{
			var schemaRecord = await _resolveSchema(slot, cancellationToken);
			if (schemaRecord is not null)
			{
				Learn(slot, schemaRecord);
			}
		}
		return Read<T>(frame.Span, record);
	}

	/// <summary>Reads an inline frame, or a pointer frame whose slot has been read before. <paramref name="record"/> is how the caller's store names it.</summary>
	public T Read<T>(ReadOnlySpan<byte> frame, string record)
	{
		T value = default!;
		string? schemas = null;
		Exception? failure = null;
		// Caught by type, never by a filter: a filter in a generic method traps under WASM AOT (see SbxFrameExtensions).
		try
		{
			var pos = 0;
			var kind = frame.Length > 0 ? ReadMapId(frame, ref pos) : throw new InvalidDataException("The frame is empty.");
			ISbxSerializer reader;
			if (kind > 0)
			{
				var slot = (uint)kind;
				schemas = $"slot {slot}";
				lock (_gate)
				{
					reader = _readersBySlot.TryGetValue(slot, out var known) ? known : throw new InvalidDataException($"No schema record is known for slot {slot}.");
				}
			}
			else if (kind == InlineKind)
			{
				var start = pos;
				var entries = ReadInlineHeader(frame, ref pos);
				schemas = string.Join(", ", entries.Select(x => FormattableString.Invariant($"{x.MapId}@{x.Version}")));
				var headerKey = Convert.ToHexString(frame[start..pos]);
				lock (_gate)
				{
					if (!_readersByInlineHeader.TryGetValue(headerKey, out reader!))
					{
						reader = ConfigureReader(entries.Select(x => (x.MapId, (Guid?)null, x.Version, (string?)null)));
						_readersByInlineHeader[headerKey] = reader;
					}
				}
			}
			else
			{
				throw new InvalidDataException($"Header value {kind} is not one this build reads (data written before the SBX data header starts with a type id, a negative number).");
			}
			lock (reader)
			{
				reader.Reset();
				value = reader.Deserialize<T>(frame, ref pos);
			}
		}
		catch (Exception ex)
		{
			failure = ex;
		}
		if (failure is not null)
		{
			throw new SbxDeserializationException($"{record} ({frame.Length} bytes)", schemas, failure);
		}
		return value;
	}

	byte[] WriteFrame<T>(in T value, ReadOnlySpan<byte> header)
	{
		byte[] frame;
		lock (_gate)
		{
			var payload = WritePayload(value);
			frame = new byte[header.Length + payload.Count];
			header.CopyTo(frame);
			payload.AsSpan().CopyTo(frame.AsSpan(header.Length));
		}
		return frame;
	}

	// Called under the gate: one writer, one frame at a time.
	ArraySegment<byte> WritePayload<T>(in T value)
	{
		_writer.Reset();
		return ((ISbxSerializer)_writer).SerializeFrame(value, new byte[1024]);
	}

	// The header value, the entry count, then per map id (ascending): the id (zigzag varint), its Synqra type id (16 bytes), its
	// version (f32 LE) and the type's name (varint byte length, UTF-8). The name is for whoever reads the record by eye or in an
	// error: types are matched by id.
	byte[] WriteSchemaRecord(SbxSerializer serializer)
	{
		var mappings = serializer.Mappings
			.Where(x => typeof(IBindableModel).IsAssignableFrom(x.Type) || x.Binder is not null)
			.OrderBy(x => x.MapId)
			.Select(x => (Mapping: x, Name: System.Text.Encoding.UTF8.GetBytes(NameType(x.Type))))
			.ToArray()
			;
		var buffer = new byte[1 + 5 + mappings.Sum(x => 5 + 16 + 4 + 5 + x.Name.Length)];
		var pos = 0;
		WriteVarint(buffer, ref pos, ZigZag(SchemaRecordKind));
		WriteVarint(buffer, ref pos, (uint)mappings.Length);
		foreach (var (mapping, name) in mappings)
		{
			WriteVarint(buffer, ref pos, ZigZag(mapping.MapId));
			ResolveTypeId(mapping.Type).TryWriteBytes(buffer.AsSpan(pos), bigEndian: true, out _);
			pos += 16;
			BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(pos), mapping.SchemaVersion);
			pos += 4;
			WriteVarint(buffer, ref pos, (uint)name.Length);
			name.CopyTo(buffer.AsSpan(pos));
			pos += name.Length;
		}
		return buffer.AsSpan(0, pos).ToArray();
	}

	List<(int MapId, Guid? TypeId, float Version, string? Name)> ReadSchemaRecord(ReadOnlySpan<byte> record)
	{
		var pos = 0;
		if (record.Length == 0 || ReadMapId(record, ref pos) != SchemaRecordKind)
		{
			throw new InvalidDataException("Not a schema record.");
		}
		var count = ReadVarint(record, ref pos);
		var entries = new List<(int, Guid?, float, string?)>((int)count);
		for (var i = 0u; i < count; i++)
		{
			var mapId = ReadMapId(record, ref pos);
			var typeId = new Guid(record.Slice(pos, 16), bigEndian: true);
			pos += 16;
			var version = BinaryPrimitives.ReadSingleLittleEndian(record[pos..]);
			pos += 4;
			var length = (int)ReadVarint(record, ref pos);
			entries.Add((mapId, typeId, version, System.Text.Encoding.UTF8.GetString(record.Slice(pos, length))));
			pos += length;
		}
		return entries;
	}

	List<(int MapId, float Version)> ReadInlineHeader(ReadOnlySpan<byte> frame, ref int pos)
	{
		var count = ReadVarint(frame, ref pos);
		var entries = new List<(int, float)>((int)count);
		for (var i = 0u; i < count; i++)
		{
			var mapId = ReadMapId(frame, ref pos);
			entries.Add((mapId, BinaryPrimitives.ReadSingleLittleEndian(frame[pos..])));
			pos += 4;
		}
		return entries;
	}

	// This build's serializer, each map id it shares with the writer read at the writer's version. A map id only the writer maps
	// is left out: a payload that uses it fails when read. A map id that names another type here is refused.
	ISbxSerializer ConfigureReader(IEnumerable<(int MapId, Guid? TypeId, float Version, string? Name)> entries)
	{
		var reader = _factory.CreateSerializer() as SbxSerializer ?? throw new NotSupportedException("The serializer factory makes serializers other than SbxSerializer.");
		var mine = reader.Mappings.ToDictionary(x => x.MapId);
		foreach (var (mapId, typeId, version, name) in entries)
		{
			if (mine.TryGetValue(mapId, out var mapping))
			{
				if (typeId is { } named && named != ResolveTypeId(mapping.Type))
				{
					throw new InvalidDataException($"Map id {mapId} is type {name} ({named}) for the writer and {NameType(mapping.Type)} here.");
				}
				else if (mapping.SchemaVersion != version)
				{
					reader.Map(mapId, version, mapping.Type, mapping.Binder);
				}
			}
		}
		return reader;
	}

	// As SnapshotSchema names a type: its [SynqraModel] id, else the id derived from its name.
	Guid ResolveTypeId(Type type)
		=> type.GetCustomAttribute<SynqraModelAttribute>()?.SynqraTypeId
			?? GuidExtensions.CreateVersion5(SynqraGuids.SynqraTypeNamespaceId, NameType(type));

	string NameType(Type type) => type.IsGenericType ? type.ToString() : type.FullName!;

	// Slots start at 1: zero is reserved and negative values are system values.
	uint RequireSlot(uint slot) => slot > 0 ? slot : throw new ArgumentOutOfRangeException(nameof(slot), "A schema slot is 1 or more.");

	uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

	int ReadMapId(ReadOnlySpan<byte> buffer, ref int pos)
	{
		var zigzag = ReadVarint(buffer, ref pos);
		return (int)(zigzag >> 1) ^ -(int)(zigzag & 1);
	}

	void WriteVarint(Span<byte> buffer, ref int pos, uint value)
	{
		while (value >= 0x80)
		{
			buffer[pos++] = (byte)(value | 0x80);
			value >>= 7;
		}
		buffer[pos++] = (byte)value;
	}

	uint ReadVarint(ReadOnlySpan<byte> buffer, ref int pos)
	{
		uint value = 0;
		var shift = 0;
		byte b;
		do
		{
			b = buffer[pos++];
			value |= (uint)(b & 0x7F) << shift;
			shift += 7;
		}
		while ((b & 0x80) != 0);
		return value;
	}
}
