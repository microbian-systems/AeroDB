using AeroDB.Sable;
using Wolverine.Runtime;

namespace AeroDB.WolverineFx;

/// <summary>
/// Opens an outbox-enrolled document session for the configured coordinator
/// (ROOT) store. It accepts a freshly constructed, unassigned message context
/// or the server-reserved <c>main</c>/<c>default</c> selectors, and deliberately
/// rejects customer-tagged contexts; tenant work must use
/// <see cref="IAeroDBTenantedOutboxedSessionFactory"/>. Assigning
/// <see cref="MessageContext.TenantId"/> to <see langword="null"/> is not
/// equivalent to leaving it unassigned in stock Wolverine.
/// </summary>
public interface IAeroDBRootOutboxedSessionFactory
{
    /// <summary>Opens an outbox-enrolled session for an admitted ROOT context.</summary>
    Task<IDocumentSession> OpenSessionAsync(
        MessageContext context,
        CancellationToken cancellationToken = default);
}
