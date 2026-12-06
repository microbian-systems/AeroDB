using AeroDB.Sable;
using AeroDB.Sable.Metadata;
using Dahomey.Cbor.Attributes;
using Shouldly;
using SurrealDb.Net.Models;
using System.Text.Json.Serialization;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Keeps source-generated metadata in parity with SchemaManager's runtime
/// fallback for unsigned 32-bit values that fit SurrealDB's integer domain.
/// </summary>
public sealed class UnsignedIntegerGeneratedSchemaTests
{
    [Test]
    public void Generated_metadata_maps_uint_and_primitive_uint_collections_without_flexibility()
    {
        var metadata = MetadataRegistry.TryGet<UnsignedIntegerGeneratedSchemaDocument>()
            .ShouldNotBeNull();
        var fields = metadata.Fields.ShouldNotBeNull();

        fields.Single(field => field.Name == nameof(UnsignedIntegerGeneratedSchemaDocument.SignCount))
            .SurrealType.ShouldBe("int");
        fields.Single(field => field.Name == nameof(UnsignedIntegerGeneratedSchemaDocument.OptionalSignCount))
            .SurrealType.ShouldBe("option<int>");

        var array = fields.Single(field => field.Name == nameof(UnsignedIntegerGeneratedSchemaDocument.SignCountArray));
        array.SurrealType.ShouldBe("option<array>");
        array.IsFlexible.ShouldBeFalse();

        var list = fields.Single(field => field.Name == nameof(UnsignedIntegerGeneratedSchemaDocument.SignCountList));
        list.SurrealType.ShouldBe("option<array>");
        list.IsFlexible.ShouldBeFalse();
    }

    [Test]
    public async Task Generated_uint_schema_is_strict_and_round_trips_uint_boundaries()
    {
        var document = new UnsignedIntegerGeneratedSchemaDocument
        {
            Id = 7021,
            Label = "generated-uint-boundaries",
            SignCount = uint.MaxValue,
            OptionalSignCount = uint.MaxValue - 1,
            SignCountArray = [0u, uint.MaxValue],
            SignCountList = [1u, uint.MaxValue - 2],
            CredentialId = [0, 1, 127, 128, 255]
        };

        await using var store = await CreateStoreAsync();
        await AssertStrictSchemaAsync(store);

        await using (var write = await store.OpenSessionAsync(
            new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        await AssertNativeStorageTypesAsync(store, document.Id);

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<UnsignedIntegerGeneratedSchemaDocument>()
            .Where(candidate => candidate.Id == document.Id)
            .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.SignCount.ShouldBe(uint.MaxValue);
        loaded.OptionalSignCount.ShouldBe(uint.MaxValue - 1);
        loaded.SignCountArray.ShouldBe([0u, uint.MaxValue]);
        loaded.SignCountList.ShouldBe([1u, uint.MaxValue - 2]);
        loaded.CredentialId.ShouldBe(document.CredentialId);
    }

    [Test]
    public async Task Generated_uint_schema_preserves_null_nullable_uint()
    {
        var document = new UnsignedIntegerGeneratedSchemaDocument
        {
            Id = 7022,
            Label = "generated-uint-null",
            SignCount = 0,
            OptionalSignCount = null,
            SignCountArray = [],
            SignCountList = [],
            CredentialId = [42]
        };

        await using var store = await CreateStoreAsync();
        await AssertStrictSchemaAsync(store);

        await using (var write = await store.OpenSessionAsync(
            new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        await AssertNativeStorageTypesAsync(store, document.Id);

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<UnsignedIntegerGeneratedSchemaDocument>()
            .Where(candidate => candidate.Id == document.Id)
            .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.OptionalSignCount.ShouldBeNull();
        loaded.SignCountArray.ShouldBeEmpty();
        loaded.SignCountList.ShouldBeEmpty();
    }

    private static Task<IDocumentStore> CreateStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
            options.Schema.For<UnsignedIntegerGeneratedSchemaDocument>()
                .TableName("unsigned_integer_generated_schema")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict));

    private static async Task AssertStrictSchemaAsync(IDocumentStore store)
    {
        var response = await store.Client.RawQuery(
            "INFO FOR TABLE unsigned_integer_generated_schema;",
            null);
        response.EnsureAllOks();

        var info = response.GetValue<TableInfo>(0).ShouldNotBeNull();
        info.Field("sign_count").ShouldContain("TYPE int");
        info.Field("optional_sign_count").ShouldContain("TYPE none | int");
        info.Field("sign_count_array").ShouldContain("TYPE none | array");
        info.Field("sign_count_list").ShouldContain("TYPE none | array");
        info.Field("credential_id").ShouldContain("TYPE none | bytes");

        info.Field("sign_count").ShouldNotContain("TYPE object");
        info.Field("optional_sign_count").ShouldNotContain("TYPE object");
        info.Field("sign_count_array").ShouldNotContain("array<object>");
        info.Field("sign_count_list").ShouldNotContain("array<object>");
    }

    private static async Task AssertNativeStorageTypesAsync(IDocumentStore store, long id)
    {
        var response = await store.Client.RawQuery(
            """
            SELECT VALUE [
                type::is_int(sign_count),
                optional_sign_count = NONE OR type::is_int(optional_sign_count),
                type::is_array(sign_count_array),
                type::is_int(sign_count_array[0]) OR array::len(sign_count_array) = 0,
                type::is_array(sign_count_list),
                type::is_int(sign_count_list[0]) OR array::len(sign_count_list) = 0,
                type::is_bytes(credential_id)
            ]
            FROM unsigned_integer_generated_schema
            WHERE id = $id;
            """,
            new Dictionary<string, object?>
            {
                ["id"] = RecordId.From("unsigned_integer_generated_schema", id)
            });
        response.EnsureAllOks();

        var nativeShape = (response.GetValue<List<bool[]>>(0) ?? [])
            .ShouldHaveSingleItem();
        nativeShape.ShouldBe([true, true, true, true, true, true, true]);
    }

    private sealed class TableInfo
    {
        [CborProperty("fields")]
        [JsonPropertyName("fields")]
        public Dictionary<string, string> Fields { get; set; } = [];

        public string Field(string name) =>
            Fields.TryGetValue(name, out var definition)
                ? definition
                : throw new ShouldAssertException($"Expected INFO FOR TABLE to contain field '{name}'.");
    }
}

public sealed class UnsignedIntegerGeneratedSchemaDocument : SableDocument<long>
{
    public string Label { get; set; } = string.Empty;
    public uint SignCount { get; set; }
    public uint? OptionalSignCount { get; set; }
    public uint[] SignCountArray { get; set; } = [];
    public List<uint> SignCountList { get; set; } = [];
    public byte[] CredentialId { get; set; } = [];
}
