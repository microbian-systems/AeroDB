using AeroDB.Sable;
using Dahomey.Cbor.Attributes;
using System.Text.Json.Serialization;
using TUnit.Core;

namespace AeroDB.Tests;

public class QueryAndViewRegressionAuditTests
{
    [Test]
    public async Task Ungrouped_aggregate_returns_one_filtered_total_not_a_database_error()
    {
        await using var store = await SeedAsync();
        await using var session = await store.QuerySessionAsync();

        var results = await Queryable.Where(session.Query<RawViewOrder>(), item => item.Amount > 5)
            .AggregateQuery(builder => builder.Count().As("cnt").Sum(item => item.Amount).As("total"))
            .ToListAsync<AuditTotals>();

        results.Count.ShouldBe(1);
        results[0].Count.ShouldBe(1);
        results[0].Total.ShouldBe(10);
    }

    [Test]
    public async Task Explicit_grouping_is_preserved()
    {
        await using var store = await SeedAsync();
        await using var session = await store.QuerySessionAsync();

        var results = await session.Query<RawViewOrder>()
            .AggregateQuery(builder => builder.Field(item => item.Category).Count().As("cnt").Sum(item => item.Amount).As("total")
                .GroupBy(item => item.Category))
            .ToListAsync<AuditTotals>();

        results.Count.ShouldBe(1);
        results[0].Count.ShouldBe(2);
        results[0].Total.ShouldBe(15);
    }

    [Test]
    public async Task Field_only_projection_keeps_individual_rows()
    {
        await using var store = await SeedAsync();
        await using var session = await store.QuerySessionAsync();

        var results = await session.Query<RawViewOrder>()
            .AggregateQuery(builder => builder.Field(item => item.Amount).As("total"))
            .ToListAsync<AuditTotals>();

        results.Select(item => item.Total).Order().ToArray().ShouldBe(new decimal[] { 5, 10 });
    }

    [Test]
    public async Task Invalid_view_definition_is_reported_before_a_later_missing_table_read()
    {
        await using var store = await SeedAsync();
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        var raw = ((InternalSessionBase)session).Session;
        var view = new ViewDefinition<RawViewOrder>("invalid_audit_view")
            .RawView("SELECT product, amount FROM raw_view_order WHERE category = 'food'");

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => new SchemaManager().EnsureViewAsync(raw, view));

        error.Message.ShouldContain("invalid_audit_view");
    }

    [Test]
    public async Task Count_without_explicit_grouping_returns_one_total()
    {
        await using var store = await SeedAsync();
        await using var session = await store.QuerySessionAsync();

        var results = await session.Query<RawViewOrder>()
            .AggregateQuery(builder => builder.Count().As("cnt"))
            .ToListAsync<AuditTotals>();

        results.Count.ShouldBe(1);
        results[0].Count.ShouldBe(2);
    }

    [Test]
    public async Task Ungrouped_numeric_aggregates_return_totals_and_extrema()
    {
        await using var store = await SeedAsync();
        await using var session = await store.QuerySessionAsync();

        var results = await session.Query<RawViewOrder>()
            .AggregateQuery(builder => builder.Sum(item => item.Amount).As("total")
                .Min(item => item.Amount).As("minimum")
                .Max(item => item.Amount).As("maximum")
                .Average(item => item.Amount).As("average"))
            .ToListAsync<AuditTotals>();

        results.Count.ShouldBe(1);
        results[0].Total.ShouldBe(15);
        results[0].Minimum.ShouldBe(5);
        results[0].Maximum.ShouldBe(10);
        results[0].Average.ShouldBe(7.5m);
    }

    [Test]
    public async Task Valid_projection_view_preserves_ids_and_filter_results()
    {
        await using var store = await SeedAsync();
        await using var writer = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        var view = new ViewDefinition<RawViewOrder>("valid_audit_view")
            .RawView("SELECT id, product, amount FROM raw_view_order WHERE category = 'food'");
        await new SchemaManager().EnsureViewAsync(((InternalSessionBase)writer).Session, view);
        await using var reader = await store.QuerySessionAsync();

        var results = await reader.View<RawViewOrder>("valid_audit_view")
            .Where(item => item.Amount > 5).ToListAsync();

        results.Count.ShouldBe(1);
        results[0].Product.ShouldBe("Apple");
        results[0].Amount.ShouldBe(10);
        results[0].Id.ShouldNotBeNull();
    }

    private static async Task<IDocumentStore> SeedAsync()
    {
        var store = await TestHarness.CreateStoreAsync();
        try
        {
            await using var writer = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
            var response = await ((InternalSessionBase)writer).Session.RawQuery(
                "DEFINE TABLE raw_view_order SCHEMALESS;" +
                "CREATE raw_view_order:apple CONTENT { product: 'Apple', amount: 10, category: 'food' };" +
                "CREATE raw_view_order:banana CONTENT { product: 'Banana', amount: 5, category: 'food' };");
            response.EnsureAllOks();
            return store;
        }
        catch
        {
            await store.DisposeAsync();
            throw;
        }
    }

    public class AuditTotals
    {
        [CborProperty("cnt"), JsonPropertyName("cnt")]
        public long Count { get; set; }

        [CborProperty("total"), JsonPropertyName("total")]
        public decimal Total { get; set; }

        [CborProperty("minimum"), JsonPropertyName("minimum")]
        public decimal Minimum { get; set; }

        [CborProperty("maximum"), JsonPropertyName("maximum")]
        public decimal Maximum { get; set; }

        [CborProperty("average"), JsonPropertyName("average")]
        public decimal Average { get; set; }
    }
}
