using System.Diagnostics;
using System.ComponentModel.DataAnnotations.Schema;
using AeroDB.Sable;
using Shouldly;
using TUnit.Core;

namespace AeroDB.Tests;

public sealed class SchemalessFlexibleFieldServerTests
{
    [Test]
    [Category("ServerIntegration")]
    [NotInParallel]
    public async Task Schemaless_and_schemafull_object_fields_initialize_repeatedly_and_roundtrip_nested_object_and_array_values(CancellationToken ct)
    {
        await using var fixture = await Fixture.StartAsync(ct);
        await using (var first = await fixture.CreateStoreAsync(ct)) { }
        await using var store = await fixture.CreateStoreAsync(ct);
        await WriteAndReadAsync(store, new SchemalessFlexibleFieldDefinitionTests.SchemalessFlexibleDocument { Id = 101, Payload = new() { Known = "schemaless" }, Payloads = [new() { Known = "schemaless" }] }, "schemaless");
        await AssertDynamicNestedValuesAsync(store, "schemaless_flexible_document", 102, ct);
        await WriteAndReadAsync(store, new StrictFlexibleDocument { Id = 202, Payload = new() { Known = "schemafull" }, Payloads = [new() { Known = "schemafull" }] }, "schemafull");
        await AssertDynamicNestedValuesAsync(store, "strict_flexible_document", 203, ct);
    }

    private static async Task WriteAndReadAsync<T>(IDocumentStore store, T document, string expected) where T : SableDocument<long>
    {
        await using (var session = await store.OpenSessionAsync(new SessionOptions { Tracking = DocumentTracking.None })) { session.Store(document); await session.SaveChangesAsync(); }
        await using var query = await store.QuerySessionAsync();
        var saved = (await query.Query<T>().ToListAsync()).Single(x => x.Id == document.Id);
        saved.ShouldBeOfType<T>();
        switch (saved)
        {
            case SchemalessFlexibleFieldDefinitionTests.SchemalessFlexibleDocument flexible:
                flexible.Payload!.Known.ShouldBe(expected);
                flexible.Payloads.Single().Known.ShouldBe(expected);
                break;
            case StrictFlexibleDocument strict:
                strict.Payload!.Known.ShouldBe(expected);
                strict.Payloads.Single().Known.ShouldBe(expected);
                break;
            default:
                throw new InvalidOperationException("Unexpected schema regression fixture type.");
        }
    }

    private static async Task AssertDynamicNestedValuesAsync(IDocumentStore store, string table, long id, CancellationToken ct)
    {
        var create = await store.Client.RawQuery($"CREATE {table}:{id} CONTENT {{ payload: {{ known: 'typed', arbitrary: {{ source: 'sam.gov' }} }}, payloads: [{{ known: 'typed-array', arbitrary: {{ formula: '=SUM(A1:A2)' }} }}] }};", null, ct);
        create.EnsureAllOks();
        var read = await store.Client.RawQuery($"SELECT payload.arbitrary.source AS source, payloads[0].arbitrary.formula AS formula FROM {table}:{id};", null, ct);
        read.EnsureAllOks();
        var value = read.GetValue<List<DynamicProbe>>(0)!.Single();
        value.Source.ShouldBe("sam.gov"); value.Formula.ShouldBe("=SUM(A1:A2)");
    }

    private sealed class Fixture(string container, string database, int port) : IAsyncDisposable
    {
        private const string User = "schemaless_test";
        private const string Password = "schemaless-local-only";
        public static async Task<Fixture> StartAsync(CancellationToken ct)
        {
            var name = $"aerodb-schemaless-{Guid.NewGuid():N}";
            var cleanup = new Fixture(name, string.Empty, 0);
            try
            {
                await DockerAsync(["run", "-d", "--rm", "--name", name, "--label", "aerodb.testfixture=schemaless-flexible", "-p", "127.0.0.1::8000", "surrealdb/surrealdb:v4.0.2@sha256:78f3d9b702c9c5b4d8b3906d53b9936c641d20c6427a1414978deda5523f47a6", "start", "--user", User, "--pass", Password, "memory"], ct);
                var ports = await DockerAsync(["port", name, "8000/tcp"], ct);
                var value = ports.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Single(x => x.StartsWith("127.0.0.1:", StringComparison.Ordinal));
                if (!int.TryParse(value[(value.LastIndexOf(':') + 1)..], out var port) || port <= 0)
                    throw new InvalidOperationException("Docker did not assign a loopback port.");
                var fixture = new Fixture(name, $"schemaless_{Guid.NewGuid():N}", port);
                await fixture.WaitReadyAsync(ct);
                return fixture;
            }
            catch
            {
                try { await cleanup.DisposeAsync(); }
                catch (Exception cleanupFailure)
                {
                    // Preserve the startup failure; report only a non-secret cleanup type.
                    Console.Error.WriteLine($"Fixture cleanup failed: {cleanupFailure.GetType().Name}");
                }
                throw;
            }
        }
        public async Task<IDocumentStore> CreateStoreAsync(CancellationToken ct)
        {
            var store = Documents.For(options =>
            {
                options.Endpoint = $"ws://127.0.0.1:{port}/rpc"; options.Namespace = "schemaless"; options.Database = database; options.Username = User; options.Password = Password;
                options.Schema.For<SchemalessFlexibleFieldDefinitionTests.SchemalessFlexibleDocument>().SetSchemaMode(SchemaMode.Flexible);
                options.Schema.For<StrictFlexibleDocument>().SetSchemaMode(SchemaMode.Strict);
            });
            try { await store.InitializeAsync(ct); return store; }
            catch { await store.DisposeAsync(); throw; }
        }
        private async Task WaitReadyAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            Exception? last = null;
            while (!timeout.IsCancellationRequested)
            {
                try
                {
                    var store = Documents.For(options => { options.Endpoint = $"ws://127.0.0.1:{port}/rpc"; options.Namespace = "schemaless"; options.Database = database; options.Username = User; options.Password = Password; });
                    try { if ((await store.GetVersionAsync(timeout.Token))?.Contains("4.0.2", StringComparison.Ordinal) == true) return; }
                    finally { await store.DisposeAsync(); }
                }
                catch (Exception ex) { last = ex; }
                await Task.Delay(250, timeout.Token);
            }
            throw new InvalidOperationException($"The isolated schemaless fixture did not become ready: {last?.Message}", last);
        }
        public async ValueTask DisposeAsync() { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var identity = await DockerAsync(["inspect", "--format", "{{.Name}}|{{index .Config.Labels \"aerodb.testfixture\"}}", container], timeout.Token, true); if (identity == $"/{container}|schemaless-flexible") await DockerAsync(["rm", "-f", container], timeout.Token, true); }
        private static async Task<string> DockerAsync(IReadOnlyList<string> arguments, CancellationToken ct, bool tolerateFailure = false)
        {
            var info = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Docker.");
            var output = process.StandardOutput.ReadToEndAsync(ct); var error = process.StandardError.ReadToEndAsync(ct); await process.WaitForExitAsync(ct);
            var text = await output; if (!tolerateFailure && process.ExitCode != 0) throw new InvalidOperationException($"Docker command failed: {await error}{text}"); return text.Trim();
        }
    }
}

public sealed class DynamicProbe { [Column("source")] public string Source { get; set; } = string.Empty; [Column("formula")] public string Formula { get; set; } = string.Empty; }

public sealed class StrictFlexibleDocument : SableDocument<long>
{
    public SchemalessFlexibleFieldDefinitionTests.FlexiblePayload? Payload { get; set; }
    public List<SchemalessFlexibleFieldDefinitionTests.FlexiblePayload> Payloads { get; set; } = [];
}
