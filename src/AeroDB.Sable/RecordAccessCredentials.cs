using Dahomey.Cbor.Attributes;
using SurrealDb.Net.Models.Auth;

namespace AeroDB.Sable;

/// <summary>
/// Credentials for a pre-provisioned SurrealDB record account, not a system user.
/// Authentication uses the store's fixed namespace/database and an access method
/// accepting <c>user</c> and <c>pass</c>. Keep these credentials out of logs.
/// </summary>
public sealed class RecordAccessCredentials
{
    /// <summary>The pre-provisioned database record access method.</summary>
    public string Access { get; init; } = string.Empty;

    /// <summary>The service record's username.</summary>
    public string Username { get; init; } = string.Empty;

    /// <summary>The service record's password, obtained from protected bootstrap.</summary>
    public string Password { get; init; } = string.Empty;
}

// Only this owned SDK boundary knows the driver's authentication payload.
// Classes intentionally have no generated record ToString exposing credentials.
internal sealed class RecordAccessSignIn : ScopeAuth
{
    [CborProperty("user")]
    public string Username { get; init; } = string.Empty;

    [CborProperty("pass")]
    public string Password { get; init; } = string.Empty;
}
