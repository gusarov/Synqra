using Synqra.Tests.SampleModels.Serialization;

namespace Synqra.BinarySerializer.Tests;

// long? and ulong? are the nullable integer overloads; narrower types widen into them. Null is 0 on the wire, so 0 itself must shift.
public class NullableIntegerTests : SbxBaseTest
{
	string WriteSigned(long? value)
	{
		var buffer = new byte[16];
		var pos = 0;
		new SbxSerializer().Serialize(buffer, ref pos, value);
		return Convert.ToHexString(buffer, 0, pos);
	}

	string WriteUnsigned(ulong? value)
	{
		var buffer = new byte[16];
		var pos = 0;
		new SbxSerializer().Serialize(buffer, ref pos, value);
		return Convert.ToHexString(buffer, 0, pos);
	}

	(long? Value, int Read) ReadSigned(string hex)
	{
		var pos = 0;
		var value = new SbxSerializer().DeserializeNullableSigned(Convert.FromHexString(hex), ref pos);
		return (value, pos);
	}

	(ulong? Value, int Read) ReadUnsigned(string hex)
	{
		var pos = 0;
		var value = new SbxSerializer().DeserializeNullableUnsigned(Convert.FromHexString(hex), ref pos);
		return (value, pos);
	}

	// The encoder as it was before 0 shifted: frozen here so the wire comparison cannot drift with the code under test.
	string EncodeAsBefore(long? data)
	{
		var buffer = new byte[16];
		var pos = 0;
		ulong zigzag = 0;
		if (data != null)
		{
			if (data > 0)
			{
				data++;
			}
			zigzag = (ulong)(data << 1 ^ data >> 63);
		}
		while (zigzag >= 0x80UL)
		{
			buffer[pos++] = (byte)(zigzag & 0x7F | 0x80);
			zigzag >>= 7;
		}
		buffer[pos++] = (byte)zigzag;
		return Convert.ToHexString(buffer, 0, pos);
	}

	// The decoder as released, unchanged by the fix: frozen here so a later decoder change cannot make the old-reader proof vacuous.
	long? DecodeAsBefore(string hex)
	{
		var buffer = Convert.FromHexString(hex);
		ulong raw = 0;
		var shift = 0;
		var pos = 0;
		byte b;
		do
		{
			b = buffer[pos++];
			raw |= (ulong)(b & 0x7F) << shift;
			shift += 7;
		}
		while ((b & 0x80) != 0);
		long temp = (long)(raw >> 1);
		if ((raw & 1) != 0)
		{
			temp = ~temp;
		}
		long? result = null;
		if (temp != 0)
		{
			result = temp > 0 ? temp - 1 : temp;
		}
		return result;
	}

	async Task AssertSignedRoundTrip(long? value)
	{
		var hex = WriteSigned(value);
		var (back, read) = ReadSigned(hex);

		await Assert.That(back).IsEqualTo(value);
		await Assert.That(read).IsEqualTo(hex.Length / 2);
	}

	async Task AssertUnsignedRoundTrip(ulong? value)
	{
		var hex = WriteUnsigned(value);
		var (back, read) = ReadUnsigned(hex);

		await Assert.That(back).IsEqualTo(value);
		await Assert.That(read).IsEqualTo(hex.Length / 2);
	}

	[Test]
	[Arguments(null)]
	[Arguments(0L)]
	[Arguments(1L)]
	[Arguments(-1L)]
	[Arguments(long.MinValue)]
	[Arguments(long.MaxValue - 1)] // long.MaxValue has no slot: it shares long.MinValue's bytes, before and after this fix
	public async Task Should_round_trip_nullable_long(long? value)
	{
		await AssertSignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments(0)]
	[Arguments(1)]
	[Arguments(-1)]
	[Arguments(int.MinValue)]
	[Arguments(int.MaxValue)]
	public async Task Should_round_trip_nullable_int(int? value)
	{
		await AssertSignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments((short)0)]
	[Arguments((short)1)]
	[Arguments((short)-1)]
	[Arguments(short.MinValue)]
	[Arguments(short.MaxValue)]
	public async Task Should_round_trip_nullable_short(short? value)
	{
		await AssertSignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments((sbyte)0)]
	[Arguments((sbyte)1)]
	[Arguments((sbyte)-1)]
	[Arguments(sbyte.MinValue)]
	[Arguments(sbyte.MaxValue)]
	public async Task Should_round_trip_nullable_sbyte(sbyte? value)
	{
		await AssertSignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments(0UL)]
	[Arguments(1UL)]
	[Arguments(ulong.MinValue)]
	[Arguments(ulong.MaxValue - 1)] // ulong.MaxValue has no slot: it shares null's bytes, before and after this fix
	public async Task Should_round_trip_nullable_ulong(ulong? value)
	{
		await AssertUnsignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments(0U)]
	[Arguments(1U)]
	[Arguments(uint.MaxValue)]
	public async Task Should_round_trip_nullable_uint(uint? value)
	{
		await AssertUnsignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments((ushort)0)]
	[Arguments((ushort)1)]
	[Arguments(ushort.MaxValue)]
	public async Task Should_round_trip_nullable_ushort(ushort? value)
	{
		await AssertUnsignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments((byte)0)]
	[Arguments((byte)1)]
	[Arguments(byte.MaxValue)]
	public async Task Should_round_trip_nullable_byte(byte? value)
	{
		await AssertUnsignedRoundTrip(value);
	}

	[Test]
	[Arguments(null)]
	[Arguments('\0')]
	[Arguments('a')]
	[Arguments(char.MaxValue)]
	public async Task Should_round_trip_nullable_char(char? value)
	{
		await AssertUnsignedRoundTrip(value);
	}

	// Golden bytes captured from the encoder before this fix.
	[Test]
	[Arguments("00", null)]
	[Arguments("04", 1L)]
	[Arguments("01", -1L)]
	[Arguments("0C", 5L)]
	[Arguments("09", -5L)]
	[Arguments("FFFFFFFFFFFFFFFFFF01", long.MinValue)]
	[Arguments("FEFFFFFFFFFFFFFFFF01", long.MaxValue - 1)]
	public async Task Should_read_and_write_old_signed_bytes_unchanged(string golden, long? value)
	{
		var (back, read) = ReadSigned(golden);

		await Assert.That(back).IsEqualTo(value);
		await Assert.That(read).IsEqualTo(golden.Length / 2);
		await Assert.That(WriteSigned(value)).IsEqualTo(golden);
	}

	// Golden bytes captured from the encoder before this fix; ulong? already shifted 0, so nothing changes here.
	[Test]
	[Arguments("00", null)]
	[Arguments("01", 0UL)]
	[Arguments("02", 1UL)]
	[Arguments("06", 5UL)]
	[Arguments("FFFFFFFFFFFFFFFFFF01", ulong.MaxValue - 1)]
	public async Task Should_read_and_write_old_unsigned_bytes_unchanged(string golden, ulong? value)
	{
		var (back, read) = ReadUnsigned(golden);

		await Assert.That(back).IsEqualTo(value);
		await Assert.That(read).IsEqualTo(golden.Length / 2);
		await Assert.That(WriteUnsigned(value)).IsEqualTo(golden);
	}

	// A zero written before this fix was written as null, and still reads as null.
	[Test]
	public async Task Should_keep_an_old_zero_as_null()
	{
		await Assert.That(EncodeAsBefore(0)).IsEqualTo("00");
		await Assert.That(ReadSigned("00").Value).IsNull();
	}

	[Test]
	public async Task Should_write_zero_into_the_slot_the_old_decoder_reads_as_zero()
	{
		await Assert.That(WriteSigned(0)).IsEqualTo("02");
		await Assert.That(DecodeAsBefore("02")).IsEqualTo(0L);
	}

	[Test]
	[Arguments(null)]
	[Arguments(0L)]
	[Arguments(1L)]
	[Arguments(-1L)]
	[Arguments(int.MinValue)]
	[Arguments(int.MaxValue)]
	[Arguments(long.MinValue)]
	[Arguments(long.MaxValue - 1)]
	public async Task Should_let_the_old_decoder_read_the_new_bytes(long? value)
	{
		await Assert.That(DecodeAsBefore(WriteSigned(value))).IsEqualTo(value);
	}

	[Test]
	public async Task Should_change_no_bytes_but_zero()
	{
		var values = Enumerable.Range(-1000, 2001).Select(x => (long)x).ToList();
		for (var bits = 6; bits < 63; bits += 7) // each varint length boundary, both signs
		{
			var edge = 1L << bits;
			values.AddRange([edge - 2, edge - 1, edge, edge + 1, -edge - 1, -edge, -edge + 1]);
		}
		values.AddRange([long.MinValue, long.MinValue + 1, int.MinValue, int.MaxValue, long.MaxValue - 1, long.MaxValue]);
		var changed = new List<long>();
		foreach (var value in values)
		{
			if (WriteSigned(value) != EncodeAsBefore(value))
			{
				changed.Add(value);
			}
		}

		await Assert.That(changed).IsEquivalentTo(new List<long> { 0 });
		await Assert.That(WriteSigned(null)).IsEqualTo(EncodeAsBefore(null));
	}

	[Test]
	[Arguments(null, "0200")]
	[Arguments(0L, "0202")]
	[Arguments(5L, "020C")]
	public async Task Should_round_trip_a_nullable_long_member(long? value, string hex)
	{
		var ser = new SbxSerializer();
		ser.Map(1, typeof(SampleFieldNullableLongModel));
		var buffer = new byte[16];
		var pos = 0;
		ser.Serialize<object>(buffer, ref pos, new SampleFieldNullableLongModel { Data = value });
		var pos2 = 0;
		var back = ser.Deserialize<object>(buffer.AsSpan(0, pos), ref pos2) as SampleFieldNullableLongModel;

		await Assert.That(Convert.ToHexString(buffer, 0, pos)).IsEqualTo(hex);
		await Assert.That(back).IsNotNull();
		await Assert.That(back!.Data).IsEqualTo(value);
		await Assert.That(pos2).IsEqualTo(pos);
	}

	[Test]
	[Arguments(null, "0200")]
	[Arguments(0UL, "0201")]
	[Arguments(5UL, "0206")]
	public async Task Should_round_trip_a_nullable_ulong_member(ulong? value, string hex)
	{
		var ser = new SbxSerializer();
		ser.Map(1, typeof(SampleFieldNullableULongModel));
		var buffer = new byte[16];
		var pos = 0;
		ser.Serialize<object>(buffer, ref pos, new SampleFieldNullableULongModel { Data = value });
		var pos2 = 0;
		var back = ser.Deserialize<object>(buffer.AsSpan(0, pos), ref pos2) as SampleFieldNullableULongModel;

		await Assert.That(Convert.ToHexString(buffer, 0, pos)).IsEqualTo(hex);
		await Assert.That(back).IsNotNull();
		await Assert.That(back!.Data).IsEqualTo(value);
		await Assert.That(pos2).IsEqualTo(pos);
	}
}
