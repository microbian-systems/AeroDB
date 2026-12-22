using AeroDB.Sable.Internals.Cbor;
using SurrealDb.Net;
using SurrealDb.Net.Models.Auth;

namespace AeroDB.Sable;

// StoreOptions is mutable. Bind a bearer to its original destination for the
// lifetime of the store, including clients created lazily for other tenants.
internal sealed class BearerCredentials
{
    private readonly string _endpoint;
    private readonly string? _namespace;
    private readonly string? _database;
    private readonly TenancyStyle _tenancy;
    private readonly Func<ISurrealDbClient>? _factory;
    internal Tokens Tokens { get; }

    private BearerCredentials(StoreOptions options, string token)
    {
        _endpoint = options.Endpoint;
        _namespace = options.Namespace;
        _database = options.Database;
        _tenancy = options.TenancyStyle;
        _factory = options.ClientFactory;
        Tokens = AeroDBCborOptions.ReadBearerToken(token);
    }

    internal static BearerCredentials? Capture(StoreOptions options) =>
        string.IsNullOrWhiteSpace(options.Token) ? null : new(options, options.Token);

    internal static void Validate(StoreOptions options, BearerCredentials? bearer)
    {
        if (options.Token != bearer?.Tokens.Access ||
            (bearer is not null && (options.Endpoint != bearer._endpoint ||
                options.Namespace != bearer._namespace || options.Database != bearer._database ||
                options.TenancyStyle != bearer._tenancy || !ReferenceEquals(options.ClientFactory, bearer._factory) ||
                options.SystemAuthenticationScope != SystemAuthenticationScope.Root ||
                options.RecordAccess is not null || !string.IsNullOrEmpty(options.Username) ||
                !string.IsNullOrEmpty(options.Password))))
            throw new InvalidOperationException("Bearer authentication configuration is invalid or was changed after store construction.");
    }
}
