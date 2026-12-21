using System.Text.Json;
using System.Text.Json.Serialization;
using AeroDB.Sable;
using Shouldly;
using SurrealDb.Net.Models;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression coverage for numeric values that share a document with a nested
/// native binary parameter. Binary shaping must preserve numeric storage and
/// serializer contracts rather than coercing floating values into decimals.
/// </summary>
[NotInParallel]
public sealed class NativeBinaryNumericSiblingTests
{
    [Test]
    public async Task Store_preserves_numeric_siblings_with_nested_binary_values_and_matches_a_nonbinary_control()
    {
        var binary = CreateBinaryDocument("binary-numeric");
        var control = CreateControlDocument("control-numeric");

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(binary);
            write.Store(control);
            await write.SaveChangesAsync();
        }

        await AssertNumericStorageTypesAsync(store, "native_binary_numeric_siblings", binary.Id, includesBinary: true);
        await AssertNumericStorageTypesAsync(store, "native_binary_numeric_control", control.Id, includesBinary: false);

        await using var read = await store.QuerySessionAsync();
        var loadedBinary = (await read.Query<BinaryNumericDocument>()
                .Where(document => document.Id == binary.Id)
                .ToListAsync())
            .ShouldHaveSingleItem();
        var loadedControl = (await read.Query<NumericControlDocument>()
                .Where(document => document.Id == control.Id)
                .ToListAsync())
            .ShouldHaveSingleItem();

        AssertNumericValues(loadedBinary, binary);
        AssertNumericValues(loadedControl, control);
        loadedBinary.Payload.Bytes.ShouldBe(binary.Payload.Bytes);
    }

    [Test]
    public async Task Store_honors_a_custom_numeric_converter_alongside_nested_native_binary_values()
    {
        var document = CreateBinaryDocument("custom-numeric");

        await using var store = await CreateStoreAsync(options =>
            options.ConfigureSerializer(serializer => serializer.Converters.Add(new OffsetFloatConverter())));
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        await AssertNumericStorageTypesAsync(store, "native_binary_numeric_siblings", document.Id, includesBinary: true);
        await AssertRawCustomFloatValueAsync(store, document.Id);

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<BinaryNumericDocument>()
                .Where(candidate => candidate.Id == document.Id)
                .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.Payload.IntegerValue.ShouldBe(document.Payload.IntegerValue);
        loaded.Payload.UnsignedValue.ShouldBe(document.Payload.UnsignedValue);
        loaded.Payload.FloatValue.ShouldBe(11.25f);
        loaded.Payload.DoubleValue.ShouldBe(document.Payload.DoubleValue);
        loaded.Payload.DecimalValue.ShouldBe(document.Payload.DecimalValue);
        loaded.Payload.Bytes.ShouldBe(document.Payload.Bytes);
    }

    private static BinaryNumericDocument CreateBinaryDocument(string id) => new()
    {
        Id = id,
        Payload = new BinaryNumericPayload
        {
            Bytes = [1, 2, 3],
            IntegerValue = -17,
            UnsignedValue = 23u,
            FloatValue = 1.25f,
            DoubleValue = 2.5d,
            DecimalValue = 3.75m
        }
    };

    private static NumericControlDocument CreateControlDocument(string id) => new()
    {
        Id = id,
        Payload = new NumericControlPayload
        {
            IntegerValue = -17,
            UnsignedValue = 23u,
            FloatValue = 1.25f,
            DoubleValue = 2.5d,
            DecimalValue = 3.75m
        }
    };

    private static Task<IDocumentStore> CreateStoreAsync(Action<StoreOptions>? configure = null) =>
        TestHarness.CreateStoreAsync(options =>
        {
            options.Schema.For<BinaryNumericDocument>()
                .TableName("native_binary_numeric_siblings")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict);
            options.Schema.For<NumericControlDocument>()
                .TableName("native_binary_numeric_control")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict);
            configure?.Invoke(options);
        });

    private static async Task AssertNumericStorageTypesAsync(
        IDocumentStore store,
        string table,
        string id,
        bool includesBinary)
    {
        var response = await store.Client.RawQuery(
            $"""
            SELECT VALUE [
                type::is_int(payload.integerValue),
                type::is_int(payload.unsignedValue),
                type::is_float(payload.floatValue),
                type::is_float(payload.doubleValue),
                {(includesBinary ? "type::is_decimal(payload.decimalValue)" : "type::is_float(payload.decimalValue)")},
                {(includesBinary ? "type::is_bytes(payload.bytes)" : "true")}
            ]
            FROM {table}
            WHERE id = $id;
            """,
            new Dictionary<string, object?> { ["id"] = RecordId.From(table, id) });
        response.EnsureAllOks();

        var nativeTypes = (response.GetValue<List<bool[]>>(0) ?? [])
            .ShouldHaveSingleItem();
        nativeTypes.ShouldBe([true, true, true, true, true, true]);
    }

    private static async Task AssertRawCustomFloatValueAsync(IDocumentStore store, string id)
    {
        var response = await store.Client.RawQuery(
            """
            SELECT VALUE payload.floatValue = 11.25f
            FROM native_binary_numeric_siblings
            WHERE id = $id;
            """,
            new Dictionary<string, object?> { ["id"] = RecordId.From("native_binary_numeric_siblings", id) });
        response.EnsureAllOks();

        (response.GetValue<List<bool>>(0) ?? []).ShouldHaveSingleItem().ShouldBeTrue();
    }

    private static void AssertNumericValues(BinaryNumericDocument actual, BinaryNumericDocument expected)
    {
        actual.Payload.IntegerValue.ShouldBe(expected.Payload.IntegerValue);
        actual.Payload.UnsignedValue.ShouldBe(expected.Payload.UnsignedValue);
        actual.Payload.FloatValue.ShouldBe(expected.Payload.FloatValue);
        actual.Payload.DoubleValue.ShouldBe(expected.Payload.DoubleValue);
        actual.Payload.DecimalValue.ShouldBe(expected.Payload.DecimalValue);
    }

    private static void AssertNumericValues(NumericControlDocument actual, NumericControlDocument expected)
    {
        actual.Payload.IntegerValue.ShouldBe(expected.Payload.IntegerValue);
        actual.Payload.UnsignedValue.ShouldBe(expected.Payload.UnsignedValue);
        actual.Payload.FloatValue.ShouldBe(expected.Payload.FloatValue);
        actual.Payload.DoubleValue.ShouldBe(expected.Payload.DoubleValue);
        actual.Payload.DecimalValue.ShouldBe(expected.Payload.DecimalValue);
    }

    private sealed class BinaryNumericDocument
    {
        public string Id { get; set; } = string.Empty;
        public BinaryNumericPayload Payload { get; set; } = new();
    }

    private sealed class BinaryNumericPayload
    {
        public byte[] Bytes { get; set; } = [];
        public int IntegerValue { get; set; }
        public uint UnsignedValue { get; set; }
        public float FloatValue { get; set; }
        public double DoubleValue { get; set; }
        public decimal DecimalValue { get; set; }
    }

    private sealed class NumericControlDocument
    {
        public string Id { get; set; } = string.Empty;
        public NumericControlPayload Payload { get; set; } = new();
    }

    private sealed class NumericControlPayload
    {
        public int IntegerValue { get; set; }
        public uint UnsignedValue { get; set; }
        public float FloatValue { get; set; }
        public double DoubleValue { get; set; }
        public decimal DecimalValue { get; set; }
    }

    public sealed class OffsetFloatConverter : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetSingle() - 10f;

        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
            => writer.WriteNumberValue(value + 10f);
    }
}
