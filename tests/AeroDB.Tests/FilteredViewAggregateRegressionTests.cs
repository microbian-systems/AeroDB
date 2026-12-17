using AeroDB.Sable;
using Dahomey.Cbor.Attributes;
using NSubstitute;
using SurrealDb.Net;
using SurrealDb.Net.Models.Response;
using TUnit.Core;

namespace AeroDB.Tests;

public sealed class FilteredViewAggregateRegressionTests
{
    public sealed class Summary
    {
        [CborProperty("cnt")]
        public long Count { get; set; }
        [CborProperty("total")]
        public decimal Total { get; set; }
    }

    [Test]
    public async Task Filtered_ungrouped_aggregate_returns_one_summary_of_matching_rows()
    {
        await using var store = await TestHarness.CreateStoreAsync();
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        var actual = ((InternalSessionBase)session).Session;
        (await actual.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS; CREATE raw_view_order CONTENT { product: 'A', amount: 10, category: 'food' }; CREATE raw_view_order CONTENT { product: 'B', amount: 20, category: 'drink' }; CREATE raw_view_order CONTENT { product: 'excluded', amount: 1, category: 'food' };")).EnsureAllOks();
        var observedSql = new List<string>();
        var intercept = Substitute.For<ISurrealDbSession>();
        intercept.RawQuery(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var sql = call.ArgAt<string>(0);
                observedSql.Add(sql);
                var parameters = call.ArgAt<IReadOnlyDictionary<string, object?>>(1);
                parameters["p0"].ShouldBe(5m);
                var response = await actual.RawQuery(sql, parameters, call.ArgAt<CancellationToken>(2));
                response.HasErrors.ShouldBeFalse($"SQL: {sql} ERRORS: {string.Join(" | ", response.Errors.OfType<SurrealDbErrorResult>().Select(e => e.Details))}");
                return response;
            });
        var source = new SableQueryable<RawViewOrder>(new SurrealQueryProvider(intercept, new StoreOptions()));
        var results = await Queryable.Where(source, x => x.Amount > 5)
            .AggregateQuery(b => b.Count().As("cnt").Sum(x => x.Amount).As("total"))
            .ToListAsync<Summary>();
        results.Count.ShouldBe(1);
        results[0].Count.ShouldBe(2);
        results[0].Total.ShouldBe(30m);
        observedSql.ShouldBe(["SELECT count() AS cnt, math::sum(amount) AS total FROM `raw_view_order` WHERE amount > $p0 GROUP ALL;"]);
    }

    [Test]
    public async Task Explicit_grouping_preserves_separate_matching_groups()
    {
        await using var store = await TestHarness.CreateStoreAsync();
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        var actual = ((InternalSessionBase)session).Session;
        (await actual.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS; CREATE raw_view_order CONTENT { amount: 10, category: 'food' }; CREATE raw_view_order CONTENT { amount: 20, category: 'drink' }; CREATE raw_view_order CONTENT { amount: 1, category: 'food' };")).EnsureAllOks();
        var results = await Queryable.Where(session.Query<RawViewOrder>(), x => x.Amount > 5)
            .AggregateQuery(b => b.Field(x => x.Category).Count().As("cnt").Sum(x => x.Amount).As("total").GroupBy(x => x.Category))
            .ToListAsync<Summary>();
        results.Count.ShouldBe(2);
        results.Select(x => x.Count).ShouldBe([1L, 1L]);
        results.Select(x => x.Total).Order().ShouldBe([10m, 20m]);
    }

    [Test]
    public async Task Filtered_ungrouped_aggregate_with_no_matches_returns_zero_summary()
    {
        await using var store = await TestHarness.CreateStoreAsync();
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        var actual = ((InternalSessionBase)session).Session;
        (await actual.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS; CREATE raw_view_order CONTENT { amount: 1, category: 'food' };")).EnsureAllOks();
        var results = await Queryable.Where(session.Query<RawViewOrder>(), x => x.Amount > 5)
            .AggregateQuery(b => b.Count().As("cnt").Sum(x => x.Amount).As("total"))
            .ToListAsync<Summary>();
        results.Count.ShouldBe(1);
        results[0].Count.ShouldBe(0);
        results[0].Total.ShouldBe(0m);
    }

    [Test]
    public async Task Filtered_grouped_aggregate_with_no_matches_returns_no_groups()
    {
        await using var store = await TestHarness.CreateStoreAsync();
        await using var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None });
        var actual = ((InternalSessionBase)session).Session;
        (await actual.RawQuery("DEFINE TABLE raw_view_order SCHEMALESS; CREATE raw_view_order CONTENT { amount: 1, category: 'food' };")).EnsureAllOks();
        var results = await Queryable.Where(session.Query<RawViewOrder>(), x => x.Amount > 5)
            .AggregateQuery(b => b.Field(x => x.Category).Count().As("cnt").Sum(x => x.Amount).As("total").GroupBy(x => x.Category))
            .ToListAsync<Summary>();
        results.ShouldBeEmpty();
    }
}
