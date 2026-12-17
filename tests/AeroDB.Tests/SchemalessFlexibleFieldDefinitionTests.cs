using AeroDB.Sable;
using NSubstitute;
using Shouldly;
using SurrealDb.Net;
using SurrealDb.Net.Models.Response;
using TUnit.Core;

namespace AeroDB.Tests;

public sealed class SchemalessFlexibleFieldDefinitionTests
{
    [Test]
    public async Task Generic_and_legacy_schemaless_paths_keep_object_field_declarations_without_flexible_modifiers()
    {
        var session = SuccessfulSession();
        var manager = new SchemaManager();

        await manager.EnsureDocumentSchemaAsync<SchemalessFlexibleDocument>(session, SchemaMode.Flexible);
        await manager.EnsureSchemaAsync<SchemalessFlexibleDocument>(session, "legacy_schemaless_flexible", SchemaMode.Flexible);

        await session.Received(1).RawQuery(
            "DEFINE FIELD IF NOT EXISTS payload ON TABLE schemaless_flexible_document TYPE option<object>;",
            null, Arg.Any<CancellationToken>());
        await session.Received(1).RawQuery(
            "DEFINE FIELD IF NOT EXISTS payloads ON TABLE schemaless_flexible_document TYPE option<array<object>>;",
            null, Arg.Any<CancellationToken>());
        await session.DidNotReceive().RawQuery(
            Arg.Is<string>(sql => sql.Contains("ON TABLE schemaless_flexible_document", StringComparison.Ordinal) && sql.Contains("FLEXIBLE", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>());
        await session.DidNotReceive().RawQuery(
            Arg.Is<string>(sql => sql.Contains("legacy_schemaless_flexible", StringComparison.Ordinal) && sql.Contains("FLEXIBLE", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Direct_mapping_and_explicit_override_omit_flexible_only_for_schemaless_tables()
    {
        var session = SuccessfulSession();
        var options = new StoreOptions();
        var mapping = options.Schema.For<SchemalessFlexibleDocument>()
            .SetSchemaMode(SchemaMode.Flexible)
            .Field("payloads", field => field.DefaultValue = "[]");

        await new SchemaManager().EnsureDocumentSchemaAsync(
            typeof(SchemalessFlexibleDocument), session, SchemaMode.Flexible,
            mapping.FieldDefinitions, schemaOptions: options.Schema);

        await session.Received(1).RawQuery(
            "DEFINE FIELD OVERWRITE payloads ON TABLE schemaless_flexible_document TYPE option<array<object>> DEFAULT [];",
            null, Arg.Any<CancellationToken>());
        await session.DidNotReceive().RawQuery(
            Arg.Is<string>(sql => sql.Contains("ON TABLE schemaless_flexible_document", StringComparison.Ordinal) && sql.Contains("FLEXIBLE", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Strict_tables_retain_flexible_object_and_array_child_definitions()
    {
        var session = SuccessfulSession();

        await new SchemaManager().EnsureDocumentSchemaAsync<SchemalessFlexibleDocument>(session, SchemaMode.Strict);

        await session.Received(1).RawQuery(
            "DEFINE FIELD IF NOT EXISTS payload ON TABLE schemaless_flexible_document TYPE option<object> FLEXIBLE;",
            null, Arg.Any<CancellationToken>());
        await session.Received(1).RawQuery(
            "DEFINE FIELD OVERWRITE payloads.* ON TABLE schemaless_flexible_document TYPE object FLEXIBLE;",
            null, Arg.Any<CancellationToken>());
    }

    private static ISurrealDbSession SuccessfulSession()
    {
        var session = Substitute.For<ISurrealDbSession>();
        session.RawQuery(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SurrealDbResponse([])));
        return session;
    }

    public sealed class SchemalessFlexibleDocument : SableDocument<long>
    {
        public FlexiblePayload? Payload { get; set; }
        public List<FlexiblePayload> Payloads { get; set; } = [];
    }

    public sealed class FlexiblePayload
    {
        public string? Known { get; set; }
    }
}
