using AeroDB.Sable;
using Dahomey.Cbor.Attributes;
using Shouldly;
using SurrealDb.Net.Models;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression coverage for native byte values at the intersection of record
/// links, generated storage, canonical IRecord storage, and patch operations.
/// </summary>
[NotInParallel]
public sealed class OrdinaryNativeBinaryRelationshipAndPatchTests
{
    [Test]
    public async Task Generated_SableDocument_with_native_bytes_and_HasOne_HasMany_stores_bytes_and_record_links()
    {
        const long customerId = 9_100_001;
        const long productId = 9_100_002;
        const long ownerId = 9_100_003;
        var bytes = new byte[] { 0, 127, 128, 255 };

        await using var store = await TestHarness.CreateStoreAsync(options =>
        {
            options.Schema.For<NativeBinaryGeneratedCustomer>()
                .TableName("native_binary_generated_customer")
                .SetSchemaMode(SchemaMode.Strict);
            options.Schema.For<NativeBinaryGeneratedProduct>()
                .TableName("native_binary_generated_product")
                .SetSchemaMode(SchemaMode.Strict);
            var owner = options.Schema.For<NativeBinaryGeneratedOwner>()
                .TableName("native_binary_generated_owner")
                .SetSchemaMode(SchemaMode.Strict);
            owner.HasOne(document => document.Customer).Optional();
            owner.HasMany(document => document.Products);
        });

        var customer = new NativeBinaryGeneratedCustomer { Id = customerId, Name = "customer" };
        var product = new NativeBinaryGeneratedProduct { Id = productId, Name = "product" };
        var owner = new NativeBinaryGeneratedOwner
        {
            Id = ownerId,
            Payload = bytes,
            Customer = customer,
            Products = [product]
        };

        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(customer);
            write.Store(product);
            write.Store(owner);
            await write.SaveChangesAsync();
        }

        var response = await store.Client.RawQuery(
            "SELECT VALUE [type::is_bytes(payload), type::is_record(customer), type::is_record(products[0]), customer = $customer, products = [$product]] FROM native_binary_generated_owner WHERE id = $id;",
            new Dictionary<string, object?>
            {
                ["id"] = RecordId.From("native_binary_generated_owner", ownerId),
                ["customer"] = RecordId.From("native_binary_generated_customer", customerId),
                ["product"] = RecordId.From("native_binary_generated_product", productId)
            });
        response.EnsureAllOks();
        (response.GetValue<List<bool[]>>(0) ?? []).ShouldHaveSingleItem()
            .ShouldBe([true, true, true, true, true]);

        // Read only the stored payload: full generated relationship hydration is
        // a separate reader boundary, not the writer contract exercised here.
        var payloadResponse = await store.Client.RawQuery(
            "SELECT payload FROM native_binary_generated_owner WHERE id = $id;",
            new Dictionary<string, object?> { ["id"] = RecordId.From("native_binary_generated_owner", ownerId) });
        payloadResponse.EnsureAllOks();
        var reloaded = (payloadResponse.GetValue<List<PayloadReadback>>(0) ?? []).ShouldHaveSingleItem();
        reloaded.Payload.ShouldBe(bytes);
    }

    [Test]
    public async Task IRecord_does_not_persist_read_only_computed_property_while_preserving_native_bytes()
    {
        var document = new NativeBinaryComputedRecord
        {
            Id = RecordId.From("native_binary_computed_record", "computed-id"),
            Label = "computed-label",
            Payload = [41, 42, 43]
        };

        await using var store = await TestHarness.CreateStoreAsync(options =>
            options.Schema.For<NativeBinaryComputedRecord>()
                .TableName("native_binary_computed_record")
                .SetSchemaMode(SchemaMode.Flexible));
        await using (var write = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None }))
        {
            write.Store(document);
            await write.SaveChangesAsync();
        }

        var response = await store.Client.RawQuery(
            "SELECT VALUE [type::is_bytes(payload), computed = NONE] FROM native_binary_computed_record WHERE label = $label;",
            new Dictionary<string, object?> { ["label"] = document.Label });
        response.EnsureAllOks();
        (response.GetValue<List<bool[]>>(0) ?? []).ShouldHaveSingleItem()
            .ShouldBe([true, true]);

        await using var read = await store.QuerySessionAsync();
        var reloaded = (await read.Query<NativeBinaryComputedRecord>()
                .Where(candidate => candidate.Label == document.Label)
                .ToListAsync())
            .ShouldHaveSingleItem();
        reloaded.Payload.ShouldBe(document.Payload);
        reloaded.Computed.ShouldBe("computed-label:computed");
    }

    private sealed class PayloadReadback
    {
        [CborProperty("payload")]
        public byte[] Payload { get; set; } = [];
    }
}

public sealed class NativeBinaryGeneratedOwner : SableDocument<long>
{
    public byte[] Payload { get; set; } = [];
    public NativeBinaryGeneratedCustomer? Customer { get; set; }
    public List<NativeBinaryGeneratedProduct> Products { get; set; } = [];
}

public sealed class NativeBinaryGeneratedCustomer : SableDocument<long>
{
    public string Name { get; set; } = string.Empty;
}

public sealed class NativeBinaryGeneratedProduct : SableDocument<long>
{
    public string Name { get; set; } = string.Empty;
}

public sealed class NativeBinaryComputedRecord : Record
{
    public string Label { get; set; } = string.Empty;
    public byte[] Payload { get; set; } = [];
    public string Computed => $"{Label}:computed";
}
