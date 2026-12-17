using AeroDB.Sable;
using Dahomey.Cbor.Attributes;
using Shouldly;
using System.Text.Json.Serialization;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression coverage for the reflection fallback used by ordinary POCOs.
/// Unsigned 32-bit values fit SurrealDB's signed integer representation and
/// must therefore be modeled as ints instead of unconstrained objects.
/// </summary>
public sealed class UnsignedIntegerSchemaInferenceTests
{
    [Test]
    public async Task Strict_schema_for_ordinary_poco_maps_uint_members_to_int_and_round_trips_them()
    {
        var document = new UnsignedIntegerPoco
        {
            Id = "unsigned-boundaries",
            Label = "strict-uint",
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

        await AssertNativeStorageTypesAsync(store, document.Label);

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<UnsignedIntegerPoco>()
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
    public async Task Strict_schema_for_ordinary_poco_preserves_null_nullable_uint()
    {
        var document = new UnsignedIntegerPoco
        {
            Id = "unsigned-null",
            Label = "nullable-uint",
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

        await AssertNativeStorageTypesAsync(store, document.Label);

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<UnsignedIntegerPoco>()
            .Where(candidate => candidate.Id == document.Id)
            .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.OptionalSignCount.ShouldBeNull();
        loaded.SignCountArray.ShouldBeEmpty();
        loaded.SignCountList.ShouldBeEmpty();
    }

    private static Task<IDocumentStore> CreateStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
            options.Schema.For<UnsignedIntegerPoco>()
                .TableName("unsigned_integer_schema_inference")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict));

    private static async Task AssertStrictSchemaAsync(IDocumentStore store)
    {
        var response = await store.Client.RawQuery(
            "INFO FOR TABLE unsigned_integer_schema_inference;",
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

    private static async Task AssertNativeStorageTypesAsync(IDocumentStore store, string label)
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
            FROM unsigned_integer_schema_inference
            WHERE label = $label;
            """,
            new Dictionary<string, object?> { ["label"] = label });
        response.EnsureAllOks();

        var nativeShape = (response.GetValue<List<bool[]>>(0) ?? [])
            .ShouldHaveSingleItem();
        nativeShape.ShouldBe([true, true, true, true, true, true, true]);
    }

    private sealed class UnsignedIntegerPoco
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public uint SignCount { get; set; }
        public uint? OptionalSignCount { get; set; }
        public uint[] SignCountArray { get; set; } = [];
        public List<uint> SignCountList { get; set; } = [];
        public byte[] CredentialId { get; set; } = [];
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
