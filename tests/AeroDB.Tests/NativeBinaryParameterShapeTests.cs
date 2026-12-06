using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AeroDB.Sable.Internals;
using Shouldly;

namespace AeroDB.Tests;

public sealed class NativeBinaryParameterShapeTests
{
    [Test]
    public void TryCreate_preserves_nested_lists_dictionaries_jagged_arrays_empty_values_and_nulls()
    {
        var value = new NestedBinaryEnvelope
        {
            Root = [1, 2, 3],
            Items = [[4, 5], [], null],
            ByName = new Dictionary<string, byte[]?>
            {
                ["first"] = [6],
                ["empty"] = [],
                ["missing"] = null
            },
            Jagged = [[7, 8], [], null]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        AssertOwnedBytes(root["root"], [1, 2, 3], value.Root);

        var items = root["items"].ShouldBeOfType<List<object?>>();
        AssertOwnedBytes(items[0], [4, 5], value.Items[0]!);
        AssertOwnedBytes(items[1], [], value.Items[1]!);
        items[2].ShouldBeNull();

        var byName = root["byName"].ShouldBeOfType<Dictionary<string, object?>>();
        AssertOwnedBytes(byName["first"], [6], value.ByName["first"]!);
        AssertOwnedBytes(byName["empty"], [], value.ByName["empty"]!);
        byName["missing"].ShouldBeNull();

        var jagged = root["jagged"].ShouldBeOfType<List<object?>>();
        AssertOwnedBytes(jagged[0], [7, 8], value.Jagged[0]!);
        AssertOwnedBytes(jagged[1], [], value.Jagged[1]!);
        jagged[2].ShouldBeNull();
    }

    [Test]
    public void TryCreate_preserves_serializer_naming_ignore_and_non_binary_string_contracts()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        var value = new NamingEnvelope
        {
            DisplayName = "AQIDBA==",
            Payload = [1, 2, 3],
            Ignored = [4],
            NullPayload = null
        };

        NativeBinaryParameterShape.TryCreate(value, options, out var native).ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["display_name"].ShouldBe("AQIDBA==");
        AssertOwnedBytes(root["wire_payload"], [1, 2, 3], value.Payload);
        root.ContainsKey("ignored").ShouldBeFalse();
        root.ContainsKey("null_payload").ShouldBeFalse();
    }

    [Test]
    public void TryCreate_does_not_treat_base64_looking_text_as_binary()
    {
        var value = new TextOnlyEnvelope { Value = "AQIDBA==" };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeFalse();

        native.ShouldBeNull();
    }

    [Test]
    public void TryCreate_clones_direct_binary_values()
    {
        var source = new byte[] { 1, 2, 3 };

        NativeBinaryParameterShape.TryCreate(source, new JsonSerializerOptions(), out var native).ShouldBeTrue();

        var captured = native.ShouldBeOfType<byte[]>();
        ReferenceEquals(source, captured).ShouldBeFalse();
        source[0] = 99;
        captured.ShouldBe([1, 2, 3]);
    }

    [Test]
    public void TryCreate_preserves_unicode_and_large_preceding_json_before_a_binary_token()
    {
        var text = string.Concat(Enumerable.Repeat("Grüße 世界 🚀 ", 12_000));
        var value = new LargeTextThenBinaryEnvelope { Text = text, Payload = [9, 8, 7, 6] };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["text"].ShouldBe(text);
        AssertOwnedBytes(root["payload"], [9, 8, 7, 6], value.Payload);
    }

    [Test]
    public void TryCreate_captures_bytes_written_by_a_containing_converter_without_capturing_an_unrelated_writer()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new ContainingBinaryEnvelopeConverter());
        var value = new ContainingBinaryEnvelope
        {
            Payload = [1, 2, 3],
            UnrelatedBinary = [9, 8, 7]
        };

        NativeBinaryParameterShape.TryCreate(value, options, out var native).ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["kind"].ShouldBe("custom");
        AssertOwnedBytes(root["payload"], [1, 2, 3], value.Payload);
        root["unrelated_serialized"].ShouldBe("\"CQgH\"");
    }

    [Test]
    public void TryCreate_returns_false_for_normal_json_without_binary_values()
    {
        var value = new { Name = "ordinary", Count = 3, Values = new[] { "a", "b" } };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeFalse();

        native.ShouldBeNull();
    }

    [Test]
    public void TryCreate_with_a_configured_byte_converter_preserves_or_rejects_a_root_binary_value()
    {
        var source = new byte[] { 1, 2, 3 };
        var options = new JsonSerializerOptions();
        options.Converters.Add(new Base64TextByteArrayConverter());

        AssertNativeBinaryOrRejected(
            source,
            options,
            native => AssertOwnedBytes(native, [1, 2, 3], source));
    }

    [Test]
    public void TryCreate_with_a_configured_byte_converter_preserves_or_rejects_a_nested_binary_value()
    {
        var value = new ConverterEnvelope { Payload = [4, 5, 6] };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new Base64TextByteArrayConverter());

        AssertNativeBinaryOrRejected(
            value,
            options,
            native =>
            {
                var root = native.ShouldBeOfType<Dictionary<string, object?>>();
                AssertOwnedBytes(root["payload"], [4, 5, 6], value.Payload);
            });
    }

    [Test]
    public void TryCreate_with_a_property_byte_converter_preserves_or_rejects_a_nested_binary_value()
    {
        var value = new PropertyConverterEnvelope { Payload = [7, 8, 9] };

        AssertNativeBinaryOrRejected(
            value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web),
            native =>
            {
                var root = native.ShouldBeOfType<Dictionary<string, object?>>();
                AssertOwnedBytes(root["payload"], [7, 8, 9], value.Payload);
            });
    }

    [Test]
    public void TryCreate_preserves_numeric_sibling_kinds_when_a_nested_binary_value_uses_native_shape()
    {
        var value = new NumericSiblingEnvelope
        {
            IntegerValue = -17,
            UnsignedValue = 23u,
            FloatValue = 1.25f,
            DoubleValue = 2.5d,
            DecimalValue = 3.75m,
            Payload = new NumericBinaryPayload { Bytes = [42] }
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["integerValue"].ShouldBeOfType<int>().ShouldBe(-17);
        root["unsignedValue"].ShouldBeOfType<uint>().ShouldBe(23u);
        root["floatValue"].ShouldBeOfType<float>().ShouldBe(1.25f);
        root["doubleValue"].ShouldBeOfType<double>().ShouldBe(2.5d);
        root["decimalValue"].ShouldBeOfType<decimal>().ShouldBe(3.75m);

        var payload = root["payload"].ShouldBeOfType<Dictionary<string, object?>>();
        AssertOwnedBytes(payload["bytes"], [42], value.Payload.Bytes);
    }

    [Test]
    public void TryCreate_preserves_a_custom_numeric_converter_contract_alongside_native_binary_values()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new OffsetFloatConverter());
        var value = new CustomNumericSiblingEnvelope
        {
            FloatValue = 1.25f,
            Payload = [43]
        };

        NativeBinaryParameterShape.TryCreate(value, options, out var native).ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["floatValue"].ShouldBeOfType<double>().ShouldBe(11.25d);
        AssertOwnedBytes(root["payload"], [43], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_options_level_number_handling_as_json_strings_alongside_native_binary_values()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            NumberHandling = JsonNumberHandling.WriteAsString
        };
        var value = new NumericStringHandlingEnvelope
        {
            FloatValue = 1.25f,
            DecimalValue = 3.75m,
            Payload = [44]
        };

        NativeBinaryParameterShape.TryCreate(value, options, out var native).ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["floatValue"].ShouldBe("1.25");
        root["decimalValue"].ShouldBe("3.75");
        AssertOwnedBytes(root["payload"], [44], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_property_level_number_handling_as_json_strings_alongside_native_binary_values()
    {
        var value = new PropertyNumericStringHandlingEnvelope
        {
            FloatValue = 2.5f,
            Payload = [45]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["floatValue"].ShouldBe("2.5");
        AssertOwnedBytes(root["payload"], [45], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_default_nullable_collection_negative_zero_and_decimal_scale_numeric_shapes()
    {
        var value = new NumericEdgeEnvelope
        {
            OptionalInteger = -17,
            OptionalUnsigned = 23u,
            OptionalFloat = -0f,
            OptionalMissing = null,
            FloatValues = [-0f, 1.25f],
            DoubleValues = [-0d, 2.5d],
            DecimalValues = new Dictionary<string, decimal> { ["scaled"] = 3.7500m },
            Payload = [46]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["optionalInteger"].ShouldBeOfType<int>().ShouldBe(-17);
        root["optionalUnsigned"].ShouldBeOfType<uint>().ShouldBe(23u);
        BitConverter.SingleToInt32Bits(root["optionalFloat"].ShouldBeOfType<float>()).ShouldBe(BitConverter.SingleToInt32Bits(-0f));
        root["optionalMissing"].ShouldBeNull();

        var floats = root["floatValues"].ShouldBeOfType<List<object?>>();
        BitConverter.SingleToInt32Bits(floats[0].ShouldBeOfType<float>()).ShouldBe(BitConverter.SingleToInt32Bits(-0f));
        floats[1].ShouldBeOfType<float>().ShouldBe(1.25f);

        var doubles = root["doubleValues"].ShouldBeOfType<List<object?>>();
        BitConverter.DoubleToInt64Bits(doubles[0].ShouldBeOfType<double>()).ShouldBe(BitConverter.DoubleToInt64Bits(-0d));
        doubles[1].ShouldBeOfType<double>().ShouldBe(2.5d);

        var decimals = root["decimalValues"].ShouldBeOfType<Dictionary<string, object?>>();
        var scaled = decimals["scaled"].ShouldBeOfType<decimal>();
        decimal.GetBits(scaled).ShouldBe(decimal.GetBits(3.7500m));
        AssertOwnedBytes(root["payload"], [46], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_type_level_number_handling_json_strings_alongside_native_binary_values()
    {
        var value = new TypeNumberStringEnvelope
        {
            IntegerValue = 17,
            DecimalValue = 3.75m,
            Payload = [47]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["integerValue"].ShouldBe("17");
        root["decimalValue"].ShouldBe("3.75");
        AssertOwnedBytes(root["payload"], [47], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_property_collection_number_handling_json_strings_alongside_native_binary_values()
    {
        var value = new PropertyCollectionNumberStringEnvelope
        {
            Values = [1.25f, 2.5f],
            Payload = [48]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        var values = root["values"].ShouldBeOfType<List<object?>>();
        values.ShouldBe(["1.25", "2.5"]);
        AssertOwnedBytes(root["payload"], [48], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_property_integral_collection_number_handling_json_strings_alongside_native_binary_values()
    {
        var value = new PropertyIntegralCollectionNumberStringEnvelope
        {
            IntegerValues = [1, -2],
            UnsignedValues = new Dictionary<string, uint> { ["first"] = 3u, ["second"] = 4u },
            Payload = [51]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["integerValues"].ShouldBeOfType<List<object?>>().ShouldBe(["1", "-2"]);
        var unsignedValues = root["unsignedValues"].ShouldBeOfType<Dictionary<string, object?>>();
        unsignedValues["first"].ShouldBe("3");
        unsignedValues["second"].ShouldBe("4");
        AssertOwnedBytes(root["payload"], [51], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_write_as_string_for_an_ireadonly_integral_list_alongside_native_binary_values()
    {
        var value = new ReadOnlyIntegerListNumberStringEnvelope
        {
            Values = new List<int> { 1, -2 },
            Payload = [52]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["values"].ShouldBeOfType<List<object?>>().ShouldBe(["1", "-2"]);
        AssertOwnedBytes(root["payload"], [52], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_write_as_string_for_an_ireadonly_unsigned_dictionary_alongside_native_binary_values()
    {
        var value = new ReadOnlyUnsignedDictionaryNumberStringEnvelope
        {
            Values = new Dictionary<string, uint> { ["first"] = 3u, ["second"] = 4u },
            Payload = [53]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        var values = root["values"].ShouldBeOfType<Dictionary<string, object?>>();
        values["first"].ShouldBe("3");
        values["second"].ShouldBe("4");
        AssertOwnedBytes(root["payload"], [53], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_named_floating_point_contract_for_an_ireadonly_float_list_alongside_native_binary_values()
    {
        var value = new ReadOnlyNamedFloatListEnvelope
        {
            Values = new List<float> { 1.25f, float.NaN },
            Payload = [54]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        var values = root["values"].ShouldBeOfType<List<object?>>();
        values[0].ShouldBeOfType<float>().ShouldBe(1.25f);
        values[1].ShouldBe("NaN");
        AssertOwnedBytes(root["payload"], [54], value.Payload);
    }

    [Test]
    public void TryCreate_rejects_invalid_number_handling_on_an_ireadonly_string_list_even_when_binary_is_present()
    {
        var value = new InvalidReadOnlyStringListNumberHandlingEnvelope
        {
            Values = new List<string> { "ordinary" },
            Payload = [55]
        };

        Should.Throw<InvalidOperationException>(() =>
            NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out _));
    }

    [Test]
    public void TryCreate_uses_the_declared_ireadonly_collection_contract_instead_of_a_concrete_runtime_converter()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new RuntimeCustomIntegerListConverter());
        var value = new DeclaredReadOnlyListEnvelope
        {
            Values = new RuntimeCustomIntegerList { 1, 2 },
            Payload = [56]
        };

        NativeBinaryParameterShape.TryCreate(value, options, out var native).ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["values"].ShouldBeOfType<List<object?>>().ShouldBe([1, 2]);
        AssertOwnedBytes(root["payload"], [56], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_queue_of_ints_write_as_string_alongside_native_binary_values()
    {
        var value = new QueueIntegerNumberStringEnvelope
        {
            Values = new Queue<int>([1, -2]),
            Payload = [57]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["values"].ShouldBeOfType<List<object?>>().ShouldBe(["1", "-2"]);
        AssertOwnedBytes(root["payload"], [57], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_integral_key_unsigned_dictionary_write_as_string_alongside_native_binary_values()
    {
        var value = new IntegralKeyUnsignedDictionaryNumberStringEnvelope
        {
            Values = new Dictionary<int, uint> { [1] = 3u, [-2] = 4u },
            Payload = [58]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        var values = root["values"].ShouldBeOfType<Dictionary<string, object?>>();
        values["1"].ShouldBe("3");
        values["-2"].ShouldBe("4");
        AssertOwnedBytes(root["payload"], [58], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_named_floating_point_contract_for_a_float_set_alongside_native_binary_values()
    {
        var value = new FloatSetNamedLiteralEnvelope
        {
            Values = new HashSet<float> { 1.25f, float.NaN },
            Payload = [59]
        };

        NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        var values = root["values"].ShouldBeOfType<List<object?>>();
        values.Count.ShouldBe(2);
        values.ShouldContain(1.25f);
        values.ShouldContain("NaN");
        AssertOwnedBytes(root["payload"], [59], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_memory_number_handling_and_keeps_memory_of_byte_as_base64_json_text()
    {
        var value = new MemoryNumberHandlingEnvelope
        {
            Values = new Memory<int>([1, -2]),
            ReadOnlyValues = new ReadOnlyMemory<int>([3, -4]),
            ByteMemory = new Memory<byte>([5, 6]),
            Payload = [60]
        };

        var serializerOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var baseline = JsonSerializer.SerializeToElement(value, serializerOptions);
        baseline.GetProperty("values").EnumerateArray().Select(element => element.GetString()).ShouldBe(["1", "-2"]);
        baseline.GetProperty("readOnlyValues").EnumerateArray().Select(element => element.GetString()).ShouldBe(["3", "-4"]);
        baseline.GetProperty("byteMemory").GetString().ShouldBe("BQY=");

        NativeBinaryParameterShape.TryCreate(value, serializerOptions, out var native)
            .ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["values"].ShouldBeOfType<List<object?>>().ShouldBe(["1", "-2"]);
        root["readOnlyValues"].ShouldBeOfType<List<object?>>().ShouldBe(["3", "-4"]);
        root["byteMemory"].ShouldBe("BQY=");
        AssertOwnedBytes(root["payload"], [60], value.Payload);
    }

    [Test]
    public void TryCreate_preserves_named_floating_point_literals_as_configured_json_strings_alongside_native_binary_values()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };
        var value = new NamedFloatingPointEnvelope
        {
            NotANumber = float.NaN,
            PositiveInfinity = double.PositiveInfinity,
            NegativeInfinity = double.NegativeInfinity,
            Payload = [49]
        };

        NativeBinaryParameterShape.TryCreate(value, options, out var native).ShouldBeTrue();

        var root = native.ShouldBeOfType<Dictionary<string, object?>>();
        root["notANumber"].ShouldBe("NaN");
        root["positiveInfinity"].ShouldBe("Infinity");
        root["negativeInfinity"].ShouldBe("-Infinity");
        AssertOwnedBytes(root["payload"], [49], value.Payload);
    }

    [Test]
    public void TryCreate_rejects_nonfinite_numbers_without_named_floating_point_permission_even_when_binary_is_present()
    {
        var value = new NamedFloatingPointEnvelope
        {
            NotANumber = float.NaN,
            PositiveInfinity = double.PositiveInfinity,
            NegativeInfinity = double.NegativeInfinity,
            Payload = [50]
        };

        var exception = Should.Throw<Exception>(() =>
            NativeBinaryParameterShape.TryCreate(value, new JsonSerializerOptions(JsonSerializerDefaults.Web), out _));

        (exception is ArgumentException || exception is JsonException).ShouldBeTrue();
    }

    private static void AssertNativeBinaryOrRejected(
        object value,
        JsonSerializerOptions options,
        Action<object?> assertNative)
    {
        try
        {
            NativeBinaryParameterShape.TryCreate(value, options, out var native)
                .ShouldBeTrue("a byte[] must be retained as native bytes or rejected before a text fallback is possible");
            assertNative(native);
        }
        catch (NotSupportedException exception)
        {
            exception.Message.ShouldNotContain("AQIDBA==");
            exception.Message.ShouldNotContain("BAUG");
            exception.Message.ShouldNotContain("BwgJ");
        }
    }

    private static void AssertOwnedBytes(object? actual, byte[] expected, byte[] source)
    {
        var bytes = actual.ShouldBeOfType<byte[]>();
        bytes.ShouldBe(expected);
        ReferenceEquals(source, bytes).ShouldBeFalse();
    }

    private sealed class NestedBinaryEnvelope
    {
        public required byte[] Root { get; init; }
        public required List<byte[]?> Items { get; init; }
        public required Dictionary<string, byte[]?> ByName { get; init; }
        public required byte[]?[] Jagged { get; init; }
    }

    private sealed class NamingEnvelope
    {
        public required string DisplayName { get; init; }

        [JsonPropertyName("wire_payload")]
        public required byte[] Payload { get; init; }

        [JsonIgnore]
        public byte[] Ignored { get; init; } = [];

        public byte[]? NullPayload { get; init; }
    }

    private sealed class TextOnlyEnvelope
    {
        public required string Value { get; init; }
    }

    private sealed class LargeTextThenBinaryEnvelope
    {
        public required string Text { get; init; }
        public required byte[] Payload { get; init; }
    }

    private sealed class ConverterEnvelope
    {
        public required byte[] Payload { get; init; }
    }

    private sealed class PropertyConverterEnvelope
    {
        [JsonConverter(typeof(Base64TextByteArrayConverter))]
        public required byte[] Payload { get; init; }
    }

    private sealed class NumericSiblingEnvelope
    {
        public int IntegerValue { get; init; }
        public uint UnsignedValue { get; init; }
        public float FloatValue { get; init; }
        public double DoubleValue { get; init; }
        public decimal DecimalValue { get; init; }
        public required NumericBinaryPayload Payload { get; init; }
    }

    private sealed class NumericBinaryPayload
    {
        public required byte[] Bytes { get; init; }
    }

    private sealed class CustomNumericSiblingEnvelope
    {
        public float FloatValue { get; init; }
        public required byte[] Payload { get; init; }
    }

    private sealed class NumericStringHandlingEnvelope
    {
        public float FloatValue { get; init; }
        public decimal DecimalValue { get; init; }
        public required byte[] Payload { get; init; }
    }

    private sealed class PropertyNumericStringHandlingEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public float FloatValue { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class NumericEdgeEnvelope
    {
        public int? OptionalInteger { get; init; }
        public uint? OptionalUnsigned { get; init; }
        public float? OptionalFloat { get; init; }
        public decimal? OptionalMissing { get; init; }
        public required float[] FloatValues { get; init; }
        public required List<double> DoubleValues { get; init; }
        public required Dictionary<string, decimal> DecimalValues { get; init; }
        public required byte[] Payload { get; init; }
    }

    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    private sealed class TypeNumberStringEnvelope
    {
        public int IntegerValue { get; init; }
        public decimal DecimalValue { get; init; }
        public required byte[] Payload { get; init; }
    }

    private sealed class PropertyCollectionNumberStringEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required List<float> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class PropertyIntegralCollectionNumberStringEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required int[] IntegerValues { get; init; }

        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required Dictionary<string, uint> UnsignedValues { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class ReadOnlyIntegerListNumberStringEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required IReadOnlyList<int> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class ReadOnlyUnsignedDictionaryNumberStringEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required IReadOnlyDictionary<string, uint> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class ReadOnlyNamedFloatListEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        public required IReadOnlyList<float> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class InvalidReadOnlyStringListNumberHandlingEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required IReadOnlyList<string> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class DeclaredReadOnlyListEnvelope
    {
        public required IReadOnlyList<int> Values { get; init; }
        public required byte[] Payload { get; init; }
    }

    private sealed class QueueIntegerNumberStringEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required Queue<int> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class IntegralKeyUnsignedDictionaryNumberStringEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public required Dictionary<int, uint> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class FloatSetNamedLiteralEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        public required ISet<float> Values { get; init; }

        public required byte[] Payload { get; init; }
    }

    private sealed class MemoryNumberHandlingEnvelope
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public Memory<int> Values { get; init; }

        [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
        public ReadOnlyMemory<int> ReadOnlyValues { get; init; }

        public Memory<byte> ByteMemory { get; init; }
        public required byte[] Payload { get; init; }
    }

    private sealed class RuntimeCustomIntegerList : List<int>
    {
    }

    private sealed class RuntimeCustomIntegerListConverter : JsonConverter<RuntimeCustomIntegerList>
    {
        public override RuntimeCustomIntegerList? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("This test converter is write-only.");

        public override void Write(Utf8JsonWriter writer, RuntimeCustomIntegerList value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(999);
            writer.WriteEndArray();
        }
    }

    private sealed class NamedFloatingPointEnvelope
    {
        public float NotANumber { get; init; }
        public double PositiveInfinity { get; init; }
        public double NegativeInfinity { get; init; }
        public required byte[] Payload { get; init; }
    }

    public sealed class OffsetFloatConverter : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetSingle() - 10f;

        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
            => writer.WriteNumberValue(value + 10f);
    }

    public sealed class Base64TextByteArrayConverter : JsonConverter<byte[]>
    {
        public override bool HandleNull => true;

        public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.TokenType == JsonTokenType.Null
                ? null
                : Convert.FromBase64String(reader.GetString() ?? throw new JsonException("Expected a base64 string."));

        public override void Write(Utf8JsonWriter writer, byte[]? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStringValue(Convert.ToBase64String(value));
        }
    }

    private sealed class ContainingBinaryEnvelope
    {
        public required byte[] Payload { get; init; }
        public required byte[] UnrelatedBinary { get; init; }
    }

    private sealed class ContainingBinaryEnvelopeConverter : JsonConverter<ContainingBinaryEnvelope>
    {
        public override ContainingBinaryEnvelope? Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
            => throw new NotSupportedException("This test converter is write-only.");

        public override void Write(Utf8JsonWriter writer, ContainingBinaryEnvelope value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "custom");
            writer.WritePropertyName("payload");
            JsonSerializer.Serialize(writer, value.Payload, options);

            var unrelatedBuffer = new ArrayBufferWriter<byte>();
            using (var unrelatedWriter = new Utf8JsonWriter(unrelatedBuffer))
            {
                JsonSerializer.Serialize(unrelatedWriter, value.UnrelatedBinary, options);
                unrelatedWriter.Flush();
            }

            writer.WriteString("unrelated_serialized", Encoding.UTF8.GetString(unrelatedBuffer.WrittenSpan));
            writer.WriteEndObject();
        }
    }
}
