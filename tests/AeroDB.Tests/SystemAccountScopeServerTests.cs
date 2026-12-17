using System.Diagnostics;
using AeroDB.Sable;
using Shouldly;
using SurrealDb.Net;
using SurrealDb.Net.Exceptions;
using SurrealDb.Net.Models.Auth;
using SurrealDb.Net.Models.Errors;
using SurrealDb.Net.Models.Response;
using TUnit.Core;

namespace AeroDB.Tests;

/// <summary>
/// Real-server conformance tests for explicit database-scoped system accounts.
/// The fixture owns a random loopback container and synthetic credentials only.
/// </summary>
[Category("ServerIntegration")]
[NotInParallel]
public sealed class SystemAccountScopeServerTests
{
    [Test]
    public async Task Database_scoped_system_account_authenticates_the_primary_and_each_isolated_child_in_its_fixed_database(
        CancellationToken ct)
    {
        await using var fixture = await ScopedSystemAccountFixture.StartAsync(ct);
        await using var store = await fixture.CreateDatabaseScopedStoreAsync(ct);

        var primary = await store.Client.RawQuery(
            "CREATE scope_probe:900 CONTENT { label: 'primary-scoped' }; RETURN 'primary-scoped';",
            cancellationToken: ct);
        primary.EnsureAllOks();
        primary.GetValue<string>(1).ShouldBe("primary-scoped");
        (await fixture.ReadLabelAsync(900, ct)).ShouldBe("primary-scoped");

        await using (var child = await store.LightweightSessionAsync(ct))
        {
            child.Store(new ScopeProbe { Id = 901, Label = "child-scoped" });
            await child.SaveChangesAsync(ct);
        }

        (await fixture.ReadLabelAsync(901, ct)).ShouldBe("child-scoped");
    }

    [Test]
    public async Task Database_scoped_system_account_is_denied_cross_database_selection_and_database_administration(
        CancellationToken ct)
    {
        await using var fixture = await ScopedSystemAccountFixture.StartAsync(ct);
        await using var store = await fixture.CreateDatabaseScopedStoreAsync(ct);

        await fixture.DefineTargetTableAndRequireSuccessAsync(store.Client, ct);
        await fixture.TargetTableExistsAsync(ct);
        await fixture.CreatePrimarySentinelAsync(store.Client, ct);
        (await fixture.ReadPrimarySentinelAsync(store.Client, ct)).ShouldBe(["primary-scoped"]);

        (await fixture.ReadOtherDatabaseSentinelAsRootAsync(ct))
            .ShouldBe(["other-database-sentinel"]);
        (await fixture.ReadOtherNamespaceSentinelAsRootAsync(ct))
            .ShouldBe(["other-namespace-sentinel"]);

        await fixture.AssertOtherDatabaseSelectionIsDeniedAsync(store.Client, ct);
        (await fixture.ReadPrimarySentinelAsync(store.Client, ct)).ShouldBe(["primary-scoped"]);
        await fixture.AssertOtherNamespaceSelectionIsDeniedAsync(store.Client, ct);
        (await fixture.ReadPrimarySentinelAsync(store.Client, ct)).ShouldBe(["primary-scoped"]);
        await Should.ThrowAsync<SurrealDbException>(
            () => fixture.DefineOtherDatabaseAndRequireSuccessAsync(store.Client, ct));
        await Should.ThrowAsync<SurrealDbException>(
            () => fixture.DefineTableInOtherDatabaseAndRequireSuccessAsync(store.Client, ct));

        await using var databaseChild = await ((DocumentStore)store).CreateAuthenticatedSessionAsync(
            store.Client,
            fixture.Namespace,
            fixture.Database,
            ct);
        await fixture.AssertOtherDatabaseSelectionIsDeniedAsync(databaseChild, ct);
        (await fixture.ReadPrimarySentinelAsync(databaseChild, ct)).ShouldBe(["primary-scoped"]);

        await using var namespaceChild = await ((DocumentStore)store).CreateAuthenticatedSessionAsync(
            store.Client,
            fixture.Namespace,
            fixture.Database,
            ct);
        await fixture.AssertOtherNamespaceSelectionIsDeniedAsync(namespaceChild, ct);
        (await fixture.ReadPrimarySentinelAsync(namespaceChild, ct)).ShouldBe(["primary-scoped"]);

        await using var ddlChild = await ((DocumentStore)store).CreateAuthenticatedSessionAsync(
            store.Client,
            fixture.Namespace,
            fixture.Database,
            ct);
        await Should.ThrowAsync<SurrealDbException>(
            () => fixture.DefineOtherDatabaseAndRequireSuccessAsync(ddlChild, ct));
        await Should.ThrowAsync<SurrealDbException>(
            () => fixture.DefineTableInOtherDatabaseAndRequireSuccessAsync(ddlChild, ct));

        (await fixture.DatabaseExistsAsync(fixture.ForbiddenDatabase, ct)).ShouldBeFalse();
        (await fixture.OtherDatabaseTableExistsAsync(ct)).ShouldBeFalse();
    }

    [Test]
    public async Task Root_default_does_not_silently_elevate_a_database_account_and_explicit_database_scope_succeeds(
        CancellationToken ct)
    {
        await using var fixture = await ScopedSystemAccountFixture.StartAsync(ct);

        await Should.ThrowAsync<Exception>(() => fixture.CreateRootDefaultStoreAsync(ct));

        await using var scoped = await fixture.CreateDatabaseScopedStoreAsync(ct);
        var response = await scoped.Client.RawQuery("RETURN 'database-scope-required';", cancellationToken: ct);
        response.EnsureAllOks();
        response.GetValue<string>(0).ShouldBe("database-scope-required");
    }

    public sealed class ScopeProbe : SableDocument<long>
    {
        public string Label { get; set; } = string.Empty;
    }

    private sealed class ScopedSystemAccountFixture : IAsyncDisposable
    {
        private const string LabelKey = "aerodb.testfixture";
        private const string LabelValue = "system-account-scope";
        private const string RootUsername = "scope_fixture_root";
        private const string RootPassword = "scope-fixture-root-local-only";
        private const string RuntimeUsername = "scope_fixture_runtime";
        private const string RuntimePassword = "scope-fixture-runtime-local-only";
        private readonly string _containerName;
        private readonly string _namespace;
        private readonly string _database;
        private readonly string _otherDatabase;
        private readonly string _otherNamespace;
        private int _port;
        private SurrealDbClient? _admin;

        private ScopedSystemAccountFixture(string suffix)
        {
            _containerName = $"aerodb-system-account-scope-{suffix}";
            _namespace = $"scope_ns_{suffix}";
            _database = $"scope_db_{suffix}";
            _otherDatabase = $"scope_other_{suffix}";
            _otherNamespace = $"scope_other_ns_{suffix}";
            ForbiddenDatabase = $"scope_forbidden_{suffix}";
        }

        public string ForbiddenDatabase { get; }
        public string Namespace => _namespace;
        public string Database => _database;

        public static async Task<ScopedSystemAccountFixture> StartAsync(CancellationToken ct)
        {
            var fixture = new ScopedSystemAccountFixture(Guid.NewGuid().ToString("N"));
            await DockerAsync(
                [
                    "run", "-d", "--rm", "--name", fixture._containerName,
                    "--label", $"{LabelKey}={LabelValue}", "-p", "127.0.0.1::8000",
                    "surrealdb/surrealdb:v4.0.2@sha256:78f3d9b702c9c5b4d8b3906d53b9936c641d20c6427a1414978deda5523f47a6", "start", "--user", RootUsername,
                    "--pass", RootPassword, "--bind", "0.0.0.0:8000", "memory"
                ],
                ct);

            try
            {
                fixture._port = await ResolveMappedPortAsync(fixture._containerName, ct);
                await fixture.ConnectAdminAsync(ct);
                await fixture.ProvisionAsync(ct);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task<IDocumentStore> CreateDatabaseScopedStoreAsync(CancellationToken ct) =>
            await CreateStoreAsync(SystemAuthenticationScope.Database, ct);

        public async Task<IDocumentStore> CreateRootDefaultStoreAsync(CancellationToken ct) =>
            await CreateStoreAsync(SystemAuthenticationScope.Root, ct);

        public async Task<string?> ReadLabelAsync(long id, CancellationToken ct)
        {
            var response = await Admin.RawQuery(
                "SELECT VALUE label FROM scope_probe WHERE id = type::record('scope_probe', $id);",
                new Dictionary<string, object?> { ["id"] = id },
                ct);
            response.EnsureAllOks();
            return (response.GetValue<List<string>>(0) ?? []).SingleOrDefault();
        }

        public async Task CreatePrimarySentinelAsync(ISurrealDbSharedMethods client, CancellationToken ct)
        {
            var response = await client.RawQuery(
                "CREATE scope_probe:2 CONTENT { label: 'primary-scoped' };",
                cancellationToken: ct);
            response.EnsureAllOks();
        }

        public async Task<IReadOnlyList<string>> ReadPrimarySentinelAsync(ISurrealDbSharedMethods client, CancellationToken ct)
        {
            var response = await client.RawQuery(
                "SELECT VALUE label FROM scope_probe:2;",
                cancellationToken: ct);
            response.EnsureAllOks();
            var labels = response.GetValue<List<string>>(0);
            labels.ShouldNotBeNull();
            return labels!;
        }

        public async Task AssertOtherDatabaseSelectionIsDeniedAsync(ISurrealDbSharedMethods client, CancellationToken ct)
        {
            var response = await client.RawQuery(
                $"USE DB `{_otherDatabase}`; SELECT VALUE label FROM scope_probe:1;",
                cancellationToken: ct);
            AssertScopeDenied(response);
        }

        public async Task AssertOtherNamespaceSelectionIsDeniedAsync(ISurrealDbSharedMethods client, CancellationToken ct)
        {
            var response = await client.RawQuery(
                $"USE NS `{_otherNamespace}` DB isolated; SELECT VALUE label FROM scope_probe:1;",
                cancellationToken: ct);
            AssertScopeDenied(response);
        }

        private static void AssertScopeDenied(SurrealDbResponse response)
        {
            var error = response.FirstError.ShouldBeOfType<SurrealDbErrorResult>();
            error.Kind.ShouldBe(RpcErrorKind.NotAllowed, error.Details);
            if (response.Count > 1 && response[1].IsOk)
                response.GetValue<List<string>>(1).ShouldBeEmpty();
            Should.Throw<SurrealDb.Net.Exceptions.Response.ResponseUnsuccessfulException>(() => response.EnsureAllOks());
        }

        public async Task<IReadOnlyList<string>> ReadOtherDatabaseSentinelAsRootAsync(CancellationToken ct)
        {
            await Admin.Use(_namespace, _database, ct);
            var response = await Admin.RawQuery(
                $"USE NS `{_namespace}`; USE DB `{_otherDatabase}`; SELECT VALUE label FROM scope_probe:1;",
                cancellationToken: ct);
            response.EnsureAllOks();
            var labels = response.GetValue<List<string>>(2);
            labels.ShouldNotBeNull();
            return labels!;
        }

        public async Task<IReadOnlyList<string>> ReadOtherNamespaceSentinelAsRootAsync(CancellationToken ct)
        {
            await Admin.Use(_namespace, _database, ct);
            var response = await Admin.RawQuery(
                $"USE NS `{_otherNamespace}`; USE DB isolated; SELECT VALUE label FROM scope_probe:1;",
                cancellationToken: ct);
            response.EnsureAllOks();
            var labels = response.GetValue<List<string>>(2);
            labels.ShouldNotBeNull();
            return labels!;
        }

        public async Task DefineOtherDatabaseAndRequireSuccessAsync(ISurrealDbSharedMethods client, CancellationToken ct)
        {
            var response = await client.RawQuery(
                $"USE NS `{_namespace}`; USE DB `{_database}`; DEFINE DATABASE `{ForbiddenDatabase}`;",
                cancellationToken: ct);
            response.EnsureAllOks();
        }

        public async Task DefineTableInOtherDatabaseAndRequireSuccessAsync(ISurrealDbSharedMethods client, CancellationToken ct)
        {
            var response = await client.RawQuery(
                $"USE NS `{_namespace}`; USE DB `{_otherDatabase}`; DEFINE TABLE scope_other_ddl SCHEMALESS;",
                cancellationToken: ct);
            response.EnsureAllOks();
        }

        public async Task DefineTargetTableAndRequireSuccessAsync(ISurrealDbSharedMethods client, CancellationToken ct)
        {
            var response = await client.RawQuery("DEFINE TABLE IF NOT EXISTS scope_primary_ddl SCHEMALESS;", cancellationToken: ct);
            response.EnsureAllOks();
        }

        public async Task TargetTableExistsAsync(CancellationToken ct)
        {
            await Admin.Use(_namespace, _database, ct);
            var response = await Admin.RawQuery("INFO FOR TABLE scope_primary_ddl;", cancellationToken: ct);
            response.EnsureAllOks();
            response.Count.ShouldBeGreaterThan(0);
        }

        public async Task<bool> DatabaseExistsAsync(string database, CancellationToken ct)
        {
            await Admin.Use(_namespace, _database, ct);
            var response = await Admin.RawQuery("INFO FOR NS;", cancellationToken: ct);
            response.EnsureAllOks();
            var info = response.GetValue<NamespaceInfo>(0);
            info.ShouldNotBeNull();
            var databases = info!.Databases;
            databases.ShouldNotBeNull();
            databases!.ShouldContainKey(_database);
            return databases.ContainsKey(database);
        }

        public async Task<bool> OtherDatabaseTableExistsAsync(CancellationToken ct)
        {
            await Admin.Use(_namespace, _otherDatabase, ct);
            var response = await Admin.RawQuery("INFO FOR DB;", cancellationToken: ct);
            response.EnsureAllOks();
            var info = response.GetValue<DatabaseInfo>(0);
            info.ShouldNotBeNull();
            var tables = info!.Tables;
            tables.ShouldNotBeNull();
            tables!.ShouldContainKey("scope_probe");
            return tables.ContainsKey("scope_other_ddl");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_admin is not null)
                    await _admin.DisposeAsync();
            }
            finally
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    var identity = await DockerAsync(
                        ["inspect", "--format", $"{{{{.Name}}}}|{{{{index .Config.Labels \"{LabelKey}\"}}}}", _containerName],
                        timeout.Token,
                        tolerateFailure: true);
                    if (identity == $"/{_containerName}|{LabelValue}")
                        await DockerAsync(["rm", "-f", _containerName], timeout.Token, tolerateFailure: true);
                }
                catch
                {
                    // A failed cleanup must not obscure a test failure or remove an unverified container.
                }
            }
        }

        private async Task<IDocumentStore> CreateStoreAsync(SystemAuthenticationScope scope, CancellationToken ct)
        {
            var store = Documents.For(options =>
            {
                options.Endpoint = $"ws://127.0.0.1:{_port}/rpc";
                options.Namespace = _namespace;
                options.Database = _database;
                options.Username = RuntimeUsername;
                options.Password = RuntimePassword;
                options.SystemAuthenticationScope = scope;
                options.Schema.AutoCreate = false;
                options.Schema.AutoCreateDatabases = false;
                options.ProjectionBuild.EnsureStateTable = false;
                options.Functions.AutoCreateFunctions = false;
                options.Events.Enabled = false;
                options.Events.Triggers.AutoCreateTriggers = false;
                options.Schema.For<ScopeProbe>()
                    .TableName("scope_probe")
                    .Identity(document => document.Id)
                    .SetSchemaMode(SchemaMode.Flexible);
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

        private async Task ConnectAdminAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            Exception? lastFailure = null;
            while (!timeout.IsCancellationRequested)
            {
                var client = new SurrealDbClient($"ws://127.0.0.1:{_port}/rpc");
                try
                {
                    await client.Connect(timeout.Token);
                    await client.SignIn(new RootAuth { Username = RootUsername, Password = RootPassword }, timeout.Token);
                    var readiness = await client.RawQuery("RETURN 1;", cancellationToken: timeout.Token);
                    readiness.EnsureAllOks();
                    _admin = client;
                    return;
                }
                catch (Exception exception)
                {
                    lastFailure = exception;
                    await client.DisposeAsync();
                    await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
                }
            }

            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                $"The isolated system-account scope fixture did not become ready. Last failure: {lastFailure?.GetType().Name ?? "none"}.");
        }

        private async Task ProvisionAsync(CancellationToken ct)
        {
            await ExecuteAdminAsync($"DEFINE NAMESPACE IF NOT EXISTS `{_namespace}`;", ct);
            await ExecuteAdminAsync($"USE NS `{_namespace}`; DEFINE DATABASE IF NOT EXISTS `{_database}`;", ct);
            await Admin.Use(_namespace, _database, ct);
            await ExecuteAdminAsync($"DEFINE DATABASE IF NOT EXISTS `{_otherDatabase}`;", ct);
            await Admin.Use(_namespace, _otherDatabase, ct);
            await ExecuteAdminAsync("DEFINE TABLE IF NOT EXISTS scope_probe SCHEMALESS;", ct);
            await ExecuteAdminAsync("CREATE scope_probe:1 CONTENT { label: 'other-database-sentinel' };", ct);
            await ExecuteAdminAsync($"DEFINE NAMESPACE IF NOT EXISTS `{_otherNamespace}`;", ct);
            await ExecuteAdminAsync($"USE NS `{_otherNamespace}`; DEFINE DATABASE IF NOT EXISTS `isolated`;", ct);
            await Admin.Use(_otherNamespace, "isolated", ct);
            await ExecuteAdminAsync("DEFINE TABLE IF NOT EXISTS scope_probe SCHEMALESS;", ct);
            await ExecuteAdminAsync("CREATE scope_probe:1 CONTENT { label: 'other-namespace-sentinel' };", ct);
            await Admin.Use(_namespace, _database, ct);
            await ExecuteAdminAsync("DEFINE TABLE IF NOT EXISTS scope_probe SCHEMALESS;", ct);
            // SurrealDB's DEFINE USER grammar accepts a password literal here,
            // not a bound parameter. This is a fixed, synthetic fixture-only
            // credential; production provisioning must keep user input parameter-bound.
            await ExecuteAdminAsync(
                $"DEFINE USER IF NOT EXISTS `{RuntimeUsername}` ON DATABASE PASSWORD '{RuntimePassword}' ROLES OWNER;",
                ct);
        }

        private async Task ExecuteAdminAsync(
            string statement,
            CancellationToken ct,
            IReadOnlyDictionary<string, object?>? parameters = null)
        {
            var response = await Admin.RawQuery(statement, parameters, ct);
            response.EnsureAllOks();
        }

        private SurrealDbClient Admin => _admin ?? throw new InvalidOperationException("Fixture is not provisioned.");

        private static void AssertSingleLabel(IReadOnlyList<string> labels, string expected)
        {
            labels.Count.ShouldBe(1);
            labels[0].ShouldBe(expected);
        }

        private static async Task<int> ResolveMappedPortAsync(string containerName, CancellationToken ct)
        {
            var output = await DockerAsync(["port", containerName, "8000/tcp"], ct);
            var endpoint = output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .SingleOrDefault(value => value.StartsWith("127.0.0.1:", StringComparison.Ordinal));
            if (endpoint is null || !int.TryParse(endpoint[(endpoint.LastIndexOf(':') + 1)..], out var port) || port <= 0)
                throw new InvalidOperationException("Docker did not report a loopback port for the isolated system-account fixture.");
            return port;
        }

        private static async Task<string> DockerAsync(
            IReadOnlyList<string> arguments,
            CancellationToken ct,
            bool tolerateFailure = false)
        {
            var start = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start Docker for the isolated system-account fixture.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                _ = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                var standardOutput = await output;
                if (!tolerateFailure && process.ExitCode != 0)
                    throw new InvalidOperationException($"Docker command failed with exit code {process.ExitCode}.");
                return standardOutput.Trim();
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                        // The owned Docker client process exited between the state check and Kill.
                    }
                }

                throw;
            }
        }

        private sealed class NamespaceInfo
        {
            [Dahomey.Cbor.Attributes.CborProperty("databases")]
            public Dictionary<string, string> Databases { get; set; } = [];
        }

        private sealed class DatabaseInfo
        {
            [Dahomey.Cbor.Attributes.CborProperty("tables")]
            public Dictionary<string, string> Tables { get; set; } = [];
        }
    }
}
