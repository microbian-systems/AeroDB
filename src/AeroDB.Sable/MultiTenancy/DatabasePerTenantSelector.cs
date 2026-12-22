using System.Collections.Concurrent;
using AeroDB.Sable.Internals.Cbor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SurrealDb.Net;

namespace AeroDB.Sable;

/// <summary>
/// Creates and caches <see cref="ISurrealDbClient"/> instances per tenant when
/// <see cref="TenancyStyle.DatabasePerTenant"/> is active. Each tenant gets its
/// own database: <c>{namespace}_{tenantId}</c>.
/// </summary>
public class DatabasePerTenantSelector : IAsyncDisposable
{
    private readonly StoreOptions _options;
    private readonly BearerCredentials? _bearer;
    private readonly ILogger<DatabasePerTenantSelector> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<ISurrealDbClient>>> _clients = new();
    private bool _disposed;

    public DatabasePerTenantSelector(StoreOptions options)
        : this(options, BearerCredentials.Capture(options)) { }

    internal DatabasePerTenantSelector(StoreOptions options, BearerCredentials? bearer)
    {
        _options = options;
        _bearer = bearer;
        _logger = options.LoggerFactory?.CreateLogger<DatabasePerTenantSelector>()
            ?? NullLogger<DatabasePerTenantSelector>.Instance;
    }

    /// <summary>
    /// Gets or creates an <see cref="ISurrealDbClient"/> for the specified tenant.
    /// Each tenant is isolated in its own database: <c>{namespace}_{tenantId}</c>.
    /// Uses <c>GetOrAdd</c> with <see cref="Lazy{T}"/> to ensure only one client
    /// is created per tenant, even under concurrent calls.
    /// </summary>
    public async Task<ISurrealDbClient> GetOrCreateClientAsync(string tenantId, CancellationToken ct = default)
    {
        BearerCredentials.Validate(_options, _bearer);
        var lazy = _clients.GetOrAdd(tenantId, _ => new Lazy<Task<ISurrealDbClient>>(
            () => CreateClientAsync(tenantId, ct)));

        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        catch when (_bearer is not null)
        {
            _clients.TryRemove(new KeyValuePair<string, Lazy<Task<ISurrealDbClient>>>(tenantId, lazy));
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Tenant bearer authentication failed.");
        }
    }

    private async Task<ISurrealDbClient> CreateClientAsync(string tenantId, CancellationToken ct)
    {
        var ns = _options.Namespace ?? "test";
        var dbName = $"{ns}_{tenantId}";

        ISurrealDbClient client;
        if (_options.ClientFactory is not null)
        {
            // Embedded/factory clients — each tenant gets its own isolated client instance
            client = _options.ClientFactory();
            AeroDBCborOptions.ConfigureClient(client);
        }
        else
        {
            // Remote clients — same endpoint, different namespace/database
            var builder = new SurrealDbOptionsBuilder()
                .WithEndpoint(_options.Endpoint)
                .WithNamespace(ns)
                .WithDatabase(dbName);
            if (_bearer is not null)
                builder.WithToken(_bearer.Tokens.Access);
            else
                builder.WithUsername(_options.Username ?? "root").WithPassword(_options.Password ?? "root");

            client = new SurrealDbClient(
                builder.Build(),
                configureCborOptions: AeroDBCborOptions.Configure);
        }

        try
        {
            await client.Connect(ct).ConfigureAwait(false);
            if (_bearer is not null && _options.ClientFactory is not null)
                await client.Authenticate(_bearer.Tokens, ct).ConfigureAwait(false);
            await client.Use(ns, dbName, ct).ConfigureAwait(false);
        }
        catch when (_bearer is not null)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _logger.LogInformation("Created tenant database: {Database} for tenant {Tenant}", dbName, tenantId);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var kvp in _clients)
        {
            if (kvp.Value.IsValueCreated)
            {
                try
                {
                    var client = await kvp.Value.Value.ConfigureAwait(false);
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (_bearer is not null)
                        _logger.LogWarning("Error disposing bearer-authenticated tenant client.");
                    else
                        _logger.LogWarning(ex, "Error disposing client for tenant {TenantId}", kvp.Key);
                }
            }
        }

        _clients.Clear();
    }
}
