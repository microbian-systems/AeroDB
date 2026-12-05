using AeroDB.Sable;
using Shouldly;
using SurrealDb.Net.Models;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Covers ordinary-object binary persistence through write paths whose setup must
/// not itself use <see cref="IDocumentSession.Store{T}(T)"/>.  Each test seeds
/// native bytes directly, so a failure identifies the path under test.
/// </summary>
[NotInParallel]
public sealed class OrdinaryPocoNativeBinaryRemainingWritePathTests
{
    [Test]
    public async Task UpdateExpectedVersion_preserves_replaced_native_binary_values()
    {
        await using var store = await CreateStoreAsync();
        await SeedAsync(store, "expected-version", "expected-version-id", [1, 2, 3], version: 1);

        await using (var update = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            var document = (await update.LoadAsync<RemainingBinaryPoco>("expected-version-id"))
                .ShouldNotBeNull();
            document.RootBytes = [4, 5, 6, 255];
            document.BinaryList = [[7, 8, 9]];

            update.UpdateExpectedVersion(document, expectedVersion: 1);
            await update.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, "expected-version", [4, 5, 6, 255], [7, 8, 9]);
    }

    [Test]
    public async Task Dirty_tracked_update_preserves_replaced_native_binary_values()
    {
        await using var store = await CreateStoreAsync();
        await SeedAsync(store, "dirty-update", "dirty-update-id", [10, 11, 12], version: 1);

        await using (var update = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.DirtyTracking }))
        {
            var document = (await update.LoadAsync<RemainingBinaryPoco>("dirty-update-id"))
                .ShouldNotBeNull();
            update.Store(document);
            document.RootBytes = [13, 14, 15, 255];
            document.BinaryList = [[16, 17, 18]];
            await update.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, "dirty-update", [13, 14, 15, 255], [16, 17, 18]);
    }

    [Test]
    public async Task Deferred_and_immediate_patch_preserve_native_binary_values()
    {
        await using var store = await CreateStoreAsync();
        await SeedAsync(store, "deferred-patch", "deferred-patch-id", [20, 21], version: 1);
        await SeedAsync(store, "immediate-patch", "immediate-patch-id", [22, 23], version: 1);

        await using (var deferred = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            deferred.Patch<RemainingBinaryPoco>("deferred-patch-id")
                .Set(document => document.RootBytes, new byte[] { 24, 25, 26 })
                .Set(document => document.BinaryList, new List<byte[]> { new byte[] { 27, 28, 29 } });
            await deferred.SaveChangesAsync();
        }

        await using (var immediate = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            var patch = (PatchExpression<RemainingBinaryPoco>)immediate
                .Patch<RemainingBinaryPoco>("immediate-patch-id");
            patch.Set(document => document.RootBytes, new byte[] { 30, 31, 32 });
            await patch.ApplyAsync();
        }

        await AssertNativeBinaryShapeAsync(store, "deferred-patch", [24, 25, 26], [27, 28, 29]);
        await AssertNativeBinaryShapeAsync(store, "immediate-patch", [30, 31, 32], [22, 23]);
    }

    [Test]
    public async Task Filtered_patch_preserves_native_binary_values_only_for_matching_documents()
    {
        await using var store = await CreateStoreAsync();
        await SeedAsync(store, "filtered-target", "filtered-target-id", [40, 41], version: 1);
        await SeedAsync(store, "filtered-control", "filtered-control-id", [42, 43], version: 1);

        await using (var patch = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            patch.Patch<RemainingBinaryPoco>(document => document.Label == "filtered-target")
                .Set(document => document.RootBytes, new byte[] { 44, 45, 46 });
            await patch.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, "filtered-target", [44, 45, 46], [40, 41]);
        await AssertNativeBinaryShapeAsync(store, "filtered-control", [42, 43], [42, 43]);
    }

    [Test]
    public async Task Patch_append_and_insert_preserve_native_binary_collection_elements()
    {
        await using var store = await CreateStoreAsync();
        await SeedAsync(store, "patch-collection", "patch-collection-id", [50, 51], version: 1);

        await using (var append = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            append.Patch<RemainingBinaryPoco>("patch-collection-id")
                .Append(document => document.BinaryList, new byte[] { 52, 53 });
            await append.SaveChangesAsync();
        }

        await AssertNativeBinaryListAsync(store, "patch-collection", [50, 51], [52, 53]);

        await using (var insert = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            insert.Patch<RemainingBinaryPoco>("patch-collection-id")
                .Insert(document => document.BinaryList, new byte[] { 54, 55 }, index: 0);
            await insert.SaveChangesAsync();
        }

        await AssertNativeBinaryListAsync(store, "patch-collection", [54, 55], [50, 51], [52, 53]);
    }

    [Test]
    public async Task BulkInsertAsync_with_multiple_rows_per_batch_preserves_distinct_native_binary_parameters()
    {
        var documents = new[]
        {
            CreateDocument("bulk-batch-one", "bulk-batch-one-id", [61, 62]),
            CreateDocument("bulk-batch-two", "bulk-batch-two-id", [63, 64]),
            CreateDocument("bulk-batch-three", "bulk-batch-three-id", [65, 66])
        };

        await using var store = await CreateStoreAsync();
        await using var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        (await write.BulkInsertAsync(documents, batchSize: 2)).ShouldBe(3);

        await AssertNativeBinaryShapeAsync(store, "bulk-batch-one", [61, 62], [61, 62]);
        await AssertNativeBinaryShapeAsync(store, "bulk-batch-two", [63, 64], [63, 64]);
        await AssertNativeBinaryShapeAsync(store, "bulk-batch-three", [65, 66], [65, 66]);
    }

    [Test]
    public async Task Insert_with_automatic_identity_preserves_native_binary_values()
    {
        var document = CreateDocument("insert-auto-id", string.Empty, [70, 71, 72]);

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Insert(document);
            await write.SaveChangesAsync();
        }

        await AssertNativeBinaryShapeAsync(store, document.Label, [70, 71, 72], [70, 71, 72]);
    }

    [Test]
    public async Task IRecord_upsert_preserves_native_binary_values()
    {
        var document = new RemainingBinaryRecord
        {
            Id = RecordId.From("ordinary_poco_binary_i_record", "record-upsert-id"),
            Label = "record-upsert",
            RootBytes = [80, 81, 82]
        };

        await using var store = await TestHarness.CreateStoreAsync(options =>
            options.Schema.For<RemainingBinaryRecord>()
                .TableName("ordinary_poco_binary_i_record")
                .SetSchemaMode(SchemaMode.Strict));
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        var response = await store.Client.RawQuery(
            "SELECT VALUE type::is_bytes(root_bytes) FROM ordinary_poco_binary_i_record WHERE label = $label;",
            new Dictionary<string, object?> { ["label"] = document.Label });
        response.EnsureAllOks();
        (response.GetValue<List<bool>>(0) ?? []).ShouldHaveSingleItem().ShouldBeTrue();

        await using var read = await store.QuerySessionAsync();
        var reloaded = (await read.Query<RemainingBinaryRecord>()
                .Where(candidate => candidate.Label == document.Label)
                .ToListAsync())
            .ShouldHaveSingleItem();
        reloaded.RootBytes.ShouldBe(document.RootBytes);
    }

    private static RemainingBinaryPoco CreateDocument(string label, string id, byte[] rootBytes) => new()
    {
        Id = id,
        Label = label,
        RootBytes = rootBytes,
        BinaryList = [rootBytes.ToArray()],
        Version = 1
    };

    private static Task<IDocumentStore> CreateStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
        {
            var mapping = options.Schema.For<RemainingBinaryPoco>()
                .TableName("ordinary_poco_binary_remaining_write_path")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict);
            mapping.UseOptimisticConcurrency = true;
        });

    private static async Task SeedAsync(
        IDocumentStore store,
        string label,
        string id,
        byte[] bytes,
        long version)
    {
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        await session.ExecuteSqlAsync(
            "CREATE type::record('ordinary_poco_binary_remaining_write_path', $p1) CONTENT { label: $p2, root_bytes: $p3, binary_list: [$p4], version: $p5 };",
            id,
            label,
            bytes,
            bytes.ToArray(),
            version);
    }

    private static async Task AssertNativeBinaryShapeAsync(
        IDocumentStore store,
        string label,
        byte[] rootBytes,
        byte[] firstListBytes)
    {
        var response = await store.Client.RawQuery(
            "SELECT VALUE [type::is_bytes(root_bytes), type::is_bytes(binary_list[0])] FROM ordinary_poco_binary_remaining_write_path WHERE label = $label;",
            new Dictionary<string, object?> { ["label"] = label });
        response.EnsureAllOks();

        var flags = (response.GetValue<List<bool[]>>(0) ?? []).ShouldHaveSingleItem();
        flags.ShouldBe([true, true]);

        var typed = await LoadByLabelAsync(store, label);
        typed.RootBytes.ShouldBe(rootBytes);
        typed.BinaryList.ShouldHaveSingleItem().ShouldBe(firstListBytes);
    }

    private static async Task AssertNativeBinaryListAsync(
        IDocumentStore store,
        string label,
        params byte[][] expected)
    {
        var nativeTypeChecks = string.Join(
            ", ",
            Enumerable.Range(0, expected.Length)
                .Select(index => $"type::is_bytes(binary_list[{index}])"));
        var response = await store.Client.RawQuery(
            $"SELECT VALUE [{nativeTypeChecks}] FROM ordinary_poco_binary_remaining_write_path WHERE label = $label;",
            new Dictionary<string, object?> { ["label"] = label });
        response.EnsureAllOks();

        var flags = (response.GetValue<List<bool[]>>(0) ?? []).ShouldHaveSingleItem();
        flags.ShouldBe(Enumerable.Repeat(true, expected.Length).ToArray());

        var typed = await LoadByLabelAsync(store, label);
        typed.BinaryList.ShouldBe(expected);
    }

    private static async Task<RemainingBinaryPoco> LoadByLabelAsync(IDocumentStore store, string label)
    {
        await using var session = await store.QuerySessionAsync();
        return (await session.Query<RemainingBinaryPoco>()
                .Where(candidate => candidate.Label == label)
                .ToListAsync())
            .ShouldHaveSingleItem();
    }

    private sealed class RemainingBinaryPoco : IVersioned
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public byte[] RootBytes { get; set; } = [];
        public List<byte[]> BinaryList { get; set; } = [];
        public long Version { get; set; }
    }

    public sealed class RemainingBinaryRecord : Record
    {
        public string Label { get; set; } = string.Empty;
        public byte[] RootBytes { get; set; } = [];
    }
}
