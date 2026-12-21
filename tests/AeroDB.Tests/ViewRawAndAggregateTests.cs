using System.Linq.Expressions;
using AeroDB.Sable;
using Dahomey.Cbor.Attributes;
using SurrealDb.Net.Models;
using SurrealDb.Embedded.InMemory;
using TUnit.Core;

namespace AeroDB.Tests;

// ──────────────────────────────────────────────
// Test entities for raw view + aggregate tests
// ──────────────────────────────────────────────

public class RawViewOrder : Record
{
    public string Product { get; set; } = "";
    public decimal Amount { get; set; }
    public string Category { get; set; } = "";
}

public class RawViewProduct : Record
{
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
}

public class RawViewAggregateResult
{
    [CborProperty("cnt")]
    public long Count { get; set; }

    [CborProperty("total")]
    public decimal Total { get; set; }
}

/// <summary>
/// Tests for Features 1-4: RawView, ViewName, AggregateQueryBuilder, and integration.
/// </summary>
public class ViewRawAndAggregateTests
{
    // ════════════════════════════════════════════════════════════
    //  Section 1 — RawView tests
    // ════════════════════════════════════════════════════════════

    [Test]
    public async Task RawView_ProducesVerbatimSurql()
    {
        var view = new ViewDefinition<RawViewOrder>("custom_view")
            .RawView("SELECT count() AS n, math::sum(amount) AS total FROM raw_view_order WHERE category = 'food'");

        view.BuildSelectSurql().ShouldBe(
            "SELECT count() AS n, math::sum(amount) AS total FROM raw_view_order WHERE category = 'food'");
    }

    [Test]
    public async Task RawView_From_Throws()
    {
        var view = new ViewDefinition<RawViewOrder>("test")
            .RawView("SELECT count() AS n FROM raw_view_order");

        Should.Throw<InvalidOperationException>(() => view.From<RawViewOrder>());
    }

    [Test]
    public async Task RawView_Where_Throws()
    {
        var view = new ViewDefinition<RawViewOrder>("test")
            .RawView("SELECT count() AS n FROM raw_view_order");

        Should.Throw<InvalidOperationException>(() => view.Where(x => x.Amount > 10));
    }

    [Test]
    public async Task RawView_GroupBy_Throws()
    {
        var view = new ViewDefinition<RawViewOrder>("test")
            .RawView("SELECT count() AS n FROM raw_view_order");

        Should.Throw<InvalidOperationException>(() => view.GroupBy(x => x.Category));
    }

    [Test]
    public async Task RawView_Select_Throws()
    {
        var view = new ViewDefinition<RawViewOrder>("test")
            .RawView("SELECT count() AS n FROM raw_view_order");

        Should.Throw<InvalidOperationException>(() =>
            view.Select(cols => cols.Count().As("n")));
    }

    [Test]
    public async Task RawView_WithSelect_Throws()
    {
        var view = new ViewDefinition<RawViewOrder>("test")
            .RawView("SELECT count() AS n FROM raw_view_order");

        Should.Throw<InvalidOperationException>(() => view.WithSelect("other"));
    }

    [Test]
    public async Task RawView_Drop_Clears()
    {
        var view = new ViewDefinition<RawViewOrder>("test")
            .RawView("SELECT count() AS n FROM raw_view_order")
            .Drop();

        view.IsDrop.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => view.BuildSelectSurql());
    }

    [Test]
    public async Task RawView_WithSchema_Routes()
    {
        var view = new ViewDefinition<RawViewOrder>("test")
            .RawView("SELECT count() AS n FROM raw_view_order")
            .Schema("analytics");

        view.SchemaName.ShouldBe("analytics");
        view.BuildSelectSurql().ShouldBe("SELECT count() AS n FROM raw_view_order");
    }

    // ════════════════════════════════════════════════════════════
    //  Section 2 — session.View<T> tests
    // ════════════════════════════════════════════════════════════

    [Test]
    public async Task View_SetsViewName()
    {
        await using var store = await TestHarness.CreateStoreAsync();
        await using var session = await store.QuerySessionAsync();

        var queryable = session.View<RawViewOrder>("my_custom_view");
        queryable.ShouldNotBeNull();

        // Verify the ViewName was set on the underlying SableQueryable
        if (queryable is SableQueryable<RawViewOrder> sq)
        {
            sq.ViewName.ShouldBe("my_custom_view");
        }
    }

    [Test]
    public async Task View_WithoutViewName_UsesDefaultTable()
    {
        await using var store = await TestHarness.CreateStoreAsync();
        await using var session = await store.QuerySessionAsync();

        var queryable = session.Query<RawViewOrder>();
        if (queryable is SableQueryable<RawViewOrder> sq)
        {
            sq.ViewName.ShouldBeNull();
        }
    }

    [Test]
    public async Task View_Integration_WithWhere()
    {
        await using var store = await TestHarness.CreateStoreAsync(o =>
        {
            o.Namespace = "test";
            o.Database = "test";
        });

        var surrealSession = ((InternalSessionBase)await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None })).Session;

        // Create source table and insert data
        await surrealSession.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS;", null);
        await surrealSession.RawQuery(
            "CREATE raw_view_order CONTENT { product: 'Apple', amount: 10, category: 'food' };", null);
        await surrealSession.RawQuery(
            "CREATE raw_view_order CONTENT { product: 'Banana', amount: 5, category: 'food' };", null);

        // Create a view
        var schemaManager = new SchemaManager();
        var view = new ViewDefinition<RawViewOrder>("food_orders_view")
            .From<RawViewOrder>()
            .RawView("SELECT id, product, amount FROM raw_view_order WHERE category = 'food'");

        await schemaManager.EnsureViewAsync(surrealSession, view);

        // Query the view using session.View<T>
        await using var querySession = await store.QuerySessionAsync();
        var results = await querySession.View<RawViewOrder>("food_orders_view")
            .ToListAsync();

        results.Count.ShouldBe(2);
        results.Select(item => item.Product).Order().ToArray().ShouldBe(new[] { "Apple", "Banana" });

        // Try with a WHERE on top of the view
        var filtered = await querySession.View<RawViewOrder>("food_orders_view")
            .Where(x => x.Amount > 5)
            .ToListAsync();

        filtered.Count.ShouldBe(1);
        filtered[0].Product.ShouldBe("Apple");
        filtered[0].Amount.ShouldBe(10);
    }

    // ════════════════════════════════════════════════════════════
    //  Section 3 — AggregateQueryBuilder unit tests
    // ════════════════════════════════════════════════════════════

    [Test]
    public async Task AggregateQuery_Count_GroupBy()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        builder.Count().As("n").GroupBy(x => x.Category);

        builder.BuildSelect().ShouldBe("count() AS n");
        builder.GroupByClause.ShouldBe("category");
    }

    [Test]
    public async Task AggregateQuery_Sum_Min_Max_Avg()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        builder
            .Sum(x => x.Amount).As("total")
            .Min(x => x.Amount).As("min")
            .Max(x => x.Amount).As("max")
            .Average(x => x.Amount).As("avg");

        builder.BuildSelect().ShouldBe(
            "math::sum(amount) AS total, math::min(amount) AS min, " +
            "math::max(amount) AS max, math::mean(amount) AS avg");
    }

    [Test]
    public async Task AggregateQuery_Field_WithAlias()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        builder.Field(x => x.Category).As("cat");

        builder.BuildSelect().ShouldBe("category AS cat");
    }

    [Test]
    public async Task AggregateQuery_MultipleColumns()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        builder
            .Field(x => x.Category)
            .Count().As("cnt")
            .Sum(x => x.Amount).As("total");

        builder.BuildSelect().ShouldBe("category, count() AS cnt, math::sum(amount) AS total");
    }

    [Test]
    public async Task AggregateQuery_NoGroupBy_AllRows()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        builder.Count().As("total_rows");

        builder.BuildSelect().ShouldBe("count() AS total_rows");
        builder.GroupByClause.ShouldBeNull();
    }

    [Test]
    public async Task AggregateQuery_As_Throws_WithoutPending()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        Should.Throw<InvalidOperationException>(() => builder.As("x"));
    }

    [Test]
    public async Task AggregateQuery_GroupBy_MultipleColumns()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        builder
            .Count().As("n")
            .Field(x => x.Category)
            .GroupBy(x => new { x.Category, x.Product });

        builder.BuildSelect().ShouldBe("count() AS n, category");
        builder.GroupByClause.ShouldBe("category, product");
    }

    [Test]
    public async Task AggregateQuery_RawExpression()
    {
        var builder = new AggregateQueryBuilder<RawViewOrder>();
        builder.Raw("math::round(math::sum(amount), 2)").As("rounded_total");

        builder.BuildSelect().ShouldBe("math::round(math::sum(amount), 2) AS rounded_total");
    }

    // ════════════════════════════════════════════════════════════
    //  Section 4 — AggregateQuery integration via LINQ provider
    // ════════════════════════════════════════════════════════════

    [Test]
    public async Task AggregateQuery_SurrealQL_Translation()
    {
        // Verify the AggregateQueryExecutor produces correct SurrealQL by checking
        // the expression visitor output.
        await using var store = await TestHarness.CreateStoreAsync(o =>
        {
            o.Namespace = "test";
            o.Database = "test";
        });
        await using var session = await store.QuerySessionAsync();

        // Create source data
        var surrealSession = ((InternalSessionBase)await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None })).Session;
        await surrealSession.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS;", null);
        await surrealSession.RawQuery(
            "CREATE raw_view_order CONTENT { product: 'A', amount: 10, category: 'food' };", null);
        await surrealSession.RawQuery(
            "CREATE raw_view_order CONTENT { product: 'B', amount: 20, category: 'drink' };", null);

        // Execute aggregate query using the session overload
        var results = await session.AggregateQuery<RawViewOrder>(b => b
                .Field(x => x.Category)
                .Sum(x => x.Amount).As("total")
                .Count().As("cnt")
                .GroupBy(x => x.Category))
            .ToListAsync();

        results.Count.ShouldBe(2);
    }

    [Test]
    public async Task AggregateQuery_WithWhere()
    {
        await using var store = await TestHarness.CreateStoreAsync(o =>
        {
            o.Namespace = "test";
            o.Database = "test";
        });
        await using var session = await store.QuerySessionAsync();

        var surrealSession = ((InternalSessionBase)await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None })).Session;
        await surrealSession.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS;", null);
        await surrealSession.RawQuery(
            "CREATE raw_view_order CONTENT { product: 'A', amount: 10, category: 'food' };", null);
        await surrealSession.RawQuery(
            "CREATE raw_view_order CONTENT { product: 'B', amount: 20, category: 'drink' };", null);

        // Aggregate with WHERE filter
        var results = await Queryable.Where(session.Query<RawViewOrder>(), x => x.Amount > 5)
            .AggregateQuery(b => b
                .Count().As("cnt")
                .Sum(x => x.Amount).As("total"))
            .ToListAsync<RawViewAggregateResult>();

        results.Count.ShouldBe(1);
        results[0].Count.ShouldBe(2);
        results[0].Total.ShouldBe(30);
    }

    // ════════════════════════════════════════════════════════════
    //  Section 5 — SchemaManager EnsureViewAsync integration
    // ════════════════════════════════════════════════════════════

    [Test]
    public async Task EnsureViewAsync_RawView_CreatesView()
    {
        await using var store = await TestHarness.CreateStoreAsync(o =>
        {
            o.Namespace = "test";
            o.Database = "test";
        });
        var schemaManager = new SchemaManager();
        var surrealSession = ((InternalSessionBase)await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None })).Session;

        // Create source table with data
        await surrealSession.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS;", null);
        await surrealSession.RawQuery(
            "CREATE raw_view_order CONTENT { product: 'X', amount: 100, category: 'test' };", null);

        // Define a view with RawView
        var view = new ViewDefinition<RawViewOrder>("raw_test_view")
            .RawView("SELECT id, product, amount FROM raw_view_order WHERE amount > 50");

        await schemaManager.EnsureViewAsync(surrealSession, view);

        // Verify the view table exists
        var infoResponse = await surrealSession.RawQuery("INFO FOR TABLE raw_test_view;");
        infoResponse.HasErrors.ShouldBeFalse();
    }

    [Test]
    public async Task ViewDefinition_ViewsProperty_RawView()
    {
        var options = new StoreOptions();

        options.Views.For<RawViewOrder>("raw_test_view")
            .RawView("SELECT * FROM raw_view_order WHERE Active = true");

        options.Views.Configurations.Count.ShouldBe(1);
        var reg = options.Views.Configurations[0];
        reg.Definition.ViewName.ShouldBe("raw_test_view");

        var typedDef = (ViewDefinition<RawViewOrder>)reg.Definition;
        typedDef.BuildSelectSurql().ShouldBe("SELECT * FROM raw_view_order WHERE Active = true");
    }

    [Test]
    public async Task DocumentStore_Initialize_WithRawView()
    {
        await using var store = Documents.For(o =>
        {
            o.ClientFactory = () => new SurrealDbMemoryClient();
            o.Namespace = "test";
            o.Database = "test";

            o.Schema.For<RawViewOrder>();
            o.Views.For<RawViewOrder>("raw_view_from_store")
                .RawView("SELECT count() AS cnt FROM raw_view_order GROUP ALL");
        });

        await store.InitializeAsync();

        var surrealSession = ((InternalSessionBase)await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None })).Session;
        var infoResponse = await surrealSession.RawQuery("INFO FOR TABLE raw_view_from_store;");
        infoResponse.HasErrors.ShouldBeFalse();
        var rows = await surrealSession.RawQuery("SELECT * FROM raw_view_from_store;");
        rows.EnsureAllOks();
    }
}
