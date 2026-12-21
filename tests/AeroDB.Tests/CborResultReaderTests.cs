using AeroDB.Sable.Internals.Cbor;
using Shouldly;

namespace AeroDB.Tests;

public sealed class CborResultReaderTests
{
    [Test]
    public void Null_map_values_are_materialized_as_null()
    {
        // [{ "value": null }]
        ReadOnlyMemory<byte> cbor = new byte[]
        {
            0x81,
            0xA1,
            0x65, 0x76, 0x61, 0x6C, 0x75, 0x65,
            0xF6
        };

        var status = CborResultReader.ReadPocoResultStrict(cbor, out var records);

        status.ShouldBe(CborResultReader.StrictPocoResultStatus.Rows);
        records.ShouldHaveSingleItem();
        records[0].ShouldContainKey("value");
        records[0]["value"].ShouldBeNull();
    }

    [Test]
    public void Top_level_byte_string_materializes_as_an_owned_byte_array_at_the_empty_and_boundary_lengths()
    {
        var empty = ReadRows(ByteStringRow("empty", []));
        var boundaryBytes = Enumerable.Range(0, 24).Select(value => (byte)value).ToArray();
        var boundaryCbor = ByteStringRow("boundary", boundaryBytes);
        var boundary = ReadRows(boundaryCbor);

        var emptyBytes = empty[0]["empty"].ShouldBeOfType<byte[]>();
        emptyBytes.ShouldBeEmpty();
        var materializedBoundary = boundary[0]["boundary"].ShouldBeOfType<byte[]>();
        materializedBoundary.ShouldBe(boundaryBytes);

        // Mutating a materialized value must never mutate the CBOR source or
        // alias a later result reader invocation.
        materializedBoundary[0] = 99;
        var reread = ReadRows(boundaryCbor);
        reread[0]["boundary"].ShouldBeOfType<byte[]>().ShouldBe(boundaryBytes);
    }

    [Test]
    public void Nested_map_byte_string_materializes_as_an_owned_byte_array()
    {
        // [{ "outer": { "value": h'010203' } }]
        ReadOnlyMemory<byte> cbor = new byte[]
        {
            0x81,
            0xA1,
            0x65, 0x6F, 0x75, 0x74, 0x65, 0x72,
            0xA1,
            0x65, 0x76, 0x61, 0x6C, 0x75, 0x65,
            0x43, 0x01, 0x02, 0x03
        };

        var rows = ReadRows(cbor);

        var nested = rows[0]["outer"].ShouldBeOfType<Dictionary<string, object?>>();
        nested["value"].ShouldBeOfType<byte[]>().ShouldBe(new byte[] { 1, 2, 3 });
    }

    [Test]
    public void Null_and_empty_byte_string_remain_distinct()
    {
        // [{ "none": null, "empty": h'' }]
        ReadOnlyMemory<byte> cbor = new byte[]
        {
            0x81,
            0xA2,
            0x64, 0x6E, 0x6F, 0x6E, 0x65,
            0xF6,
            0x65, 0x65, 0x6D, 0x70, 0x74, 0x79,
            0x40
        };

        var rows = ReadRows(cbor);

        rows[0]["none"].ShouldBeNull();
        rows[0]["empty"].ShouldBeOfType<byte[]>().ShouldBeEmpty();
    }

    [Test]
    public void Numeric_array_does_not_materialize_as_a_byte_string()
    {
        // [{ "value": [1, 2, 3] }]
        ReadOnlyMemory<byte> cbor = new byte[]
        {
            0x81,
            0xA1,
            0x65, 0x76, 0x61, 0x6C, 0x75, 0x65,
            0x83, 0x01, 0x02, 0x03
        };

        var rows = ReadRows(cbor);

        var values = rows[0]["value"].ShouldBeOfType<List<object?>>();
        values.ShouldBe(new object?[] { 1UL, 2UL, 3UL });
        rows[0]["value"].ShouldNotBeOfType<byte[]>();
    }

    [Test]
    public void Uuid_tag_preserves_a_uuid_value()
    {
        var uuidBytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var cbor = new List<byte>
        {
            0x81,
            0xA1,
            0x64, 0x75, 0x75, 0x69, 0x64,
            0xD8, 0x25,
            0x50
        };
        cbor.AddRange(uuidBytes);

        var rows = ReadRows(cbor.ToArray());

        rows[0]["uuid"].ShouldBe(new Guid(uuidBytes, bigEndian: true));
    }

    [Test]
    public void Malformed_byte_string_is_unreadable_and_preserves_no_partial_rows()
    {
        // [{ "value": h'01' }] declares three bytes but contains one.
        ReadOnlyMemory<byte> cbor = new byte[]
        {
            0x81,
            0xA1,
            0x65, 0x76, 0x61, 0x6C, 0x75, 0x65,
            0x43, 0x01
        };

        var status = CborResultReader.ReadPocoResultStrict(cbor, out var rows);

        status.ShouldBe(CborResultReader.StrictPocoResultStatus.Unreadable);
        rows.ShouldBeEmpty();
    }

    private static List<Dictionary<string, object?>> ReadRows(ReadOnlyMemory<byte> cbor)
    {
        var status = CborResultReader.ReadPocoResultStrict(cbor, out var rows);
        status.ShouldBe(CborResultReader.StrictPocoResultStatus.Rows);
        return rows;
    }

    private static byte[] ByteStringRow(string key, byte[] value)
    {
        if (key.Length is 0 or > 23 || value.Length > byte.MaxValue)
            throw new ArgumentOutOfRangeException();

        var cbor = new List<byte>
        {
            0x81,
            0xA1,
            (byte)(0x60 + key.Length)
        };
        cbor.AddRange(key.Select(character => (byte)character));
        if (value.Length < 24)
        {
            cbor.Add((byte)(0x40 + value.Length));
        }
        else
        {
            cbor.Add(0x58);
            cbor.Add((byte)value.Length);
        }
        cbor.AddRange(value);
        return cbor.ToArray();
    }
}
