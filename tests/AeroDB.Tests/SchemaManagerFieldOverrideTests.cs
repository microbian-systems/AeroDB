using AeroDB.Sable;
using NSubstitute;
using Shouldly;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics;
using SurrealDb.Net;
using SurrealDb.Net.Models.Response;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Regression coverage for explicit fluent field definitions. An explicit
/// definition is authoritative over generated nullability, while definitions
/// without a type retain the generated storage shape.
/// </summary>
public sealed class SchemaManagerFieldOverrideTests
{
    [Test]
    public async Task Explicit_required_string_overrides_the_generated_optional_reference_type()
    {
        var session = SuccessfulSession();
        var options = new StoreOptions();
        var mapping = options.Schema.For<RequiredStringDocument>()
            .SetSchemaMode(SchemaMode.Strict)
            .Field("display_name", field => field.FieldType = "string");

        await new SchemaManager().EnsureDocumentSchemaAsync(
            typeof(RequiredStringDocument),
            session,
            mode: SchemaMode.Strict,
            fieldDefinitions: mapping.FieldDefinitions,
            schemaOptions: options.Schema);

        await session.Received(1).RawQuery(
            "DEFINE FIELD OVERWRITE display_name ON TABLE required_string_document TYPE string;",
            null,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Untyped_default_assertion_and_permissions_preserve_the_generated_reference_type()
    {
        var session = SuccessfulSession();
        var options = new StoreOptions();
        var mapping = options.Schema.For<CustomFieldDocument>()
            .SetSchemaMode(SchemaMode.Strict)
            .Field("label", field =>
            {
                field.DefaultValue = "'default-label'";
                field.AssertExpression = "string::len($value) > 0";
                field.Permissions = "select WHERE true";
            });

        await new SchemaManager().EnsureDocumentSchemaAsync(
            typeof(CustomFieldDocument),
            session,
            mode: SchemaMode.Strict,
            fieldDefinitions: mapping.FieldDefinitions,
            schemaOptions: options.Schema);

        await session.Received(1).RawQuery(
            "DEFINE FIELD OVERWRITE label ON TABLE custom_field_document TYPE option<string> DEFAULT 'default-label' ASSERT string::len($value) > 0 PERMISSIONS FOR select WHERE true;",
            null,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Explicit_customization_of_a_flexible_array_object_preserves_its_type_and_child_flexibility()
    {
        var session = SuccessfulSession();
        var options = new StoreOptions();
        var mapping = options.Schema.For<FlexibleChildrenDocument>()
            .SetSchemaMode(SchemaMode.Strict)
            .Field("children", field => field.DefaultValue = "[]");

        await new SchemaManager().EnsureDocumentSchemaAsync(
            typeof(FlexibleChildrenDocument),
            session,
            mode: SchemaMode.Strict,
            fieldDefinitions: mapping.FieldDefinitions,
            schemaOptions: options.Schema);

        await session.Received(1).RawQuery(
            "DEFINE FIELD OVERWRITE children ON TABLE flexible_children_document TYPE option<array<object>> FLEXIBLE DEFAULT [];",
            null,
            Arg.Any<CancellationToken>());
        await session.Received(1).RawQuery(
            "DEFINE FIELD OVERWRITE children.* ON TABLE flexible_children_document TYPE object FLEXIBLE;",
            null,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Repeated_initialization_reissues_idempotent_authoritative_field_definitions()
    {
        var session = SuccessfulSession();
        var options = new StoreOptions();
        var mapping = options.Schema.For<RequiredStringDocument>()
            .SetSchemaMode(SchemaMode.Strict)
            .Field("display_name", field => field.FieldType = "string");
        var manager = new SchemaManager();

        await manager.EnsureDocumentSchemaAsync(
            typeof(RequiredStringDocument),
            session,
            mode: SchemaMode.Strict,
            fieldDefinitions: mapping.FieldDefinitions,
            schemaOptions: options.Schema);
        await manager.EnsureDocumentSchemaAsync(
            typeof(RequiredStringDocument),
            session,
            mode: SchemaMode.Strict,
            fieldDefinitions: mapping.FieldDefinitions,
            schemaOptions: options.Schema);

        await session.Received(2).RawQuery(
            "DEFINE FIELD OVERWRITE display_name ON TABLE required_string_document TYPE string;",
            null,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Table_definition_errors_are_propagated()
    {
        var options = new StoreOptions();
        var mapping = options.Schema.For<RequiredStringDocument>()
            .SetSchemaMode(SchemaMode.Strict)
            .Field("display_name", field => field.FieldType = "string");

        await AssertStageFailureAsync(
            typeof(RequiredStringDocument),
            mapping.FieldDefinitions,
            options.Schema,
            query => IsDefinitionFor(query, "TABLE", "required_string_document"));
    }

    [Test]
    public async Task Base_field_definition_errors_are_propagated()
    {
        var options = new StoreOptions();
        var mapping = options.Schema.For<BaseFieldDocument>()
            .SetSchemaMode(SchemaMode.Strict);

        await AssertStageFailureAsync(
            typeof(BaseFieldDocument),
            mapping.FieldDefinitions,
            options.Schema,
            query => IsDefinitionFor(query, "FIELD", "name") && query.Contains("base_field_document", StringComparison.Ordinal));
    }

    [Test]
    public async Task Custom_field_definition_errors_are_propagated()
    {
        var options = new StoreOptions();
        var mapping = options.Schema.For<RequiredStringDocument>()
            .SetSchemaMode(SchemaMode.Strict)
            .Field("display_name", field => field.FieldType = "string");

        await AssertStageFailureAsync(
            typeof(RequiredStringDocument),
            mapping.FieldDefinitions,
            options.Schema,
            IsCustomDisplayNameDefinition);
    }

    [Test]
    public async Task Remove_definition_errors_are_propagated()
    {
        var failingSession = FailingSession(query =>
            query.Contains("REMOVE FIELD IF EXISTS retired_non_generated_field ON TABLE remove_field_document", StringComparison.Ordinal));
        var fields = new[]
        {
            new FieldDefinition
            {
                FieldName = "retired_non_generated_field",
                Remove = true
            }
        };

        await Should.ThrowAsync<InvalidOperationException>(() =>
            new SchemaManager().EnsureFieldDefinitionsAsync(failingSession.Session, "remove_field_document", fields));

        failingSession.FailureInjected.ShouldBeTrue();
        await failingSession.Session.Received(1).RawQuery(
            "REMOVE FIELD IF EXISTS retired_non_generated_field ON TABLE remove_field_document;",
            null,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public Task Default_generic_document_schema_propagates_table_errors() =>
        AssertPublicPathFailureAsync(
            (manager, session) => manager.EnsureDocumentSchemaAsync<PublicPathDocument>(session),
            query => IsDefinitionFor(query, "TABLE", "public_path_document"));

    [Test]
    public Task Default_generic_document_schema_propagates_base_field_errors() =>
        AssertPublicPathFailureAsync(
            (manager, session) => manager.EnsureDocumentSchemaAsync<PublicPathDocument>(session),
            query => IsDefinitionFor(query, "FIELD", "name") && query.Contains("public_path_document", StringComparison.Ordinal));

    [Test]
    public Task Explicit_mode_generic_document_schema_propagates_table_errors() =>
        AssertPublicPathFailureAsync(
            (manager, session) => manager.EnsureDocumentSchemaAsync<PublicPathDocument>(session, SchemaMode.Strict),
            query => IsDefinitionFor(query, "TABLE", "public_path_document"));

    [Test]
    public Task Explicit_mode_generic_document_schema_propagates_base_field_errors() =>
        AssertPublicPathFailureAsync(
            (manager, session) => manager.EnsureDocumentSchemaAsync<PublicPathDocument>(session, SchemaMode.Strict),
            query => IsDefinitionFor(query, "FIELD", "name") && query.Contains("public_path_document", StringComparison.Ordinal));

    [Test]
    public Task Legacy_document_schema_propagates_table_errors() =>
        AssertPublicPathFailureAsync(
            (manager, session) => manager.EnsureSchemaAsync<PublicPathDocument>(session, "public_path_document"),
            query => IsDefinitionFor(query, "TABLE", "public_path_document"));

    [Test]
    public Task Legacy_document_schema_propagates_base_field_errors() =>
        AssertPublicPathFailureAsync(
            (manager, session) => manager.EnsureSchemaAsync<PublicPathDocument>(session, "public_path_document"),
            query => IsDefinitionFor(query, "FIELD", "name") && query.Contains("public_path_document", StringComparison.Ordinal));

    [Test]
    public async Task Standalone_untyped_definition_with_constraints_is_rejected_before_any_schema_query()
    {
        var session = SuccessfulSession();
        var fields = new[]
        {
            new FieldDefinition
            {
                FieldName = "unsafe_untyped",
                DefaultValue = "'default'",
                AssertExpression = "string::len($value) > 0",
                Permissions = "select WHERE true"
            }
        };

        await Should.ThrowAsync<InvalidOperationException>(() =>
            new SchemaManager().EnsureFieldDefinitionsAsync(session, "standalone_untyped_document", fields));

        await session.DidNotReceive().RawQuery(
            Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Unknown_untyped_explicit_definition_is_rejected_before_any_schema_query()
    {
        var session = SuccessfulSession();
        var options = new StoreOptions();
        var mapping = options.Schema.For<RequiredStringDocument>()
            .SetSchemaMode(SchemaMode.Strict)
            .Field("unknown_field", field =>
            {
                field.DefaultValue = "'default'";
                field.AssertExpression = "string::len($value) > 0";
                field.Permissions = "select WHERE true";
            });

        await Should.ThrowAsync<InvalidOperationException>(() => new SchemaManager().EnsureDocumentSchemaAsync(
            typeof(RequiredStringDocument),
            session,
            mode: SchemaMode.Strict,
            fieldDefinitions: mapping.FieldDefinitions,
            schemaOptions: options.Schema));

        await session.DidNotReceive().RawQuery(
            Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, object?>?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Category("ServerIntegration")]
    [NotInParallel]
    public async Task Explicit_definitions_are_authoritative_across_store_initialization_and_flexible_array_objects_accept_arbitrary_children(CancellationToken ct)
    {
        await using var fixture = await ExplicitFieldFixture.StartAsync(ct);

        await using (var firstStore = await fixture.CreateStoreAsync(ct))
        {
            // First initialization creates the generated base schema and applies explicit overrides.
        }

        await using (var secondStore = await fixture.CreateStoreAsync(ct))
        {
            var required = await fixture.GetTableInfoAsync(secondStore, "required_string_document", ct);
            var custom = await fixture.GetTableInfoAsync(secondStore, "custom_field_document", ct);
            var flexible = await fixture.GetTableInfoAsync(secondStore, "flexible_children_document", ct);

            required.Field("display_name").ShouldContain("TYPE string");
            required.Field("display_name").ShouldNotContain("option<string>");
            custom.Field("label").ShouldContain("TYPE none | string");
            custom.Field("label").ShouldContain("DEFAULT 'default-label'");
            custom.Field("label").ShouldContain("ASSERT string::len($value) > 0");
            custom.Field("label").ShouldContain("PERMISSIONS FOR select WHERE true");
            flexible.Field("children").ShouldContain("TYPE none | array<object> FLEXIBLE");
            flexible.Field("children.*").ShouldContain("TYPE object FLEXIBLE");

            await fixture.WriteAndReadArbitraryFlexibleChildAsync(secondStore, ct);
        }
    }

    [Test]
    [Category("ServerIntegration")]
    [NotInParallel]
    public async Task Removing_a_missing_non_generated_field_is_idempotent_across_store_initialization(CancellationToken ct)
    {
        await using var fixture = await ExplicitFieldFixture.StartAsync(ct, includeRemoveMapping: true);

        await using var firstStore = await fixture.CreateStoreAsync(ct);
        await using var secondStore = await fixture.CreateStoreAsync(ct);
    }

    private static async Task AssertStageFailureAsync(
        Type documentType,
        IReadOnlyList<FieldDefinition> fieldDefinitions,
        SchemaOptions schemaOptions,
        Func<string, bool> isTargetDefinition)
    {
        var failingSession = FailingSession(isTargetDefinition);
        var manager = new SchemaManager();

        await Should.ThrowAsync<InvalidOperationException>(() => manager.EnsureDocumentSchemaAsync(
            documentType,
            failingSession.Session,
            mode: SchemaMode.Strict,
            fieldDefinitions: fieldDefinitions,
            schemaOptions: schemaOptions));

        failingSession.FailureInjected.ShouldBeTrue();
    }

    private static async Task AssertPublicPathFailureAsync(
        Func<SchemaManager, ISurrealDbSession, Task> ensure,
        Func<string, bool> isTargetDefinition)
    {
        var failingSession = FailingSession(isTargetDefinition);

        await Should.ThrowAsync<InvalidOperationException>(() => ensure(new SchemaManager(), failingSession.Session));

        failingSession.FailureInjected.ShouldBeTrue();
    }

    private static bool IsDefinitionFor(string query, string definitionKind, string fieldOrTableName) =>
        query.Contains($"DEFINE {definitionKind}", StringComparison.Ordinal) &&
        query.Contains(fieldOrTableName, StringComparison.Ordinal);

    private static bool IsCustomDisplayNameDefinition(string query)
    {
        var normalized = string.Join(
            ' ',
            query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return normalized.Contains(
            "DEFINE FIELD OVERWRITE display_name ON TABLE required_string_document",
            StringComparison.Ordinal);
    }

    private static ISurrealDbSession SuccessfulSession()
    {
        var session = Substitute.For<ISurrealDbSession>();
        session.RawQuery(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SurrealDbResponse([])));
        return session;
    }

    private static FailingSessionProbe FailingSession(Func<string, bool> shouldFail)
    {
        var session = Substitute.For<ISurrealDbSession>();
        var probe = new FailingSessionProbe(session);
        session.RawQuery(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var shouldReturnFailure = shouldFail(call.ArgAt<string>(0));
                probe.FailureInjected |= shouldReturnFailure;
                IReadOnlyList<ISurrealDbResult> results = shouldReturnFailure
                    ? [new ErrorResult()]
                    : [];
                return Task.FromResult(new SurrealDbResponse(results.ToList()));
            });
        return probe;
    }

    private sealed class FailingSessionProbe(ISurrealDbSession session)
    {
        public ISurrealDbSession Session { get; } = session;

        public bool FailureInjected { get; set; }
    }

    private sealed class ErrorResult : ISurrealDbErrorResult
    {
        public bool IsOk => false;
    }

    internal sealed class RequiredStringDocument : SableDocument<long>
    {
        public string DisplayName { get; set; } = string.Empty;
    }

    internal sealed class CustomFieldDocument : SableDocument<long>
    {
        public string Label { get; set; } = string.Empty;
    }

    internal sealed class BaseFieldDocument : SableDocument<long>
    {
        public string Name { get; set; } = string.Empty;
    }

    internal sealed class FlexibleChildrenDocument : SableDocument<long>
    {
        public List<FlexibleChild> Children { get; set; } = [];
    }

    internal sealed class FlexibleChild
    {
        public string Name { get; set; } = string.Empty;
    }

    internal sealed class PublicPathDocument : SableDocument<long>
    {
        public string Name { get; set; } = string.Empty;
    }

    internal sealed class RemoveFieldDocument : SableDocument<long>
    {
        public string Name { get; set; } = string.Empty;
    }

    private sealed class TableInfo
    {
        [Column("fields")]
        public Dictionary<string, string> Fields { get; set; } = [];

        public string Field(string fieldName) =>
            Fields.TryGetValue(fieldName, out var definition)
                ? definition
                : throw new ShouldAssertException($"Expected INFO FOR TABLE to contain field '{fieldName}'.");
    }

    private sealed class FlexibleChildProbe
    {
        [Column("unmodeled_value")]
        public string UnmodeledValue { get; set; } = string.Empty;

        [Column("nested_value")]
        public string NestedValue { get; set; } = string.Empty;
    }

    private sealed class ExplicitFieldFixture : IAsyncDisposable
    {
        private const string LabelKey = "aerodb.testfixture";
        private const string LabelValue = "schema-field-override";
        private const string User = "schema_field_test";
        private const string Password = "schema-field-local-only";
        private readonly string _container;
        private int _port;
        private readonly string _database;
        private readonly bool _includeRemoveMapping;

        private ExplicitFieldFixture(string container, int port, string database, bool includeRemoveMapping) =>
            (_container, _port, _database, _includeRemoveMapping) = (container, port, database, includeRemoveMapping);

        public static async Task<ExplicitFieldFixture> StartAsync(CancellationToken ct, bool includeRemoveMapping = false)
        {
            var fixture = new ExplicitFieldFixture(
                $"aerodb-schema-fields-{Guid.NewGuid():N}",
                0,
                $"schema_fields_{Guid.NewGuid():N}",
                includeRemoveMapping);
            await DockerAsync(
                ["run", "-d", "--rm", "--name", fixture._container, "--label", $"{LabelKey}={LabelValue}",
                 "-p", "127.0.0.1::8000", "surrealdb/surrealdb:v4.0.2@sha256:78f3d9b702c9c5b4d8b3906d53b9936c641d20c6427a1414978deda5523f47a6", "start",
                 "--user", User, "--pass", Password, "memory"],
                ct);
            try
            {
                fixture._port = await fixture.ReadAssignedLoopbackPortAsync(ct);
                await fixture.WaitReadyAsync(ct);
                return fixture;
            }
            catch (Exception ex)
            {
                var logs = await fixture.CaptureOwnedStartupLogsAsync();
                await fixture.DisposeAsync();
                throw new InvalidOperationException(
                    $"The isolated schema field override fixture could not start. Bounded container diagnostics:{Environment.NewLine}{logs}",
                    ex);
            }
        }

        public async Task<IDocumentStore> CreateStoreAsync(CancellationToken ct)
        {
            var store = Documents.For(options =>
            {
                ConfigureConnection(options);
                ConfigureMappings(options, _includeRemoveMapping);
            });

            try
            {
                await store.InitializeAsync(ct);
                return store;
            }
            catch
            {
                await store.DisposeAsync();
                throw;
            }
        }

        private async Task<IDocumentStore> CreateReadinessStoreAsync(CancellationToken ct)
        {
            var store = Documents.For(ConfigureConnection);
            try
            {
                await store.InitializeAsync(ct);
                return store;
            }
            catch
            {
                await store.DisposeAsync();
                throw;
            }
        }

        public async Task<TableInfo> GetTableInfoAsync(IDocumentStore store, string tableName, CancellationToken ct)
        {
            var response = await store.Client.RawQuery($"INFO FOR TABLE {tableName};", null, ct);
            response.EnsureAllOks();
            return response.GetValue<TableInfo>(0)!;
        }

        public async Task WriteAndReadArbitraryFlexibleChildAsync(IDocumentStore store, CancellationToken ct)
        {
            var create = await store.Client.RawQuery(
                """
                CREATE flexible_children_document:901 CONTENT {
                    id: flexible_children_document:901,
                    children: [{ name: 'known', unmodeled_value: 'retained', details: { source: 'sam.gov' } }]
                };
                """,
                null,
                ct);
            create.EnsureAllOks();

            var read = await store.Client.RawQuery(
                """
                SELECT children[0].unmodeled_value AS unmodeled_value,
                       children[0].details.source AS nested_value
                FROM flexible_children_document:901;
                """,
                null,
                ct);
            read.EnsureAllOks();
            var child = read.GetValue<List<FlexibleChildProbe>>(0)!.Single();
            child.UnmodeledValue.ShouldBe("retained");
            child.NestedValue.ShouldBe("sam.gov");
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var identity = await DockerAsync(
                    ["inspect", "--format", $"{{{{.Name}}}}|{{{{index .Config.Labels \"{LabelKey}\"}}}}", _container],
                    timeout.Token);
                if (identity == $"/{_container}|{LabelValue}")
                    await DockerAsync(["rm", "-f", _container], timeout.Token, tolerateFailure: true);
            }
            catch
            {
                // A failed cleanup must not hide a prior test failure.
            }
        }

        private static void ConfigureMappings(StoreOptions options, bool includeRemoveMapping)
        {
            options.Schema.For<RequiredStringDocument>()
                .SetSchemaMode(SchemaMode.Strict)
                .Field("display_name", field => field.FieldType = "string");
            options.Schema.For<CustomFieldDocument>()
                .SetSchemaMode(SchemaMode.Strict)
                .Field("label", field =>
                {
                    field.DefaultValue = "'default-label'";
                    field.AssertExpression = "string::len($value) > 0";
                    field.Permissions = "select WHERE true";
                });
            options.Schema.For<FlexibleChildrenDocument>()
                .SetSchemaMode(SchemaMode.Strict)
                .Field("children", field => field.DefaultValue = "[]");
            if (includeRemoveMapping)
            {
                options.Schema.For<RemoveFieldDocument>()
                    .SetSchemaMode(SchemaMode.Strict)
                    .Field("retired_non_generated_field", field => field.Remove = true);
            }
        }

        private async Task WaitReadyAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            Exception? lastFailure = null;
            while (!timeout.IsCancellationRequested)
            {
                try
                {
                    await using var store = await CreateReadinessStoreAsync(timeout.Token);
                    if ((await store.GetVersionAsync(timeout.Token))?.Contains("4.0.2", StringComparison.Ordinal) == true)
                        return;
                }
                catch (Exception ex)
                {
                    // Retry only connection/authentication readiness; mapped DDL is exercised by the test itself.
                    lastFailure = ex;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
            }

            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                "The isolated schema field override fixture did not become ready. " +
                $"Last readiness failure: {lastFailure?.GetType().Name}: {lastFailure?.Message}",
                lastFailure);
        }

        private void ConfigureConnection(StoreOptions options)
        {
            options.Endpoint = $"ws://127.0.0.1:{_port}/rpc";
            options.Namespace = "schema_fields";
            options.Database = _database;
            options.Username = User;
            options.Password = Password;
        }

        private async Task<int> ReadAssignedLoopbackPortAsync(CancellationToken ct)
        {
            var portBinding = await DockerAsync(["port", _container, "8000/tcp"], ct);
            var endpoint = portBinding
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .SingleOrDefault(value => value.StartsWith("127.0.0.1:", StringComparison.Ordinal));
            if (endpoint is null || !int.TryParse(endpoint[(endpoint.LastIndexOf(':') + 1)..], out var port) || port is <= 0)
                throw new InvalidOperationException($"Docker did not assign a loopback port for the schema field override fixture: '{portBinding}'.");

            return port;
        }

        private async Task<string> CaptureOwnedStartupLogsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var identity = await DockerAsync(
                    ["inspect", "--format", $"{{{{.Name}}}}|{{{{index .Config.Labels \"{LabelKey}\"}}}}", _container],
                    timeout.Token);
                if (identity != $"/{_container}|{LabelValue}")
                    return "Container ownership verification failed; logs were not read.";

                var logs = await DockerAsync(["logs", "--tail", "80", _container], timeout.Token, tolerateFailure: true);
                return string.IsNullOrWhiteSpace(logs) ? "(no stdout logs captured)" : logs;
            }
            catch (Exception diagnosticFailure)
            {
                return $"(container diagnostics unavailable: {diagnosticFailure.GetType().Name})";
            }
        }

        private static async Task<string> DockerAsync(IReadOnlyList<string> arguments, CancellationToken ct, bool tolerateFailure = false)
        {
            var start = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            using var process = new Process { StartInfo = start };
            if (!process.Start())
                throw new InvalidOperationException("Could not start Docker for the schema field override fixture.");

            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var standardOutput = await output;
            var standardError = await error;
            if (!tolerateFailure && process.ExitCode != 0)
                throw new InvalidOperationException($"Docker command failed: {standardError}{standardOutput}");
            return (tolerateFailure && !string.IsNullOrWhiteSpace(standardError)
                ? $"{standardOutput}{Environment.NewLine}{standardError}"
                : standardOutput).Trim();
        }
    }
}
