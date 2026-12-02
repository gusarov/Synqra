using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Synqra.BlobStorage;

/// <summary>
/// One of the two copies a metadata record that changes is kept in (<see cref="BlobStorageMetadataExtensions.WriteMetadataAsync"/>):
/// a sequence number (8 bytes, big-endian), a check of the sequence and the payload (the first 4 bytes of their SHA-256), then
/// the payload. A write that was cut short fails the check, and the other copy is the record.
/// </summary>
public sealed class BlobStorageMetadataCopy
{
	private const int HeaderLength = 12;

	public BlobStorageMetadataCopy(ulong sequence, ReadOnlySpan<byte> payload)
	{
		Sequence = sequence;
		Payload = payload.ToArray();
		IsValid = true;
	}

	/// <summary>Reads a copy as it is stored; <see cref="IsValid"/> says whether it is whole.</summary>
	public BlobStorageMetadataCopy(ReadOnlySpan<byte> stored)
	{
		Payload = [];
		if (stored.Length >= HeaderLength)
		{
			Sequence = BinaryPrimitives.ReadUInt64BigEndian(stored);
			IsValid = stored.Slice(8, 4).SequenceEqual(ComputeCheck(Sequence, stored[HeaderLength..]));
			if (IsValid)
			{
				Payload = stored[HeaderLength..].ToArray();
			}
		}
	}

	public bool IsValid { get; }

	public ulong Sequence { get; }

	public byte[] Payload { get; }

	public byte[] ToBytes()
	{
		var stored = new byte[HeaderLength + Payload.Length];
		BinaryPrimitives.WriteUInt64BigEndian(stored, Sequence);
		ComputeCheck(Sequence, Payload).CopyTo(stored.AsSpan(8));
		Payload.CopyTo(stored.AsSpan(HeaderLength));
		return stored;
	}

	byte[] ComputeCheck(ulong sequence, ReadOnlySpan<byte> payload)
	{
		var hashed = new byte[8 + payload.Length];
		BinaryPrimitives.WriteUInt64BigEndian(hashed, sequence);
		payload.CopyTo(hashed.AsSpan(8));
		return SHA256.HashData(hashed)[..4];
	}
}
