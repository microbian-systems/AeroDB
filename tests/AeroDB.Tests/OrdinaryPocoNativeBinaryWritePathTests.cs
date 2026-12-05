using System.Text.Json;
using AeroDB.Sable;
using Shouldly;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression coverage for every public Sable write path that accepts an ordinary
/// POCO. Binary values must remain SurrealDB <c>bytes</c>, rather than becoming
/// JSON base64 text, numeric arrays, or a CLR type name.
/// </summary>
[NotInParallel]
public sealed class OrdinaryPocoNativeBinaryWritePathTests
{
    [Test]
    public async Task Store_with_explicit_identity_preserves_root_nested_collection_dictionary_empty_and_null_binary_values()
    {
        var document = CreateDocument("store-explicit", "store-explicit-id");

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, document.Label);
        var loaded = await LoadByLabelAsync(store, document.Label);
        AssertDocumentBinaryValues(loaded, document);
    }

    [Test]
    public async Task StoreObjects_preserves_binary_values_for_ordinary_pocos()
    {
        var document = CreateDocument("store-objects", "store-objects-id");

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.StoreObjects([document]);
            await write.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, document.Label);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, document.Label), document);
    }

    [Test]
    public async Task Insert_and_InsertObjects_preserve_binary_values_for_ordinary_pocos()
    {
        var typedDocument = CreateDocument("insert-typed", "insert-typed-id");
        var objectDocument = CreateDocument("insert-objects", "insert-objects-id");

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Insert(typedDocument);
            write.InsertObjects([objectDocument]);
            await write.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, typedDocument.Label);
        await AssertNativeBinaryShapeAsync(store, objectDocument.Label);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, typedDocument.Label), typedDocument);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, objectDocument.Label), objectDocument);
    }

    [Test]
    public async Task Update_preserves_replaced_binary_values_for_ordinary_pocos()
    {
        var document = CreateDocument("update", "update-id");

        await using var store = await CreateStoreAsync();
        await using (var create = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            create.Store(document);
            await create.SaveChangesAsync();
        }

        var replacement = new byte[] { 9, 8, 7, 6 };
        document.RootBytes = replacement;
        document.Payload.Binary = replacement;
        document.BinaryList = [replacement];
        document.BinaryByName = new Dictionary<string, byte[]> { ["alpha"] = replacement };

        await using (var update = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            update.Update(document);
            await update.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, document.Label);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, document.Label), document);
    }

    [Test]
    public async Task BulkInsertAsync_preserves_binary_values_for_ordinary_pocos()
    {
        var first = CreateDocument("bulk-first", "bulk-first-id");
        var second = CreateDocument("bulk-second", "bulk-second-id");

        await using var store = await CreateStoreAsync();
        await using var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        var inserted = await write.BulkInsertAsync([first, second], batchSize: 1);

        inserted.ShouldBe(2);
        await AssertNativeBinaryShapeAsync(store, first.Label);
        await AssertNativeBinaryShapeAsync(store, second.Label);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, first.Label), first);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, second.Label), second);
    }

    [Test]
    public async Task Patch_set_preserves_a_native_binary_value()
    {
        var document = CreateDocument("patch", "patch-id");
        var replacement = new byte[] { 10, 20, 30, 40 };

        await using var store = await CreateStoreAsync();
        await using (var create = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            create.Store(document);
            await create.SaveChangesAsync();
        }

        await using (var patch = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            patch.Patch<WritePathBinaryPoco>(document.Id)
                .Set(candidate => candidate.RootBytes, replacement);
            await patch.SaveChangesAsync();
        }

        document.RootBytes = replacement;
        await AssertNativeBinaryShapeAsync(store, document.Label);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, document.Label), document);
    }

    [Test]
    public async Task Json_round_tripped_poco_then_Store_preserves_native_binary_values()
    {
        var source = CreateDocument("json-roundtrip", "json-roundtrip-id");
        var json = JsonSerializer.Serialize(source);
        var received = JsonSerializer.Deserialize<WritePathBinaryPoco>(json)
            .ShouldNotBeNull();

        received.RootBytes.ShouldBe(source.RootBytes);
        received.Payload.Binary.ShouldBe(source.Payload.Binary);
        received.BinaryList.ShouldBe(source.BinaryList);
        received.BinaryByName["alpha"].ShouldBe(source.BinaryByName["alpha"]);

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(received);
            await write.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, received.Label);
        AssertDocumentBinaryValues(await LoadByLabelAsync(store, received.Label), source);
    }

    [Test]
    public async Task Store_preserves_non_binary_ordinary_poco_fields()
    {
        var document = new WritePathPlainPoco
        {
            Id = "plain-control-id",
            Label = "plain-control",
            Sequence = 73,
            Enabled = true,
            Payload = new WritePathPlainPayload { Note = "ordinary metadata" }
        };

        await using var store = await CreatePlainStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<WritePathPlainPoco>()
                .Where(candidate => candidate.Label == document.Label)
                .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.Id.ShouldBe(document.Id);
        loaded.Sequence.ShouldBe(document.Sequence);
        loaded.Enabled.ShouldBeTrue();
        loaded.Payload.Note.ShouldBe(document.Payload.Note);
    }

    private static WritePathBinaryPoco CreateDocument(string label, string id) => new()
    {
        Id = id,
        Label = label,
        RootBytes = [0, 1, 127, 128, 255],
        OptionalBytes = null,
        Payload = new WritePathBinaryPayload { Binary = [42, 43, 44], Note = "nested" },
        BinaryList = [[51, 52, 53]],
        BinaryByName = new Dictionary<string, byte[]> { ["alpha"] = [61, 62, 63] }
    };

    private static Task<IDocumentStore> CreateStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
            options.Schema.For<WritePathBinaryPoco>()
                .TableName("ordinary_poco_binary_write_path")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict));

    private static Task<IDocumentStore> CreatePlainStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
            options.Schema.For<WritePathPlainPoco>()
                .TableName("ordinary_poco_plain_write_path")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict));

    private static async Task<WritePathBinaryPoco> LoadByLabelAsync(IDocumentStore store, string label)
    {
        await using var read = await store.QuerySessionAsync();
        return (await read.Query<WritePathBinaryPoco>()
                .Where(candidate => candidate.Label == label)
                .ToListAsync())
            .ShouldHaveSingleItem();
    }

    private static async Task AssertNativeBinaryShapeAsync(IDocumentStore store, string label)
    {
        var response = await store.Client.RawQuery(
            """
            SELECT VALUE [
                type::is_bytes(root_bytes),
                type::is_bytes(payload.binary),
                type::is_bytes(binary_list[0]),
                type::is_bytes(binary_by_name.alpha),
                optional_bytes = NONE
            ]
            FROM ordinary_poco_binary_write_path
            WHERE label = $label;
            """,
            new Dictionary<string, object?> { ["label"] = label });
        response.EnsureAllOks();

        var nativeShape = (response.GetValue<List<bool[]>>(0) ?? [])
            .ShouldHaveSingleItem();
        nativeShape.ShouldBe([true, true, true, true, true]);
    }

    private static void AssertDocumentBinaryValues(
        WritePathBinaryPoco actual,
        WritePathBinaryPoco expected)
    {
        actual.Id.ShouldBe(expected.Id);
        actual.RootBytes.ShouldBe(expected.RootBytes);
        actual.OptionalBytes.ShouldBeNull();
        actual.Payload.Binary.ShouldBe(expected.Payload.Binary);
        actual.Payload.Note.ShouldBe(expected.Payload.Note);
        actual.BinaryList.ShouldHaveSingleItem().ShouldBe(expected.BinaryList.ShouldHaveSingleItem());
        actual.BinaryByName["alpha"].ShouldBe(expected.BinaryByName["alpha"]);
    }

    private sealed class WritePathBinaryPoco
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public byte[] RootBytes { get; set; } = [];
        public byte[]? OptionalBytes { get; set; }
        public WritePathBinaryPayload Payload { get; set; } = new();
        public List<byte[]> BinaryList { get; set; } = [];
        public Dictionary<string, byte[]> BinaryByName { get; set; } = [];
    }

    private sealed class WritePathBinaryPayload
    {
        public byte[] Binary { get; set; } = [];
        public string Note { get; set; } = string.Empty;
    }

    private sealed class WritePathPlainPoco
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public int Sequence { get; set; }
        public bool Enabled { get; set; }
        public WritePathPlainPayload Payload { get; set; } = new();
    }

    private sealed class WritePathPlainPayload
    {
        public string Note { get; set; } = string.Empty;
    }
}
