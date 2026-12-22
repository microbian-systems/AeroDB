using System.Buffers;
using System.Text.Json;
using AeroDB.Sable.LiveQuery;
using Dahomey.Cbor;
using SurrealDb.Net;
using SurrealDb.Net.Internals.Cbor;
using SurrealDb.Net.Models.Auth;
using CborSerializer = Dahomey.Cbor.Cbor;

namespace AeroDB.Sable.Internals.Cbor;

internal static class AeroDBCborOptions
{
    // The SDK's Authenticate API accepts Tokens, whose constructors are internal.
    // Its registered converter accepts a single CBOR string for access-only tokens.
    internal static Tokens ReadBearerToken(string token)
    {
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            var options = GetCborSerializerOptions();
            CborSerializer.Serialize(token, buffer, options);
            return CborSerializer.Deserialize<Tokens>(buffer.WrittenSpan, options);
        }
        finally
        {
            buffer.Clear();
        }
    }

    public static CborOptions GetCborSerializerOptions()
    {
        return SurrealDbCborOptions.GetCborSerializerOptions(Configure);
    }

    public static void Configure(CborOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Registry.ConverterRegistry.RegisterConverter(
            typeof(LiveQueryRow),
            new LiveQueryRowConverter());

        options.Registry.ConverterRegistry.RegisterConverter(
            typeof(DateTimeOffset),
            new DateTimeOffsetSurrogateConverter());

        options.Registry.ConverterRegistry.RegisterConverter(
            typeof(GeometryPoint),
            new GeometryPointSurrogateConverter());

        options.Registry.ConverterRegistry.RegisterConverter(
            typeof(GeometryPolygon),
            new GeometryPolygonSurrogateConverter());

        options.Registry.ConverterRegistry.RegisterConverter(
            typeof(JsonElement),
            new JsonElementCborConverter());
    }

    public static void ConfigureClient(ISurrealDbClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        // SurrealDbMemoryClient exposes the configureCborOptions constructor only internally.
        // Patch the already-created engine so factory-created embedded clients get the same
        // DateTimeOffset converter as AeroDB.Sable-created SurrealDbClient instances.
        object? engine = null;
        for (var type = client.GetType(); type is not null; type = type.BaseType)
        {
            var engineProperty = type.GetProperty(
                "Engine",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

            if (engineProperty is not null)
            {
                engine = engineProperty.GetValue(client);
                break;
            }
        }

        if (engine is null)
        {
            return;
        }

        var configureField = engine.GetType()
            .GetField("_configureCborOptions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        if (configureField?.FieldType != typeof(Action<CborOptions>))
        {
            return;
        }

        Action<CborOptions> configure = Configure;
        var existing = (Action<CborOptions>?)configureField.GetValue(engine);
        if (existing is null)
        {
            configureField.SetValue(engine, configure);
            return;
        }

        if (existing.GetInvocationList().Any(d => d.Method == configure.Method && d.Target == configure.Target))
        {
            return;
        }

        configureField.SetValue(engine, existing + configure);
    }
}
