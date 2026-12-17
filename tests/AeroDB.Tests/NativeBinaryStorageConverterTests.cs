using System.Text.Json;
using System.Text.Json.Serialization;
using AeroDB.Sable;
using Shouldly;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Native binary storage must fail closed when a serializer converter could
/// transform a <see cref="byte[]"/> into ordinary JSON text.
/// </summary>
[NotInParallel]
public sealed class NativeBinaryStorageConverterTests
{
    [Test]
    public async Task Store_rejects_an_options_level_byte_converter_without_persisting_a_row()
    {
        var document = new GlobalConverterDocument
        {
            Id = "global-converter-document",
            Payload = [1, 2, 3, 4]
        };

        await using var store = await CreateGlobalConverterStoreAsync();

        var exception = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
            write.Store(document);
            await write.SaveChangesAsync();
        });

        AssertRedactedBinaryConverterRejection(exception, "AQIDBA==");
        await AssertNoGlobalConverterDocumentsAsync(store);
    }

    [Test]
    public async Task Store_rejects_a_property_level_byte_converter_without_persisting_a_row()
    {
        var document = new PropertyConverterDocument
        {
            Id = "property-converter-document",
            Payload = [5, 6, 7, 8]
        };

        await using var store = await CreatePropertyConverterStoreAsync();

        var exception = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
            write.Store(document);
            await write.SaveChangesAsync();
        });

        AssertRedactedBinaryConverterRejection(exception, "BQYHCA==");
        await AssertNoPropertyConverterDocumentsAsync(store);
    }

    private static Task<IDocumentStore> CreateGlobalConverterStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
        {
            options.Schema.For<GlobalConverterDocument>()
                .TableName("native_binary_global_converter")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict);
            options.ConfigureSerializer(serializer => serializer.Converters.Add(new Base64TextByteArrayConverter()));
        });

    private static Task<IDocumentStore> CreatePropertyConverterStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
        {
            options.Schema.For<PropertyConverterDocument>()
                .TableName("native_binary_property_converter")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict);
        });

    private static async Task AssertNoGlobalConverterDocumentsAsync(IDocumentStore store)
    {
        await using var read = await store.QuerySessionAsync();
        (await read.Query<GlobalConverterDocument>().ToListAsync()).ShouldBeEmpty();
    }

    private static async Task AssertNoPropertyConverterDocumentsAsync(IDocumentStore store)
    {
        await using var read = await store.QuerySessionAsync();
        (await read.Query<PropertyConverterDocument>().ToListAsync()).ShouldBeEmpty();
    }

    private static void AssertRedactedBinaryConverterRejection(Exception exception, string base64Payload)
    {
        var rejection = FindNotSupported(exception);
        rejection.ShouldNotBeNull();
        rejection!.Message.ShouldNotContain(base64Payload);
        exception.ToString().ShouldNotContain(base64Payload);
    }

    private static NotSupportedException? FindNotSupported(Exception exception)
    {
        if (exception is NotSupportedException rejection)
            return rejection;

        if (exception is AggregateException aggregate)
            return aggregate.Flatten().InnerExceptions
                .Select(FindNotSupported)
                .FirstOrDefault(candidate => candidate is not null);

        return exception.InnerException is null ? null : FindNotSupported(exception.InnerException);
    }

    private sealed class GlobalConverterDocument
    {
        public string Id { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = [];
    }

    private sealed class PropertyConverterDocument
    {
        public string Id { get; set; } = string.Empty;

        [JsonConverter(typeof(Base64TextByteArrayConverter))]
        public byte[] Payload { get; set; } = [];
    }

    public sealed class Base64TextByteArrayConverter : JsonConverter<byte[]>
    {
        public override bool HandleNull => true;

        public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.TokenType == JsonTokenType.Null
                ? null
                : Convert.FromBase64String(reader.GetString() ?? throw new JsonException("Expected a base64 string."));

        public override void Write(Utf8JsonWriter writer, byte[]? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStringValue(Convert.ToBase64String(value));
        }
    }
}
