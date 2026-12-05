using AeroDB.Sable;
using Shouldly;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression coverage for an ordinary POCO whose empty conventional identity
/// causes Sable to create a database-generated record ID.
/// </summary>
public sealed class PocoAutomaticIdentityBinaryTests
{
    [Test]
    public async Task Store_with_no_explicit_identity_round_trips_root_and_nested_binary_values()
    {
        var rootBytes = new byte[] { 0, 1, 127, 128, 255 };
        var nestedBytes = new byte[] { 42, 43, 44 };
        var document = new AutomaticIdentityBinaryPoco
        {
            Label = "root-and-nested",
            RootBytes = rootBytes,
            Payload = new AutomaticIdentityBinaryPayload { Binary = nestedBytes }
        };

        document.Id.ShouldBeEmpty();

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        document.Id.ShouldNotBeNullOrEmpty();
        await AssertNativeBinaryShapeAsync(store, document.Label);

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<AutomaticIdentityBinaryPoco>()
            .Where(candidate => candidate.Label == document.Label)
            .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.Id.ShouldBe(document.Id);
        loaded.RootBytes.ShouldBe(rootBytes);
        loaded.Payload.Binary.ShouldBe(nestedBytes);
    }

    [Test]
    public async Task Store_with_no_explicit_identity_keeps_empty_and_null_binary_values_distinct()
    {
        var document = new AutomaticIdentityBinaryPoco
        {
            Label = "empty-and-null",
            RootBytes = [],
            OptionalBytes = null,
            Payload = new AutomaticIdentityBinaryPayload { Binary = [] }
        };

        await using var store = await CreateStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        document.Id.ShouldNotBeNullOrEmpty();
        await AssertNativeBinaryShapeAsync(store, document.Label);

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<AutomaticIdentityBinaryPoco>()
            .Where(candidate => candidate.Label == document.Label)
            .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.RootBytes.ShouldBeEmpty();
        loaded.OptionalBytes.ShouldBeNull();
        loaded.Payload.Binary.ShouldBeEmpty();
    }

    [Test]
    public async Task Store_with_no_explicit_identity_preserves_non_binary_fields()
    {
        var document = new AutomaticIdentityPlainPoco
        {
            Label = "non-binary-control",
            Sequence = 73,
            IsEnabled = true,
            Payload = new AutomaticIdentityPlainPayload
            {
                Note = "ordinary metadata"
            }
        };

        document.Id.ShouldBeEmpty();

        await using var store = await CreatePlainStoreAsync();
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        document.Id.ShouldNotBeNullOrEmpty();

        await using var read = await store.QuerySessionAsync();
        var loaded = (await read.Query<AutomaticIdentityPlainPoco>()
            .Where(candidate => candidate.Label == document.Label)
            .ToListAsync())
            .ShouldHaveSingleItem();

        loaded.Id.ShouldBe(document.Id);
        loaded.Sequence.ShouldBe(73);
        loaded.IsEnabled.ShouldBeTrue();
        loaded.Payload.Note.ShouldBe("ordinary metadata");
    }

    private static Task<IDocumentStore> CreateStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
            options.Schema.For<AutomaticIdentityBinaryPoco>()
                .TableName("poco_automatic_identity_binary")
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict));

    private static Task<IDocumentStore> CreatePlainStoreAsync() =>
        TestHarness.CreateStoreAsync(options =>
            options.Schema.For<AutomaticIdentityPlainPoco>()
                .Identity(document => document.Id)
                .SetSchemaMode(SchemaMode.Strict));

    private static async Task AssertNativeBinaryShapeAsync(IDocumentStore store, string label)
    {
        var response = await store.Client.RawQuery(
            """
            SELECT VALUE [
                type::is_bytes(root_bytes),
                type::is_bytes(payload.binary),
                optional_bytes = NONE
            ]
            FROM poco_automatic_identity_binary
            WHERE label = $label;
            """,
            new Dictionary<string, object?> { ["label"] = label });
        response.EnsureAllOks();

        var nativeShape = (response.GetValue<List<bool[]>>(0) ?? [])
            .ShouldHaveSingleItem();
        nativeShape.ShouldBe([true, true, true]);
    }

    private sealed class AutomaticIdentityBinaryPoco
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public int Sequence { get; set; }
        public bool IsEnabled { get; set; }
        public byte[] RootBytes { get; set; } = [];
        public byte[]? OptionalBytes { get; set; }
        public AutomaticIdentityBinaryPayload Payload { get; set; } = new();
    }

    private sealed class AutomaticIdentityBinaryPayload
    {
        public byte[] Binary { get; set; } = [];
        public string Note { get; set; } = string.Empty;
    }

    private sealed class AutomaticIdentityPlainPoco
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public int Sequence { get; set; }
        public bool IsEnabled { get; set; }
        public AutomaticIdentityPlainPayload Payload { get; set; } = new();
    }

    private sealed class AutomaticIdentityPlainPayload
    {
        public string Note { get; set; } = string.Empty;
    }
}
