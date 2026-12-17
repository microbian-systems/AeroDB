using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SurrealDb.Net.Models;
using SurrealDb.Net.Models.LiveQuery;

namespace AeroDB.Sable.LiveQuery;

internal sealed class SurrealAeroDBLiveQuery<T> : IAeroDBLiveQuery<T> where T : class
{
    private readonly Channel<AeroDBLiveChange<T>> _channel;
    private readonly SurrealDbLiveQuery<Dictionary<string, object?>>? _sdkLive;
    private readonly IAsyncEnumerable<SurrealDbLiveQueryResponse>? _testSource;
    private readonly IReadOnlyList<Action<T>>? _onCreated;
    private readonly IReadOnlyList<Action<T>>? _onUpdated;
    private readonly IReadOnlyList<Action<T>>? _onDeleted;
    private readonly IReadOnlyList<Action>? _onOpen;
    private readonly ILogger<SurrealAeroDBLiveQuery<T>> _logger;
    private readonly StoreOptions _options;
    private readonly CancellationTokenSource _cts = new();

    private Task? _readLoop;
    private Task? _callbackLoop;
    private int _changesConsumed; // 0 = available, 1 = consumed, guards against double-enumeration
    private int _stopping;
    private int _disposed;
    private bool _closeWritten;

    /// <summary>
    /// Production constructor: wraps a real <see cref="SurrealDbLiveQuery{T}"/> from the SDK.
    /// </summary>
    internal SurrealAeroDBLiveQuery(
        SurrealDbLiveQuery<Dictionary<string, object?>> sdkLive,
        IReadOnlyList<Action<T>>? onCreated,
        IReadOnlyList<Action<T>>? onUpdated,
        IReadOnlyList<Action<T>>? onDeleted,
        IReadOnlyList<Action>? onOpen,
        int channelCapacity,
        BoundedChannelFullMode fullMode,
        ILogger<SurrealAeroDBLiveQuery<T>> logger,
        StoreOptions options)
        : this(onCreated, onUpdated, onDeleted, onOpen, channelCapacity, fullMode, logger, options)
    {
        _sdkLive = sdkLive;
    }

    /// <summary>
    /// Test constructor: accepts a direct <see cref="IAsyncEnumerable{SurrealDbLiveQueryResponse}"/>
    /// so tests can feed controlled response sequences without needing a real SDK live query.
    /// </summary>
    internal SurrealAeroDBLiveQuery(
        IAsyncEnumerable<SurrealDbLiveQueryResponse> source,
        IReadOnlyList<Action<T>>? onCreated,
        IReadOnlyList<Action<T>>? onUpdated,
        IReadOnlyList<Action<T>>? onDeleted,
        IReadOnlyList<Action>? onOpen,
        int channelCapacity,
        BoundedChannelFullMode fullMode,
        ILogger<SurrealAeroDBLiveQuery<T>> logger,
        StoreOptions? options = null)
        : this(onCreated, onUpdated, onDeleted, onOpen, channelCapacity, fullMode, logger, options ?? new StoreOptions())
    {
        _testSource = source;
    }

    private SurrealAeroDBLiveQuery(
        IReadOnlyList<Action<T>>? onCreated,
        IReadOnlyList<Action<T>>? onUpdated,
        IReadOnlyList<Action<T>>? onDeleted,
        IReadOnlyList<Action>? onOpen,
        int channelCapacity,
        BoundedChannelFullMode fullMode,
        ILogger<SurrealAeroDBLiveQuery<T>> logger,
        StoreOptions options)
    {
        _onCreated = onCreated;
        _onUpdated = onUpdated;
        _onDeleted = onDeleted;
        _onOpen = onOpen;
        _logger = logger;
        _options = options;

        _channel = Channel.CreateBounded<AeroDBLiveChange<T>>(
            new BoundedChannelOptions(channelCapacity)
            {
                FullMode = fullMode,
                SingleWriter = true,
                SingleReader = false
            });
    }

    /// <summary>
    /// C1 FIXED: explicit start — caller observes Open event after this returns.
    /// Fires the SDK read loop and, if callbacks are registered, the callback dispatch loop.
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        _readLoop = Task.Run(() => ReadFromSdkAsync(ct));
        _logger.LogDebug("Live query read loop started for {Type}", typeof(T).Name);

        bool hasCallbacks = (_onCreated is { Count: > 0 })
                         || (_onUpdated is { Count: > 0 })
                         || (_onDeleted is { Count: > 0 })
                         || (_onOpen is { Count: > 0 });

        if (hasCallbacks)
        {
            _callbackLoop = Task.Run(() => DispatchCallbacksAsync());
            _logger.LogDebug("Live query callback loop started for {Type}", typeof(T).Name);
        }
    }

    /// <summary>
    /// Pulls <see cref="SurrealDbLiveQueryResponse"/> items from the SDK's <see cref="IAsyncEnumerable{T}"/>,
    /// maps them to <see cref="AeroDBLiveChange{T}"/>, and writes them into the bounded channel.
    /// On completion or failure, the channel writer is completed via <see cref="ChannelWriter{T}.TryComplete"/>.
    /// </summary>
    private async Task ReadFromSdkAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var readToken = linkedCts.Token;
        // Use test source if provided, otherwise read from the SDK live query
        var source = _testSource ?? _sdkLive!;

        try
        {
            await foreach (var response in source.WithCancellation(readToken).ConfigureAwait(false))
            {
                var change = MapToAeroDBChange(response);
                await _channel.Writer.WriteAsync(change, readToken).ConfigureAwait(false);
                if (change.Action == AeroDBLiveAction.Closed) _closeWritten = true;
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown — expected when StopAsync or DisposeAsync cancels the CTS
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live query read loop failed for {Type}", typeof(T).Name);
        }
        finally
        {
            // Cancellation may beat the SDK's local KILL response. Publish closure
            // before completion when there is room, without blocking disposal on a
            // full bounded channel that no consumer is draining.
            if (_sdkLive is not null && Volatile.Read(ref _stopping) != 0 && !_closeWritten)
                _channel.Writer.TryWrite(new AeroDBLiveChange<T>(
                    AeroDBLiveAction.Closed, null, default, SurrealDbLiveQueryClosureReason.QueryKilled));
            _channel.Writer.TryComplete();
            _logger.LogDebug("Live query read loop completed for {Type}", typeof(T).Name);
        }
    }

    /// <summary>
    /// C3 FIXED: each callback wrapped in try/catch via <see cref="InvokeSafe"/>.
    /// One bad handler does not kill the dispatch loop.
    /// Reads from the bounded channel and dispatches to the appropriate callback lists.
    /// </summary>
    private async Task DispatchCallbacksAsync()
    {
        await foreach (var change in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            switch (change.Action)
            {
                case AeroDBLiveAction.Open:
                    if (_onOpen is not null)
                    {
                        foreach (var handler in _onOpen)
                            InvokeOpenSafe(handler);
                    }
                    break;

                case AeroDBLiveAction.Created when change.Document is not null:
                    if (_onCreated is not null)
                    {
                        foreach (var handler in _onCreated)
                        {
                            InvokeSafe(handler, change.Document, "OnCreated");
                        }
                    }
                    break;

                case AeroDBLiveAction.Updated when change.Document is not null:
                    if (_onUpdated is not null)
                    {
                        foreach (var handler in _onUpdated)
                        {
                            InvokeSafe(handler, change.Document, "OnUpdated");
                        }
                    }
                    break;

                case AeroDBLiveAction.Deleted when change.Document is not null:
                    if (_onDeleted is not null)
                    {
                        foreach (var handler in _onDeleted)
                        {
                            InvokeSafe(handler, change.Document, "OnDeleted");
                        }
                    }
                    break;

                // Close events are silently consumed in callback mode
            }
        }
    }

    private void InvokeOpenSafe(Action handler)
    {
        try { handler(); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OnOpen handler threw");
        }
    }

    /// <summary>
    /// Invokes a single callback handler with a try/catch guard.
    /// C3 FIXED: per-handler isolation prevents one bad handler from breaking the loop.
    /// </summary>
    private void InvokeSafe(Action<T> handler, T document, string callbackName)
    {
        try
        {
            handler(document);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "{Callback} handler threw for document {Id}",
                callbackName,
                ExtractId(document, GetIdentityProperty()));
        }
    }

    // ── IAeroDBLiveQuery<T> ─────────────────────────────────────────────────────────

    /// <summary>
    /// H4: Throws <see cref="InvalidOperationException"/> if callbacks are active
    /// (only one consumption model per subscription is allowed).
    /// L2: Guards against double-enumeration via <c>Interlocked.Exchange</c>.
    /// </summary>
    public IAsyncEnumerable<AeroDBLiveChange<T>> Changes(CancellationToken ct = default)
    {
        if (_callbackLoop is not null)
        {
            throw new InvalidOperationException(
                "Cannot call Changes() when callbacks are active. Use one consumption model per subscription.");
        }

        if (Interlocked.Exchange(ref _changesConsumed, 1) == 1)
        {
            throw new InvalidOperationException(
                "Changes() has already been enumerated. Create a new subscription.");
        }

        return _channel.Reader.ReadAllAsync(ct);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AeroDBLiveChange<T>> GetResults(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_callbackLoop is not null)
            throw new InvalidOperationException(
                "Cannot call GetResults() when callbacks are active. Use one consumption model per subscription.");

        if (Interlocked.Exchange(ref _changesConsumed, 1) == 1)
            throw new InvalidOperationException(
                "Already consumed. Create a new subscription.");

        await foreach (var change in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (change.Action != AeroDBLiveAction.Closed)
                yield return change;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<T> GetCreatedRecords(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var change in GetResults(ct).ConfigureAwait(false))
        {
            if (change.Action == AeroDBLiveAction.Created && change.Document is not null)
                yield return change.Document;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<T> GetUpdatedRecords(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var change in GetResults(ct).ConfigureAwait(false))
        {
            if (change.Action == AeroDBLiveAction.Updated && change.Document is not null)
                yield return change.Document;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<T> GetDeletedRecords(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var change in GetResults(ct).ConfigureAwait(false))
        {
            if (change.Action == AeroDBLiveAction.Deleted && change.Document is not null)
                yield return change.Document;
        }
    }

    /// <summary>
    /// Exposes the underlying channel reader for custom pipelines.
    /// Returns <see langword="null"/> when callbacks are actively consuming the channel.
    /// </summary>
    public ChannelReader<AeroDBLiveChange<T>>? Reader
        => _callbackLoop is null ? _channel.Reader : null;

    /// <summary>
    /// Kills the SDK subscription, cancels idle or backpressured reads, and waits
    /// for the producer and callbacks to finish. Repeated calls are harmless.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 0)
        {
            try
            {
                if (_sdkLive is not null)
                    await _sdkLive.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _cts.Cancel();
            }
        }

        if (_readLoop is not null)
        {
            await _readLoop.WaitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            _channel.Writer.TryComplete();
        }
        if (_callbackLoop is not null)
            await _callbackLoop.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the subscription before disposing resources. Closure is published
    /// before completing the channel; pending callbacks can drain normally.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await StopAsync().ConfigureAwait(false); }
        catch { /* Preserve best-effort disposal after connection failure. */ }
        finally { _cts.Dispose(); }
    }

    /// <summary>
    /// Maps an SDK <see cref="SurrealDbLiveQueryResponse"/> to a AeroDB.Sable <see cref="AeroDBLiveChange{T}"/>.
    /// Pattern-matches on the concrete response type.
    /// </summary>
    private AeroDBLiveChange<T> MapToAeroDBChange(SurrealDbLiveQueryResponse response)
        => response switch
        {
            SurrealDbLiveQueryOpenResponse
                => new AeroDBLiveChange<T>(AeroDBLiveAction.Open, null, default),

            SurrealDbLiveQueryCreateResponse<T> c
                => new AeroDBLiveChange<T>(AeroDBLiveAction.Created, ExtractId(c.Result, GetIdentityProperty()), c.Result),

            SurrealDbLiveQueryCreateResponse<Dictionary<string, object?>> c
                => Materialize(AeroDBLiveAction.Created, c.Result),

            SurrealDbLiveQueryUpdateResponse<T> u
                => new AeroDBLiveChange<T>(AeroDBLiveAction.Updated, ExtractId(u.Result, GetIdentityProperty()), u.Result),

            SurrealDbLiveQueryUpdateResponse<Dictionary<string, object?>> u
                => Materialize(AeroDBLiveAction.Updated, u.Result),

            SurrealDbLiveQueryDeleteResponse<T> d
                => new AeroDBLiveChange<T>(AeroDBLiveAction.Deleted, ExtractId(d.Result, GetIdentityProperty()), d.Result),

            SurrealDbLiveQueryDeleteResponse<Dictionary<string, object?>> d
                => Materialize(AeroDBLiveAction.Deleted, d.Result),

            SurrealDbLiveQueryCloseResponse close
                => new AeroDBLiveChange<T>(AeroDBLiveAction.Closed, null, default, close.Reason),

            _ => throw new NotSupportedException(
                    $"Unknown SurrealDbLiveQueryResponse type: {response.GetType()}")
        };

    private AeroDBLiveChange<T> Materialize(
        AeroDBLiveAction action,
        Dictionary<string, object?> result)
    {
        var records = new List<Dictionary<string, object?>>
        {
            new(result, StringComparer.OrdinalIgnoreCase)
        };
        var identityProperty = GetIdentityProperty();
        var document = InternalSessionBase.DeserializePocoFromList<T>(
            records,
            identityProperty,
            _options.Schema,
            _options.EnumStorage)
            .SingleOrDefault();

        if (document is null)
        {
            throw new InvalidOperationException(
                $"Live query returned a record that could not be materialized as {typeof(T).Name}.");
        }

        return new AeroDBLiveChange<T>(action, ExtractId(document, identityProperty), document);
    }

    private string GetIdentityProperty()
        => _options.Schema.Mappings.GetValueOrDefault(typeof(T))?.IdentityProperty ?? "Id";

    /// <summary>
    /// Extracts a string representation of the record ID from a document.
    /// Checks for <see cref="Record"/> base class first (fast path),
    /// then falls back to reflection on an "Id" property.
    /// </summary>
    private static string? ExtractId(T? doc, string identityProperty)
    {
        if (doc is Record r)
        {
            if (r.Id is { } recordId
                && recordId.TryDeserializeId<object>(out var id))
            {
                return $"{recordId.Table}:{id}";
            }

            return r.Id?.ToString();
        }

        // L1: Reflection fallback — consider replacing with source-generated accessor
        return doc?
            .GetType()
            .GetProperty(identityProperty)
            ?.GetValue(doc)
            ?.ToString();
    }
}
