using System.Diagnostics;
using AeroDB.Sable;
using Dahomey.Cbor.Attributes;
using SurrealDb.Net;
using SurrealDb.Net.Models;
using SurrealDb.Net.Models.Auth;

namespace AeroDB.Sable.Server.Tests;

/// <summary>
/// Real-server regressions for record-access permissions that filter a CREATE
/// into an empty successful result. This is intentionally not an embedded test:
/// the access definition and database permission engine must make the decision.
/// </summary>
[Category("ServerIntegration")]
[NotInParallel]
public sealed class RequiredMutationResultServerTests
{
    [Test]
    public async Task Permission_filtered_explicit_id_insert_fails_redacted_and_rolls_back_the_preceding_allowed_sibling(
        CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await using var store = await fixture.CreateRecordAccessStoreAsync(ct);

        await using (var write = await store.LightweightSessionAsync(ct))
        {
            write.Store(new AllowedSibling { Id = 701, Label = "must-roll-back" });
            write.Insert(new DeniedExplicitPoco
            {
                Id = 702,
                Label = "filtered-create",
                Payload = [0, 127, 128, 255]
            });

            var exception = await Should.ThrowAsync<InvalidOperationException>(
                () => write.SaveChangesAsync(ct));

            exception.Message.ShouldNotBeNullOrWhiteSpace();
            exception.ToString().ShouldNotContain(fixture.RecordPassword);
        }

        (await fixture.CountAsync("required_mutation_allowed", ct)).ShouldBe(0);
        (await fixture.CountAsync("required_mutation_denied", ct)).ShouldBe(0);
    }

    [Test]
    public async Task Permission_filtered_explicit_id_poco_store_upsert_fails_and_rolls_back_the_preceding_allowed_sibling(CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await AssertDeniedRequiredWriteRollsBackAsync(
            fixture,
            session => session.Store(new DeniedExplicitPoco { Id = 703, Label = "filtered-upsert", Payload = [1, 2, 3] }),
            "required_mutation_denied",
            ct);
    }

    [Test]
    public async Task Permission_filtered_automatic_identity_insert_fails_and_rolls_back_the_preceding_allowed_sibling(CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await AssertDeniedRequiredWriteRollsBackAsync(
            fixture,
            session => session.Insert(new DeniedAutomaticPoco { Label = "automatic-insert", Payload = [4, 5, 6] }),
            "required_mutation_denied_auto",
            ct);
    }

    [Test]
    public async Task Permission_filtered_automatic_identity_store_fails_and_rolls_back_the_preceding_allowed_sibling(CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await AssertDeniedRequiredWriteRollsBackAsync(
            fixture,
            session => session.Store(new DeniedAutomaticPoco { Label = "automatic-store", Payload = [7, 8, 9] }),
            "required_mutation_denied_auto",
            ct);
    }

    [Test]
    public async Task Permission_filtered_irecord_store_upsert_fails_and_rolls_back_the_preceding_allowed_sibling(CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await AssertDeniedRequiredWriteRollsBackAsync(
            fixture,
            session => session.Store(new DeniedRecord
            {
                Id = RecordId.From("required_mutation_denied_record", "706"),
                Label = "record-upsert",
                Payload = [10, 11, 12]
            }),
            "required_mutation_denied_record",
            ct);
    }

    [Test]
    public async Task Permission_filtered_validated_create_fails_and_rolls_back_the_preceding_allowed_sibling(CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await AssertDeniedRequiredWriteRollsBackAsync(
            fixture,
            session => session.QueueRecordMutation(ValidatedRecordMutation.Create(
                RecordId.From("required_mutation_denied", "707"),
                new Dictionary<string, object?>
                {
                    ["label"] = "validated-create",
                    ["payload"] = new byte[] { 13, 14, 15 }
                })),
            "required_mutation_denied",
            ct);
    }

    [Test]
    public async Task Allowed_record_access_create_and_upsert_round_trip_native_binary_values(CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await using var store = await fixture.CreateRecordAccessStoreAsync(ct);
        var document = new AllowedBinaryPoco { Id = 708, Label = "allowed-native", Payload = [0, 127, 128, 255] };

        await using (var write = await store.LightweightSessionAsync(ct))
        {
            write.Insert(document);
            await write.SaveChangesAsync(ct);
        }

        document.Label = "allowed-native-upsert";
        await using (var write = await store.LightweightSessionAsync(ct))
        {
            write.Store(document);
            await write.SaveChangesAsync(ct);
        }

        var nativeShape = await fixture.ReadAllowedNativeShapeAsync(document.Id, ct);
        nativeShape.IsBytes.ShouldBeTrue();
        nativeShape.Label.ShouldBe(document.Label);
        await using var reader = await store.LightweightSessionAsync(ct);
        var roundTripped = await reader.LoadAsync<AllowedBinaryPoco>(document.Id, ct);
        roundTripped.ShouldNotBeNull();
        roundTripped!.Payload.ShouldBe(document.Payload);
    }

    [Test]
    public async Task Permission_filtered_update_and_delete_remain_noops_without_required_create_semantics(CancellationToken ct)
    {
        await using var fixture = await PermissionFilteredWriteFixture.StartAsync(ct);
        await fixture.SeedDeniedAsync(709, "unchanged", ct);
        await using var store = await fixture.CreateRecordAccessStoreAsync(ct);

        await using (var update = await store.LightweightSessionAsync(ct))
        {
            update.Update(new DeniedExplicitPoco { Id = 709, Label = "must-not-update", Payload = [16] });
            await update.SaveChangesAsync(ct);
        }
        await using (var delete = await store.LightweightSessionAsync(ct))
        {
            delete.Delete(new DeniedExplicitPoco { Id = 709 });
            await delete.SaveChangesAsync(ct);
        }

        (await fixture.ReadDeniedLabelAsync(709, ct)).ShouldBe("unchanged");
    }

    private static async Task AssertDeniedRequiredWriteRollsBackAsync(
        PermissionFilteredWriteFixture fixture,
        Action<IDocumentSession> queueDeniedWrite,
        string deniedTable,
        CancellationToken ct)
    {
        await using var store = await fixture.CreateRecordAccessStoreAsync(ct);
        await using var write = await store.LightweightSessionAsync(ct);
        write.Store(new AllowedSibling { Id = fixture.NextSiblingId(), Label = "must-roll-back" });
        queueDeniedWrite(write);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => write.SaveChangesAsync(ct));
        exception.Message.ShouldNotBeNullOrWhiteSpace();
        exception.ToString().ShouldNotContain(fixture.RecordPassword);
        (await fixture.CountAsync("required_mutation_allowed", ct)).ShouldBe(0);
        (await fixture.CountAsync(deniedTable, ct)).ShouldBe(0);
    }

    public sealed class AllowedSibling : SableDocument<long>
    {
        public string Label { get; set; } = string.Empty;
    }

    public sealed class DeniedExplicitPoco
    {
        public long Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = [];
    }

    public sealed class DeniedAutomaticPoco
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = [];
    }

    public sealed class DeniedRecord : IRecord
    {
        [System.Text.Json.Serialization.JsonConverter(typeof(SurrealDb.Net.Json.ReadOnlyRecordIdJsonConverter))]
        [CborProperty("id")]
        [CborIgnoreIfDefault]
        public RecordId? Id { get; set; }

        public string Label { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = [];
    }

    public sealed class AllowedBinaryPoco
    {
        public long Id { get; set; }
        public string Label { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = [];
    }

    private sealed class PermissionFilteredWriteFixture : IAsyncDisposable
    {
        private const string AdminUsername = "required_mutation_admin";
        private const string AdminPassword = "required-mutation-admin-local-only";
        private const string Access = "required_mutation_service";
        private const string RecordUsername = "required-mutation-worker";
        private readonly string _containerName;
        private int _port;
        private readonly string _namespace;
        private readonly string _database;
        private SurrealDbClient? _admin;
        private long _nextSiblingId = 800;

        private PermissionFilteredWriteFixture(string containerName, string suffix)
        {
            _containerName = containerName;
            _namespace = $"required_mutation_{suffix}";
            _database = $"writes_{suffix}";
        }

        public string RecordPassword { get; } = "required-mutation-record-local-only";

        public static async Task<PermissionFilteredWriteFixture> StartAsync(CancellationToken ct)
        {
            var fixture = new PermissionFilteredWriteFixture(
                $"aerodb-required-mutation-{Guid.NewGuid():N}",
                Guid.NewGuid().ToString("N"));
            await DockerAsync(
                [
                    "run", "-d", "--rm", "--name", fixture._containerName,
                    "--label", "aerodb.testfixture=required-mutation-result",
                    "-p", "127.0.0.1::8000", "surrealdb/surrealdb:v4.0.2@sha256:78f3d9b702c9c5b4d8b3906d53b9936c641d20c6427a1414978deda5523f47a6",
                    "start", "--user", AdminUsername, "--pass", AdminPassword, "memory"
                ],
                ct);
            try
            {
                fixture._port = await ResolveMappedPortAsync(fixture._containerName, ct);
                await fixture.ConnectAdminAsync(ct);
                await fixture.ProvisionAsync(ct);
                await fixture.ProveRecordAccessPermissionFilterAsync(ct);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task<IDocumentStore> CreateRecordAccessStoreAsync(CancellationToken ct)
        {
            var store = Documents.For(options =>
            {
                options.Endpoint = $"ws://127.0.0.1:{_port}/rpc";
                options.Namespace = _namespace;
                options.Database = _database;
                options.Schema.AutoCreate = false;
                options.Schema.AutoCreateDatabases = false;
                options.ProjectionBuild.EnsureStateTable = false;
                options.Functions.AutoCreateFunctions = false;
                options.Events.Enabled = false;
                options.Events.Triggers.AutoCreateTriggers = false;
                options.RecordAccess = new RecordAccessCredentials
                {
                    Access = Access,
                    Username = RecordUsername,
                    Password = RecordPassword
                };
                options.Schema.For<AllowedSibling>()
                    .TableName("required_mutation_allowed")
                    .Identity(document => document.Id)
                    .SetSchemaMode(SchemaMode.Flexible);
                options.Schema.For<DeniedExplicitPoco>()
                    .TableName("required_mutation_denied")
                    .Identity(document => document.Id)
                    .SetSchemaMode(SchemaMode.Flexible);
                options.Schema.For<DeniedAutomaticPoco>()
                    .TableName("required_mutation_denied_auto")
                    .Identity(document => document.Id)
                    .SetSchemaMode(SchemaMode.Flexible);
                options.Schema.For<DeniedRecord>()
                    .TableName("required_mutation_denied_record")
                    .SetSchemaMode(SchemaMode.Flexible);
                options.Schema.For<AllowedBinaryPoco>()
                    .TableName("required_mutation_allowed")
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

        public async Task<long> CountAsync(string table, CancellationToken ct)
        {
            var response = await Admin.RawQuery(
                $"RETURN array::len((SELECT id FROM `{table}`));",
                cancellationToken: ct);
            response.EnsureAllOks();
            return response.GetValue<long>(0);
        }

        public long NextSiblingId() => Interlocked.Increment(ref _nextSiblingId);

        public async Task SeedDeniedAsync(long id, string label, CancellationToken ct)
        {
            await ExecuteAdminAsync(
                "CREATE type::record('required_mutation_denied', $id) CONTENT { label: $label, payload: $payload };",
                ct,
                new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["label"] = label,
                    ["payload"] = new byte[] { 0 }
                });
        }

        public async Task<string?> ReadDeniedLabelAsync(long id, CancellationToken ct)
        {
            var response = await Admin.RawQuery(
                "SELECT VALUE label FROM required_mutation_denied WHERE id = type::record('required_mutation_denied', $id);",
                new Dictionary<string, object?> { ["id"] = id },
                ct);
            response.EnsureAllOks();
            return (response.GetValue<List<string>>(0) ?? []).SingleOrDefault();
        }

        public async Task<(bool IsBytes, string? Label)> ReadAllowedNativeShapeAsync(long id, CancellationToken ct)
        {
            var bytesResponse = await Admin.RawQuery(
                "SELECT VALUE type::is_bytes(payload) FROM required_mutation_allowed WHERE id = type::record('required_mutation_allowed', $id);",
                new Dictionary<string, object?> { ["id"] = id },
                ct);
            bytesResponse.EnsureAllOks();
            var labelResponse = await Admin.RawQuery(
                "SELECT VALUE label FROM required_mutation_allowed WHERE id = type::record('required_mutation_allowed', $id);",
                new Dictionary<string, object?> { ["id"] = id },
                ct);
            labelResponse.EnsureAllOks();
            return (
                (bytesResponse.GetValue<List<bool>>(0) ?? []).ShouldHaveSingleItem(),
                (labelResponse.GetValue<List<string>>(0) ?? []).SingleOrDefault());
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
                        ["inspect", "--format", "{{.Name}}|{{index .Config.Labels \"aerodb.testfixture\"}}", _containerName],
                        timeout.Token,
                        tolerateFailure: true);
                    if (identity.Trim() == $"/{_containerName}|required-mutation-result")
                    {
                        await DockerAsync(["rm", "-f", _containerName], timeout.Token, tolerateFailure: true);
                    }
                }
                catch
                {
                    // Dispose must never risk removing a container it cannot positively identify.
                }
            }
        }

        private SurrealDbClient Admin => _admin ?? throw new InvalidOperationException("Fixture is not provisioned.");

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
                    await client.SignIn(new RootAuth { Username = AdminUsername, Password = AdminPassword }, timeout.Token);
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
                $"The isolated record-access SurrealDB fixture did not become ready. Last failure: {lastFailure?.GetType().Name ?? "none"}.");
        }

        private async Task ProveRecordAccessPermissionFilterAsync(CancellationToken ct)
        {
            await using var runtime = new SurrealDbClient($"ws://127.0.0.1:{_port}/rpc");
            await runtime.Connect(ct);
            await runtime.SignIn(
                new FixtureRecordAccessAuth
                {
                    Namespace = _namespace,
                    Database = _database,
                    Access = Access,
                    Username = RecordUsername,
                    Password = RecordPassword
                },
                ct);

            var allowedCount = await runtime.RawQuery(
                "RETURN array::len((SELECT id FROM required_mutation_allowed));",
                cancellationToken: ct);
            allowedCount.EnsureAllOks();
            allowedCount.GetValue<long>(0).ShouldBe(0);

            var deniedCreate = await runtime.RawQuery(
                "CREATE required_mutation_denied:700 CONTENT { label: 'filtered-preflight' };",
                cancellationToken: ct);
            deniedCreate.EnsureAllOks();
            (deniedCreate.GetValue<List<object>>(0) ?? []).ShouldBeEmpty();
        }

        private async Task ProvisionAsync(CancellationToken ct)
        {
            await ExecuteAdminAsync($"DEFINE NAMESPACE IF NOT EXISTS `{_namespace}`;", ct);
            await ExecuteAdminAsync($"USE NS `{_namespace}`; DEFINE DATABASE IF NOT EXISTS `{_database}`;", ct);
            await Admin.Use(_namespace, _database, ct);
            await ExecuteAdminAsync("DEFINE TABLE IF NOT EXISTS required_mutation_identity SCHEMAFULL PERMISSIONS NONE;", ct);
            await ExecuteAdminAsync("DEFINE FIELD IF NOT EXISTS username ON TABLE required_mutation_identity TYPE string;", ct);
            await ExecuteAdminAsync("DEFINE FIELD IF NOT EXISTS password_hash ON TABLE required_mutation_identity TYPE string PERMISSIONS FOR select NONE;", ct);
            await ExecuteAdminAsync(
                "CREATE required_mutation_identity:1 CONTENT { username: $username, password_hash: crypto::argon2::generate($password) };",
                ct,
                new Dictionary<string, object?>
                {
                    ["username"] = RecordUsername,
                    ["password"] = RecordPassword
                });
            await ExecuteAdminAsync(
                $"DEFINE ACCESS {Access} ON DATABASE TYPE RECORD SIGNIN (SELECT * FROM required_mutation_identity WHERE username = $user AND crypto::argon2::compare(password_hash, $pass)) DURATION FOR TOKEN 5m, FOR SESSION 5m;",
                ct);

            const string principal = "$auth.id = required_mutation_identity:1 AND $access = 'required_mutation_service'";
            await ExecuteAdminAsync(
                $"DEFINE TABLE IF NOT EXISTS required_mutation_allowed SCHEMALESS PERMISSIONS FOR select, create, update WHERE {principal} FOR delete NONE;",
                ct);
            await ExecuteAdminAsync(
                $"DEFINE TABLE IF NOT EXISTS required_mutation_denied SCHEMALESS PERMISSIONS FOR select WHERE {principal} FOR create, update, delete NONE;",
                ct);
            await ExecuteAdminAsync(
                $"DEFINE TABLE IF NOT EXISTS required_mutation_denied_auto SCHEMALESS PERMISSIONS FOR select WHERE {principal} FOR create, update, delete NONE;",
                ct);
            await ExecuteAdminAsync(
                $"DEFINE TABLE IF NOT EXISTS required_mutation_denied_record SCHEMALESS PERMISSIONS FOR select WHERE {principal} FOR create, update, delete NONE;",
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

        private static async Task<int> ResolveMappedPortAsync(string containerName, CancellationToken ct)
        {
            var output = await DockerAsync(["port", containerName, "8000/tcp"], ct);
            var endpoint = output.Trim();
            var separator = endpoint.LastIndexOf(':');
            if (separator < 0 || !int.TryParse(endpoint[(separator + 1)..], out var port))
                throw new InvalidOperationException("Docker did not report a loopback port for the isolated SurrealDB fixture.");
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
                ?? throw new InvalidOperationException("Could not start Docker for the isolated SurrealDB fixture.");

            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (!tolerateFailure && process.ExitCode != 0)
                throw new InvalidOperationException($"Docker command failed ({process.ExitCode}): {await error}{await output}");
            return await output;
        }

        private sealed class FixtureRecordAccessAuth : ScopeAuth
        {
            [CborProperty("user")]
            public string Username { get; init; } = string.Empty;

            [CborProperty("pass")]
            public string Password { get; init; } = string.Empty;
        }
    }
}
