using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AeroDB.Sable.Internals;

/// <summary>
/// Builds an owned SurrealDB parameter shape for ordinary JSON-serialized values
/// containing native byte arrays. System.Text.Json remains responsible for the
/// object's naming and converter contract; this adapter replaces only byte-array
/// tokens emitted by its own writer. When binary is present, ordinary numeric
/// values are captured at the same boundary to preserve their CLR storage shape.
/// </summary>
internal static class NativeBinaryParameterShape
{
    internal static void ValidateDocumentContract(Type documentType, JsonSerializerOptions serializerOptions)
    {
        ValidateConfiguredConverters(serializerOptions);
        var options = new JsonSerializerOptions(serializerOptions)
        {
            TypeInfoResolver = (serializerOptions.TypeInfoResolver ?? JsonSerializerOptions.Default.TypeInfoResolver!)
                .WithAddedModifier(ValidateContract)
        };
        options.MakeReadOnly();
        _ = options.GetTypeInfo(documentType);
    }

    internal static bool TryCreate(
        object? value,
        JsonSerializerOptions serializerOptions,
        out object? nativeValue)
    {
        ValidateConfiguredConverters(serializerOptions);
        if (value is byte[] bytes)
        {
            nativeValue = (byte[])bytes.Clone();
            return true;
        }

        nativeValue = null;
        if (value is null)
            return false;

        var captureContext = new CaptureContext();
        var captureConverter = new CapturingByteArrayConverter(captureContext);
        var options = new JsonSerializerOptions(serializerOptions);
        options.Converters.Insert(0, captureConverter);
        AddDefaultNumericCaptureConverters(options, serializerOptions, captureContext);
        options.TypeInfoResolver = (options.TypeInfoResolver ?? JsonSerializerOptions.Default.TypeInfoResolver!)
            .WithAddedModifier(contract =>
            {
                ValidateContract(contract);
                ConfigurePropertyNumericCaptureConverters(contract, serializerOptions, captureContext);
            });

        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                captureContext.SetOwnedWriter(writer);
                JsonSerializer.Serialize(writer, value, value.GetType(), options);
                writer.Flush();
            }
        }
        catch (NotSupportedException exception) when (exception is not BinaryStorageContractException)
        {
            if (captureContext.Captures.Count != 0)
                throw;
            return false;
        }

        if (captureContext.BinaryCaptureCount == 0)
            return false;

        var capturedByOffset = captureContext.Captures
            .ToDictionary(capture => capture.Offset, capture => capture.Value);
        if (capturedByOffset.Count != captureContext.Captures.Count)
            throw new InvalidOperationException("The native binary serializer captured duplicate JSON token offsets.");

        var reader = new Utf8JsonReader(
            buffer.WrittenSpan,
            new JsonReaderOptions { MaxDepth = serializerOptions.MaxDepth });
        if (!reader.Read())
            throw new InvalidOperationException("The native binary serializer produced an empty JSON payload.");

        nativeValue = ReadValue(ref reader, capturedByOffset);
        if (capturedByOffset.Count != 0)
            throw new InvalidOperationException("The native binary serializer did not consume every captured JSON token.");

        return true;
    }

    // Validate the serializer's existing contract, not the object's CLR graph.
    // A property-specific converter wins over options converters in STJ, so it
    // must be rejected before it can hide bytes behind an ordinary string token.
    private static void ValidateContract(JsonTypeInfo contract)
    {
        foreach (var property in contract.Properties)
            if (property.PropertyType == typeof(byte[]) && property.CustomConverter is not null)
                throw new BinaryStorageContractException();
    }

    private static void ValidateConfiguredConverters(JsonSerializerOptions options)
    {
        if (options.Converters.Any(converter => converter.CanConvert(typeof(byte[]))))
            throw new BinaryStorageContractException();
    }

    private sealed class BinaryStorageContractException() : NotSupportedException(
        "Native binary storage does not support custom byte-array JSON converters.");

    private static object? ReadValue(
        ref Utf8JsonReader reader,
        IDictionary<long, object?> capturedByOffset)
    {
        if (reader.TokenType == JsonTokenType.Null
            && capturedByOffset.Remove(reader.TokenStartIndex, out var capturedValue))
        {
            return capturedValue;
        }

        return reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => ReadNumber(ref reader),
            JsonTokenType.StartObject => ReadObject(ref reader, capturedByOffset),
            JsonTokenType.StartArray => ReadArray(ref reader, capturedByOffset),
            _ => throw new InvalidOperationException(
                $"The native binary serializer encountered unsupported JSON token '{reader.TokenType}'.")
        };
    }

    private static object ReadNumber(ref Utf8JsonReader reader)
    {
        if (reader.TryGetInt64(out var signed))
            return signed;
        if (reader.TryGetUInt64(out var unsigned))
            return unsigned;
        return reader.GetDouble();
    }

    private static Dictionary<string, object?> ReadObject(
        ref Utf8JsonReader reader,
        IDictionary<long, object?> capturedByOffset)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new InvalidOperationException("The native binary serializer emitted an invalid JSON object.");

            var name = reader.GetString()
                ?? throw new InvalidOperationException("The native binary serializer emitted a null JSON property name.");
            if (!reader.Read())
                throw new InvalidOperationException("The native binary serializer emitted an incomplete JSON object.");

            result.Add(name, ReadValue(ref reader, capturedByOffset));
        }

        if (reader.TokenType != JsonTokenType.EndObject)
            throw new InvalidOperationException("The native binary serializer emitted an incomplete JSON object.");

        return result;
    }

    private static List<object?> ReadArray(
        ref Utf8JsonReader reader,
        IDictionary<long, object?> capturedByOffset)
    {
        var result = new List<object?>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            result.Add(ReadValue(ref reader, capturedByOffset));

        if (reader.TokenType != JsonTokenType.EndArray)
            throw new InvalidOperationException("The native binary serializer emitted an incomplete JSON array.");

        return result;
    }

    private sealed record TokenCapture(long Offset, object? Value);

    private static void AddDefaultNumericCaptureConverters(
        JsonSerializerOptions targetOptions,
        JsonSerializerOptions sourceOptions,
        CaptureContext captureContext)
    {
        AddDefaultNumericCaptureConverter<sbyte>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<byte>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<short>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<ushort>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<int>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<uint>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<long>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<ulong>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<float>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<double>(targetOptions, sourceOptions, captureContext);
        AddDefaultNumericCaptureConverter<decimal>(targetOptions, sourceOptions, captureContext);
    }

    private static void AddDefaultNumericCaptureConverter<T>(
        JsonSerializerOptions targetOptions,
        JsonSerializerOptions sourceOptions,
        CaptureContext captureContext)
        where T : struct
    {
        if (HasConfiguredConverter(sourceOptions, typeof(T)))
            return;

        targetOptions.Converters.Add(new CapturingNumberConverter<T>(
            captureContext,
            sourceOptions.NumberHandling,
            sourceOptions));
    }

    private static void ConfigurePropertyNumericCaptureConverters(
        JsonTypeInfo contract,
        JsonSerializerOptions sourceOptions,
        CaptureContext captureContext)
    {
        foreach (var property in contract.Properties)
        {
            if (property.CustomConverter is not null)
            {
                continue;
            }

            var propertyType = property.PropertyType;
            if (HasConfiguredConverter(sourceOptions, propertyType))
                continue;

            var numberHandling = property.NumberHandling
                ?? contract.NumberHandling
                ?? sourceOptions.NumberHandling;
            if (numberHandling == sourceOptions.NumberHandling)
                continue;

            if (TryGetNumericCollectionElementType(propertyType, out _))
            {
                var baselineOptions = new JsonSerializerOptions(sourceOptions)
                {
                    NumberHandling = numberHandling
                };
                var captureOptions = new JsonSerializerOptions(baselineOptions);
                AddDefaultNumericCaptureConverters(captureOptions, baselineOptions, captureContext);
                property.CustomConverter = new DeclaredNumericCollectionConverter(
                    propertyType,
                    captureOptions);
                property.NumberHandling = null;
                continue;
            }

            var propertyOptions = new JsonSerializerOptions(sourceOptions)
            {
                NumberHandling = numberHandling
            };
            var converter = CreateNumericCaptureConverter(
                propertyType,
                captureContext,
                numberHandling,
                propertyOptions);
            if (converter is not null)
            {
                property.CustomConverter = converter;
                property.NumberHandling = null;
            }
        }
    }

    private static bool TryGetNumericCollectionElementType(Type type, out Type elementType)
    {
        elementType = null!;
        if (type == typeof(byte[]))
            return false;

        if (type.IsGenericType
            && (type.GetGenericTypeDefinition() == typeof(Memory<>)
                || type.GetGenericTypeDefinition() == typeof(ReadOnlyMemory<>)))
        {
            var element = type.GetGenericArguments()[0];
            // STJ's byte-memory contract is base64 JSON, unlike numeric memory.
            if (element == typeof(byte) || !IsNumericType(element))
                return false;

            elementType = element;
            return true;
        }

        if (type.IsArray && type.GetArrayRank() == 1)
        {
            var element = type.GetElementType();
            if (element is not null && IsNumericType(element))
            {
                elementType = element;
                return true;
            }

            return false;
        }

        // Inspect the declared generic contract only. This never traverses the
        // runtime object graph and the selected adapter always serializes using
        // this same declared type.
        var contracts = type.GetInterfaces().Append(type)
            .Where(contract => contract.IsGenericType)
            .Select(contract => (Definition: contract.GetGenericTypeDefinition(), Arguments: contract.GetGenericArguments()))
            .ToArray();

        var mapValues = contracts
            .Where(contract => contract.Arguments.Length == 2
                               && (contract.Definition == typeof(IDictionary<,>)
                                   || contract.Definition == typeof(IReadOnlyDictionary<,>))
                               && IsNumericType(contract.Arguments[1]))
            .Select(contract => contract.Arguments[1])
            .Distinct()
            .ToArray();
        if (mapValues.Length == 1)
        {
            elementType = mapValues[0];
            return true;
        }
        if (mapValues.Length > 1)
            return false;

        var sequenceElements = contracts
            .Where(contract => contract.Arguments.Length == 1
                               && contract.Definition == typeof(IEnumerable<>)
                               && IsNumericType(contract.Arguments[0]))
            .Select(contract => contract.Arguments[0])
            .Distinct()
            .ToArray();
        if (sequenceElements.Length != 1)
            return false;

        elementType = sequenceElements[0];
        return true;
    }

    private static bool IsNumericType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying == typeof(sbyte)
            || underlying == typeof(byte)
            || underlying == typeof(short)
            || underlying == typeof(ushort)
            || underlying == typeof(int)
            || underlying == typeof(uint)
            || underlying == typeof(long)
            || underlying == typeof(ulong)
            || underlying == typeof(float)
            || underlying == typeof(double)
            || underlying == typeof(decimal);
    }

    private static JsonConverter? CreateNumericCaptureConverter(
        Type type,
        CaptureContext captureContext,
        JsonNumberHandling numberHandling,
        JsonSerializerOptions fallbackOptions)
    {
        if (type == typeof(sbyte)) return new CapturingNumberConverter<sbyte>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(byte)) return new CapturingNumberConverter<byte>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(short)) return new CapturingNumberConverter<short>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(ushort)) return new CapturingNumberConverter<ushort>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(int)) return new CapturingNumberConverter<int>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(uint)) return new CapturingNumberConverter<uint>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(long)) return new CapturingNumberConverter<long>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(ulong)) return new CapturingNumberConverter<ulong>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(float)) return new CapturingNumberConverter<float>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(double)) return new CapturingNumberConverter<double>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(decimal)) return new CapturingNumberConverter<decimal>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(sbyte?)) return new CapturingNullableNumberConverter<sbyte>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(byte?)) return new CapturingNullableNumberConverter<byte>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(short?)) return new CapturingNullableNumberConverter<short>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(ushort?)) return new CapturingNullableNumberConverter<ushort>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(int?)) return new CapturingNullableNumberConverter<int>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(uint?)) return new CapturingNullableNumberConverter<uint>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(long?)) return new CapturingNullableNumberConverter<long>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(ulong?)) return new CapturingNullableNumberConverter<ulong>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(float?)) return new CapturingNullableNumberConverter<float>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(double?)) return new CapturingNullableNumberConverter<double>(captureContext, numberHandling, fallbackOptions);
        if (type == typeof(decimal?)) return new CapturingNullableNumberConverter<decimal>(captureContext, numberHandling, fallbackOptions);
        return null;
    }

    private static bool HasConfiguredConverter(JsonSerializerOptions options, Type type)
        => options.Converters.Any(converter => converter.CanConvert(type));

    private sealed class CaptureContext
    {
        private Utf8JsonWriter? _ownedWriter;

        internal List<TokenCapture> Captures { get; } = [];
        internal int BinaryCaptureCount { get; private set; }

        internal void SetOwnedWriter(Utf8JsonWriter writer) => _ownedWriter = writer;

        internal bool IsOwnedWriter(Utf8JsonWriter writer) => ReferenceEquals(writer, _ownedWriter);

        internal void CaptureBinary(Utf8JsonWriter writer, byte[] value)
        {
            writer.WriteNullValue();
            CaptureWrittenNull(writer, (byte[])value.Clone());
            BinaryCaptureCount++;
        }

        internal void CaptureNumber<T>(Utf8JsonWriter writer, T value)
            where T : struct
        {
            writer.WriteNullValue();
            CaptureWrittenNull(writer, value);
        }

        private void CaptureWrittenNull(Utf8JsonWriter writer, object value)
        {
            var offset = writer.BytesCommitted + writer.BytesPending - "null".Length;
            Captures.Add(new TokenCapture(offset, value));
        }
    }

    private sealed class CapturingByteArrayConverter(CaptureContext captureContext) : JsonConverter<byte[]>
    {

        public override bool HandleNull => true;

        public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("The native binary capture converter is write-only.");

        public override void Write(Utf8JsonWriter writer, byte[]? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            if (!captureContext.IsOwnedWriter(writer))
            {
                writer.WriteBase64StringValue(value);
                return;
            }

            captureContext.CaptureBinary(writer, value);
        }
    }

    private sealed class CapturingNumberConverter<T>(
        CaptureContext captureContext,
        JsonNumberHandling numberHandling,
        JsonSerializerOptions fallbackOptions) : JsonConverter<T>
        where T : struct
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("The native numeric capture converter is write-only.");

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (!captureContext.IsOwnedWriter(writer) || MustPreserveJsonRepresentation(value, numberHandling))
            {
                JsonSerializer.Serialize(writer, value, fallbackOptions);
                return;
            }

            captureContext.CaptureNumber(writer, value);
        }

        private static bool MustPreserveJsonRepresentation(T value, JsonNumberHandling handling)
        {
            if ((handling & JsonNumberHandling.WriteAsString) != 0)
                return true;

            return value switch
            {
                float single => !float.IsFinite(single),
                double number => !double.IsFinite(number),
                _ => false
            };
        }
    }

    private sealed class CapturingNullableNumberConverter<T>(
        CaptureContext captureContext,
        JsonNumberHandling numberHandling,
        JsonSerializerOptions fallbackOptions) : JsonConverter<T?>
        where T : struct
    {
        private readonly CapturingNumberConverter<T> _inner = new(captureContext, numberHandling, fallbackOptions);

        public override bool HandleNull => true;

        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("The native numeric capture converter is write-only.");

        public override void Write(Utf8JsonWriter writer, T? value, JsonSerializerOptions options)
        {
            if (value.HasValue)
                _inner.Write(writer, value.Value, options);
            else
                writer.WriteNullValue();
        }
    }

    private sealed class DeclaredNumericCollectionConverter(
        Type declaredType,
        JsonSerializerOptions captureOptions) : JsonConverter<object>
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert == declaredType;

        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("The native numeric collection converter is write-only.");

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value, declaredType, captureOptions);
    }
}
