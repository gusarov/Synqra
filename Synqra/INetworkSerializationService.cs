using Microsoft.Extensions.Options;
using Synqra.BinarySerializer;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synqra;

public interface INetworkSerializationService
{
	bool IsTextOrBinary { get; }
	ulong Magic { get; }
	void Reinitialize();
	ArraySegment<byte> Serialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(T inv, ArraySegment<byte> buffer);
	[Obsolete("Use Serialize with buffer parameter to reduce allocations")]
	ArraySegment<byte> Serialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(T inv) => Serialize(inv, default);
	T Deserialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(ReadOnlySpan<byte> bytes);

	/// <summary>The schema record this side's frames are written with (SBX, docs/replication-version.md); empty when its frames name their fields themselves.</summary>
	byte[] SchemaRecord => [];

	/// <summary>What keeps this side and a peer writing with <paramref name="schemaRecord"/> from reading each other's frames: one line per conflicting type, empty when none.</summary>
	IReadOnlyList<string> FindSchemaConflicts(ReadOnlySpan<byte> schemaRecord) => [];
}

public class JsonNetworkSerializationService : INetworkSerializationService
{
	private readonly JsonSerializerContext _jsonSerializerContext;

	const ulong _magic = 0xBC8ED5144A534F4Eul; // "JSON"
	public ulong Magic => _magic;

	public bool IsTextOrBinary => true;

	public JsonNetworkSerializationService(JsonSerializerContext? jsonSerializerContext = null)
	{
		_jsonSerializerContext = jsonSerializerContext ?? AppJsonContext.Default;
	}

	public void Reinitialize()
	{
	}

	public ArraySegment<byte> Serialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(T inv, ArraySegment<byte> buffer)
	{
		EmergencyLog.Default.Debug($"°8 JSON Sent: {inv}{Environment.NewLine}{JsonSerializer.Serialize(inv, AppJsonContext.Default.Options)}");
		return JsonSerializer.SerializeToUtf8Bytes(inv, _jsonSerializerContext.Options);
	}

	public T Deserialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(ReadOnlySpan<byte> bytes)
	{
		var operation = JsonSerializer.Deserialize<T>(bytes, _jsonSerializerContext.Options) ?? throw new Exception();
		EmergencyLog.Default.Debug($"°9 JSON Received: : {operation}{Environment.NewLine}{JsonSerializer.Serialize(operation, AppJsonContext.Default.Options)}");
		return operation;
	}
}

public class SbxNetworkSerializationService : INetworkSerializationService
{
	const ulong _magic = 0xBC8ED5144A534258ul; // "SBX"

	private readonly ISbxSerializerFactory _sbxSerializerFactory;
	private ISbxSerializer _sbxSerializerSenderVerify;
	private ISbxSerializer _sbxSerializerSender;
	private ISbxSerializer _sbxSerializerReceiver;
	private int _frameSize = EventReplicationService.DefaultFrameSize; // the largest frame array so far: a frame starts there, not in a buffer it already outgrew
	// One frame at a time, either way: the serializers are shared and replaced per frame (Reinitialize), and a master's sockets send
	// and receive on their own threads, as a client's send loop and reader do. Two frames at once wrote one frame's type ids into
	// the other, and the peer could not read it (KeyNotFoundException on a type id). A frame comes back in the caller's buffer or an
	// array of its own, so it is used outside the lock.
	private readonly object _framing = new();

	public bool IsTextOrBinary => false;

	public ulong Magic => _magic;

	public SbxNetworkSerializationService(ISbxSerializerFactory sbxSerializerFactory)
	{
		_sbxSerializerFactory = sbxSerializerFactory;
		Reinitialize();
	}

	SbxFrames Frames => field ??= new SbxFrames(_sbxSerializerFactory);

	/// <inheritdoc />
	public byte[] SchemaRecord => Frames.SchemaRecord;

	/// <inheritdoc />
	public IReadOnlyList<string> FindSchemaConflicts(ReadOnlySpan<byte> schemaRecord) => Frames.FindConflicts(schemaRecord);

	public void Reinitialize()
	{
		lock (_framing)
		{
			_sbxSerializerSender = _sbxSerializerFactory.CreateSerializer();
			_sbxSerializerSenderVerify = _sbxSerializerFactory.CreateSerializer();
			_sbxSerializerReceiver = _sbxSerializerFactory.CreateSerializer();
		}
	}

	public ArraySegment<byte> Serialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(T obj, ArraySegment<byte> buffer)
	{
		lock (_framing)
		{
			return SerializeFrame(obj, buffer);
		}
	}

	ArraySegment<byte> SerializeFrame<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(T obj, ArraySegment<byte> buffer)
	{
		// Every frame starts from the serializer's snapshot: strings are interned per frame. A reset, not new serializers: three built
		// per frame, every type mapped again, took ~2 ms a frame in the browser, most of a backlog's time (WI 525).
		_sbxSerializerSender.Reset();

		// The caller's buffer is the first try unless an earlier frame outgrew its size; a frame that outgrows it comes back
		// in a larger array of its own. Every overflow is a thrown exception, so each size is outgrown only once.
		var span = _sbxSerializerSender.SerializeFrame(obj, buffer.Count >= _frameSize ? buffer : new byte[_frameSize]);
		_frameSize = Math.Max(_frameSize, span.Array!.Length);

#if DEBUG
		var json = JsonSerializer.Serialize(obj, AppJsonContext.Default.TransportOperation);
		EmergencyLog.Default.Debug($"°8 SBX Sent: {obj}{Environment.NewLine}{json}");
		EmergencyLog.Default.DebugHexDump(span);

		var pos2 = 0;
		_sbxSerializerSenderVerify.Reset();
		var des = _sbxSerializerSenderVerify.Deserialize<T>(span, ref pos2);
		var json2 = JsonSerializer.Serialize(des, AppJsonContext.Default.TransportOperation);
		EmergencyLog.Default.Debug($"°8 SBX Verify: {des}{Environment.NewLine}{json2}");
		if (json != json2)
		{
			for (int i = 0, m = Math.Max(json.Length, json2.Length); i < m; i++)
			{
				if (json[i] != json2[i])
				{
					EmergencyLog.Default.Error($"Serialization mismatch at char {i}: '{(i < json.Length ? json[i] : ' ')}' vs '{(i < json2.Length ? json2[i] : ' ')}'. Context: {json[..i][Math.Max(0, i - 10)..]}");
					break;
				}
			}
			throw new Exception($"Serialization mismatch! Failed to verify, see emergency logs at {EmergencyLog.Default.LogPath}.");
		}
#endif
		return span;
	}

	public T Deserialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(ReadOnlySpan<byte> bytes)
	{
		lock (_framing)
		{
			return DeserializeFrame<T>(bytes);
		}
	}

	T DeserializeFrame<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] T>(ReadOnlySpan<byte> bytes)
	{
		_sbxSerializerReceiver.Reset(); // see SerializeFrame

		int pos = 0;
		var des = _sbxSerializerReceiver.Deserialize<T>(bytes, ref pos);
		EmergencyLog.Default.Debug($"°9 SBX Received: {des}{Environment.NewLine}{JsonSerializer.Serialize(des, AppJsonContext.Default.TransportOperation)}");
		if (pos != bytes.Length)
		{
			throw new Exception("Did not consume all bytes");
		}
		return des;
	}

}