using AeroDB.Sable;
using Shouldly;
using SurrealDb.Net.Models;
using System.Text.Json.Serialization;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Covers byte preservation in remaining relationship and collection-patch paths.
/// Each patch fixture is created with parameter-bound native bytes rather than a
/// Sable document write, so a failing assertion identifies the patch operation.
/// </summary>
[NotInParallel]
public sealed class NativeBinaryReadOnlyRelationshipAndPatchOperationTests
{
    [Test]
    public async Task IRecord_with_read_only_mapped_relationship_preserves_record_link_and_native_bytes_without_computed_field()
    {
        var target = new NativeBinaryReadOnlyRelationTarget
        {
            Id = RecordId.From("native_binary_read_only_target", "target-id"),
            Name = "target"
        };
        var owner = new NativeBinaryReadOnlyRelationOwner
        {
            Id = RecordId.From("native_binary_read_only_owner", "owner-id"),
            Label = "owner",
            Payload = [91, 92, 93]
        };
        owner.Link(target);

        await using var store = await TestHarness.CreateStoreAsync(options =>
        {
            options.Schema.For<NativeBinaryReadOnlyRelationTarget>()
                .TableName("native_binary_read_only_target")
                .SetSchemaMode(SchemaMode.Flexible);
            var mapping = options.Schema.For<NativeBinaryReadOnlyRelationOwner>()
                .TableName("native_binary_read_only_owner")
                .SetSchemaMode(SchemaMode.Flexible);
            mapping.HasOne(document => document.Customer).Optional();
        });
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(target);
            write.Store(owner);
            await write.SaveChangesAsync();
        }

        var response = await store.Client.RawQuery(
            "SELECT VALUE [type::is_bytes(payload), type::is_record(customer), customer = type::record('native_binary_read_only_target', $targetId), computed = NONE] FROM native_binary_read_only_owner WHERE label = $label;",
            new Dictionary<string, object?>
            {
                ["label"] = owner.Label,
                ["targetId"] = "target-id"
            });
        response.EnsureAllOks();
        (response.GetValue<List<bool[]>>(0) ?? []).ShouldHaveSingleItem()
            .ShouldBe([true, true, true, true]);
    }

    [Test]
    public async Task AppendIfNotExists_suppresses_duplicate_native_binary_values()
    {
        await using var store = await CreatePatchStoreAsync();
        await SeedPatchDocumentAsync(store, "append", "append-id", [1, 2]);

        await ApplyPatchAsync(store, "append-id", patch =>
            patch.AppendIfNotExists(document => document.BinaryList, new byte[] { 3, 4 }));
        await AssertPatchBytesAsync(store, "append", [1, 2], [3, 4]);

        await ApplyPatchAsync(store, "append-id", patch =>
            patch.AppendIfNotExists(document => document.BinaryList, new byte[] { 3, 4 }));
        await AssertPatchBytesAsync(store, "append", [1, 2], [3, 4]);
    }

    [Test]
    public async Task InsertIfNotExists_suppresses_duplicate_native_binary_values()
    {
        await using var store = await CreatePatchStoreAsync();
        await SeedPatchDocumentAsync(store, "insert", "insert-id", [10, 11]);

        await ApplyPatchAsync(store, "insert-id", patch =>
            patch.InsertIfNotExists(document => document.BinaryList, new byte[] { 12, 13 }, index: 0));
        await AssertPatchBytesAsync(store, "insert", [12, 13], [10, 11]);

        await ApplyPatchAsync(store, "insert-id", patch =>
            patch.InsertIfNotExists(document => document.BinaryList, new byte[] { 12, 13 }, index: 0));
        await AssertPatchBytesAsync(store, "insert", [12, 13], [10, 11]);
    }

    [Test]
    public async Task Remove_eliminates_only_the_matching_native_binary_value()
    {
        await using var store = await CreatePatchStoreAsync();
        await SeedPatchDocumentAsync(store, "remove", "remove-id", [20, 21], [22, 23], [24, 25]);

        await ApplyPatchAsync(store, "remove-id", patch =>
            patch.Remove(document => document.BinaryList, new byte[] { 22, 23 }));

        await AssertPatchBytesAsync(store, "remove", [20, 21], [24, 25]);
    }

    private static Task<IDocumentStore> CreatePatchStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
            options.Schema.For<NativeBinaryPatchOperationPoco>()
                .TableName("native_binary_patch_operation")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict));

    private static async Task SeedPatchDocumentAsync(
        IDocumentStore store,
        string label,
        string id,
        params byte[][] values)
    {
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        await session.ExecuteSqlAsync(
            "CREATE type::record('native_binary_patch_operation', $p1) CONTENT { label: $p2, binary_list: $p3 };",
            id,
            label,
            values.ToList());
    }

    private static async Task ApplyPatchAsync(
        IDocumentStore store,
        string id,
        Func<IPatchExpression<NativeBinaryPatchOperationPoco>, IPatchExpression<NativeBinaryPatchOperationPoco>> configure)
    {
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        configure(session.Patch<NativeBinaryPatchOperationPoco>(id));
        await session.SaveChangesAsync();
    }

    private static async Task AssertPatchBytesAsync(
        IDocumentStore store,
        string label,
        params byte[][] expected)
    {
        var nativeChecks = string.Join(
            ", ",
            Enumerable.Range(0, expected.Length)
                .Select(index => $"type::is_bytes(binary_list[{index}])"));
        var response = await store.Client.RawQuery(
            $"SELECT VALUE [{nativeChecks}] FROM native_binary_patch_operation WHERE label = $label;",
            new Dictionary<string, object?> { ["label"] = label });
        response.EnsureAllOks();
        (response.GetValue<List<bool[]>>(0) ?? []).ShouldHaveSingleItem()
            .ShouldBe(Enumerable.Repeat(true, expected.Length).ToArray());

        await using var read = await store.QuerySessionAsync();
        var typed = (await read.Query<NativeBinaryPatchOperationPoco>()
                .Where(document => document.Label == label)
                .ToListAsync())
            .ShouldHaveSingleItem();
        typed.BinaryList.ShouldBe(expected);
    }
}

public sealed class NativeBinaryReadOnlyRelationTarget : Record
{
    public string Name { get; set; } = string.Empty;
}

public sealed class NativeBinaryReadOnlyRelationOwner : Record
{
    private NativeBinaryReadOnlyRelationTarget? _customer;

    public string Label { get; set; } = string.Empty;
    public byte[] Payload { get; set; } = [];
    [JsonIgnore]
    public NativeBinaryReadOnlyRelationTarget? Customer => _customer;
    public string Computed => $"{Label}:computed";

    public void Link(NativeBinaryReadOnlyRelationTarget customer) => _customer = customer;
}

public sealed class NativeBinaryPatchOperationPoco
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<byte[]> BinaryList { get; set; } = [];
}
