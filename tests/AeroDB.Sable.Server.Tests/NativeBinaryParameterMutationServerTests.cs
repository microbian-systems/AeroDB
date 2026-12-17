using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AeroDB.Sable.Metadata;
using Dahomey.Cbor.Attributes;
using SurrealDb.Net;
using SurrealDb.Net.Models.Auth;

namespace AeroDB.Sable.Server.Tests;

/// <summary>
/// Server regression coverage for ordinary generated Sable writes containing
/// binary parameters. This deliberately avoids queue mutation paths.
/// </summary>
[Category("ServerIntegration")]
[NotInParallel]
public sealed class NativeBinaryParameterMutationServerTests
{
    [Test]
    public async Task Generated_typed_insert_store_and_fresh_generated_reads_preserve_binary_fields(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var document = CreateDocument(10_001);

        (await fixture.IsAnonymousSqlDeniedAsync(ct)).ShouldBeTrue();
        await using (var writer = await fixture.CreateStoreAsync(ct))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        await using var reader = await fixture.CreateStoreAsync(ct);
        await using var readSession = await reader.LightweightSessionAsync(ct);
        var loaded = await readSession.LoadAsync<NativeBinaryParameterDocument>(document.Id, ct);
        var queried = await readSession.Query<NativeBinaryParameterDocument>()
            .Where(value => value.Id == document.Id)
            .ToListAsync(ct);
        var rawTyped = await readSession.RawQueryAsync<NativeBinaryParameterDocument>(
            "SELECT * FROM native_binary_parameter_document WHERE id = type::record($id);",
            new Dictionary<string, object?> { ["id"] = $"native_binary_parameter_document:{document.Id}" },
            ct);

        AssertDocument(document, loaded!);
        AssertDocument(document, queried.Single());
        AssertDocument(document, rawTyped.Single());

        var binaryShape = await fixture.ReadBinaryShapeAsync(document.Id, ct);
        binaryShape.PayloadIsBytes.ShouldBeTrue();
        binaryShape.EmptyPayloadIsBytes.ShouldBeTrue();
        binaryShape.EnvelopePayloadIsBytes.ShouldBeTrue();
        binaryShape.FirstListPayloadIsBytes.ShouldBeTrue();
        binaryShape.NumbersAreArray.ShouldBeTrue();
        binaryShape.Name.ShouldBe(document.Name);
        binaryShape.State.ShouldBe(document.State.ToString());
    }

    [Test]
    public async Task Generated_typed_insert_and_fresh_generated_reads_preserve_binary_fields(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var document = CreateDocument(10_002);

        await using (var writer = await fixture.CreateStoreAsync(ct))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Insert(document);
            await session.SaveChangesAsync(ct);
        }

        await using var reader = await fixture.CreateStoreAsync(ct);
        await using var readSession = await reader.LightweightSessionAsync(ct);
        var loaded = await readSession.LoadAsync<NativeBinaryParameterDocument>(document.Id, ct);

        loaded.ShouldNotBeNull();
        AssertDocument(document, loaded!);
    }

    [Test]
    public async Task Native_driver_binary_write_materializes_through_the_generated_reader(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        await fixture.InsertNativeDriverDocumentAsync(10_003, ct);

        await using var reader = await fixture.CreateStoreAsync(ct);
        await using var session = await reader.LightweightSessionAsync(ct);
        var loaded = await session.LoadAsync<NativeBinaryParameterDocument>(10_003, ct);

        loaded.ShouldNotBeNull();
        loaded!.Payload.ShouldBe(new byte[] { 1, 2, 3 });
        loaded.EmptyPayload.ShouldBeEmpty();
        loaded.Envelope.ShouldNotBeNull();
        loaded.Envelope!.Payload.ShouldBe(new byte[] { 4, 5, 6 });
        loaded.Items.Single().Payload.ShouldBe(Enumerable.Range(0, 24).Select(value => (byte)value).ToArray());
        loaded.Numbers.ShouldBe(new[] { 7, 8, 9 });
        loaded.Name.ShouldBe("native-driver");
        loaded.State.ShouldBe(NativeBinaryState.Active);
    }

    [Test]
    public async Task Generated_binary_insert_conflict_rolls_back_all_staged_documents(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        await using var store = await fixture.CreateStoreAsync(ct);
        var winner = CreateDocument(10_004);
        await using (var seed = await store.LightweightSessionAsync(ct))
        {
            seed.Store(winner);
            await seed.SaveChangesAsync(ct);
        }

        var independentlyStaged = CreateDocument(10_005);
        independentlyStaged.Name = "independently staged";
        var loser = CreateDocument(10_004);
        loser.Name = "loser";
        await using (var conflicting = await store.LightweightSessionAsync(ct))
        {
            conflicting.Insert(independentlyStaged);
            conflicting.Insert(loser);
            await Should.ThrowAsync<Exception>(() => conflicting.SaveChangesAsync(ct));
        }

        await using var verification = await fixture.CreateStoreAsync(ct);
        await using var verificationSession = await verification.LightweightSessionAsync(ct);
        var persisted = await verificationSession.LoadAsync<NativeBinaryParameterDocument>(winner.Id, ct);
        persisted.ShouldNotBeNull();
        AssertDocument(winner, persisted!);
        var rolledBack = await verificationSession.LoadAsync<NativeBinaryParameterDocument>(independentlyStaged.Id, ct);
        rolledBack.ShouldBeNull();
    }

    [Test]
    public async Task Generated_store_preserves_runtime_nested_converter_custom_naming_timestamp_and_string_enum_storage(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var capturedAt = new DateTimeOffset(2026, 10, 20, 17, 18, 19, TimeSpan.Zero).AddTicks(123_450);
        var document = new RuntimeSerializerCompatibilityDocument
        {
            Id = 10_006,
            DisplayLabel = "runtime serializer compatibility",
            CapturedAt = capturedAt,
            State = NativeBinaryState.Active,
            ConverterPayload = new RuntimeConverterPayload { Value = "fallback value" },
            NamingPayload = new RuntimeNamingPayload { OriginalValue = "custom nested name" }
        };

        await using (var writer = await fixture.CreateStoreAsync(ct, ConfigureRuntimeSerializer))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        var stored = await fixture.ReadRuntimeSerializerShapeAsync(document.Id, ct);
        stored.DisplayLabel.ShouldBe(document.DisplayLabel);
        stored.CapturedAtIsDateTime.ShouldBeTrue();
        stored.State.ShouldBe(NativeBinaryState.Active.ToString());
        stored.ConverterPayload.ShouldBe("runtime:fallback value");
        stored.NamingPayloadOriginalValue.ShouldBe(document.NamingPayload.OriginalValue);
    }

    [Test]
    public async Task Generated_store_preserves_integer_enum_storage_and_materialization(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var document = CreateDocument(10_007);

        await using (var writer = await fixture.CreateStoreAsync(ct, options =>
        {
            options.UseSystemTextJsonForSerialization(EnumStorage.AsInteger);
        }))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        await using var reader = await fixture.CreateStoreAsync(ct, options =>
        {
            options.UseSystemTextJsonForSerialization(EnumStorage.AsInteger);
        });
        await using var readSession = await reader.LightweightSessionAsync(ct);
        var loaded = await readSession.LoadAsync<NativeBinaryParameterDocument>(document.Id, ct);

        loaded.ShouldNotBeNull();
        loaded!.State.ShouldBe(NativeBinaryState.Active);
        (await fixture.ReadIntegerEnumStateAsync(document.Id, ct)).ShouldBe((long)NativeBinaryState.Active);
    }

    [Test]
    public async Task Generated_binary_document_skips_the_projector_when_fluent_encrypted_bytes_round_trip(CancellationToken ct)
    {
        using var wrapping = new AesGcmKeyWrappingProvider(
            RandomNumberGenerator.GetBytes(32),
            "native-binary-test-kek-v1",
            "native-binary-tests");
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var document = new EncryptedBinaryOnlyDocument
        {
            Id = 10_008,
            PlainLabel = "clear routing label",
            ProtectedBytes = [0, 1, 2, 253, 254, 255]
        };

        MetadataRegistry.TryGet<EncryptedBinaryOnlyDocument>().ShouldNotBeNull();
        MetadataRegistry.RegisterGeneratedStorageProjector<EncryptedBinaryOnlyDocument>(
            _ => throw new InvalidOperationException("Encrypted documents must not invoke a generated storage projector."));

        await using (var writer = await fixture.CreateStoreAsync(ct, options =>
        {
            options.Encryption.Provider = new AesGcmDataProtectionProvider(wrapping);
            options.Schema.For<EncryptedBinaryOnlyDocument>()
                .EncryptField(value => value.ProtectedBytes);
        }))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        await using var reader = await fixture.CreateStoreAsync(ct, options =>
        {
            options.Encryption.Provider = new AesGcmDataProtectionProvider(wrapping);
            options.Schema.For<EncryptedBinaryOnlyDocument>()
                .EncryptField(value => value.ProtectedBytes);
        });
        await using var readSession = await reader.LightweightSessionAsync(ct);
        var loaded = await readSession.LoadAsync<EncryptedBinaryOnlyDocument>(document.Id, ct);

        loaded.ShouldNotBeNull();
        loaded!.PlainLabel.ShouldBe(document.PlainLabel);
        loaded.ProtectedBytes.ShouldBe(document.ProtectedBytes);
        var stored = await fixture.ReadEncryptedBytesShapeAsync(document.Id, document.ProtectedBytes, ct);
        stored.ProtectedBytesIsEnvelope.ShouldBeTrue();
        stored.ProtectedBytesAreNotPlaintext.ShouldBeTrue();
    }

    [Test]
    public async Task Generated_store_preserves_top_level_enum_and_timestamp_array_literal_semantics(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var first = new DateTimeOffset(2026, 10, 20, 17, 18, 19, TimeSpan.Zero).AddTicks(10);
        var second = first.AddMinutes(1);
        var document = new RuntimeCollectionCompatibilityDocument
        {
            Id = 10_009,
            States = [NativeBinaryState.Active, NativeBinaryState.Unknown],
            OccurredAt = [first, second]
        };

        await using (var writer = await fixture.CreateStoreAsync(ct))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        await using var reader = await fixture.CreateStoreAsync(ct);
        await using var readSession = await reader.LightweightSessionAsync(ct);
        var loaded = await readSession.LoadAsync<RuntimeCollectionCompatibilityDocument>(document.Id, ct);

        loaded.ShouldNotBeNull();
        loaded!.States.ShouldBe(document.States);
        loaded.OccurredAt.ShouldBe(document.OccurredAt);

        var stored = await fixture.ReadRuntimeCollectionShapeAsync(document.Id, ct);
        stored.StatesAreArray.ShouldBeTrue();
        stored.FirstState.ShouldBe(NativeBinaryState.Active.ToString());
        stored.FirstOccurredAtIsDateTime.ShouldBeTrue();
    }

    [Test]
    public async Task Generated_store_preserves_nested_pascal_case_names_and_null_simple_omission_with_null_naming_policy(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var document = new NullNamingCompatibilityDocument
        {
            Id = 10_010,
            NestedPayload = new NestedPascalPayload { PascalName = "nested pascal value" },
            OptionalSimple = null
        };

        await using (var writer = await fixture.CreateStoreAsync(ct, ConfigureNullNamingPolicy))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        await using var reader = await fixture.CreateStoreAsync(ct, ConfigureNullNamingPolicy);
        await using var readSession = await reader.LightweightSessionAsync(ct);
        var loaded = await readSession.LoadAsync<NullNamingCompatibilityDocument>(document.Id, ct);

        loaded.ShouldNotBeNull();
        loaded!.NestedPayload.PascalName.ShouldBe(document.NestedPayload.PascalName);
        loaded.OptionalSimple.ShouldBeNull();

        var stored = await fixture.ReadNullNamingShapeAsync(document.Id, ct);
        stored.NestedPascalName.ShouldBe(document.NestedPayload.PascalName);
        stored.OptionalSimpleIsNone.ShouldBeTrue();
    }

    [Test]
    public async Task Generated_store_preserves_runtime_number_handling_for_a_nested_poco(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var document = new RuntimeNumberCompatibilityDocument
        {
            Id = 10_011,
            NumberPayload = new RuntimeNumberPayload { DecimalValue = 42.75m }
        };

        await using (var writer = await fixture.CreateStoreAsync(ct, ConfigureNumberHandling))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        await using var reader = await fixture.CreateStoreAsync(ct, ConfigureNumberHandling);
        await using var readSession = await reader.LightweightSessionAsync(ct);
        var loaded = await readSession.LoadAsync<RuntimeNumberCompatibilityDocument>(document.Id, ct);

        loaded.ShouldNotBeNull();
        loaded!.NumberPayload.DecimalValue.ShouldBe(document.NumberPayload.DecimalValue);
        (await fixture.ReadRuntimeNumberShapeAsync(document.Id, ct)).ShouldBe("42.75");
    }

    [Test]
    public async Task Generated_store_honors_a_custom_naming_policy_for_nested_binary_fields_without_converter_fallback(CancellationToken ct)
    {
        await using var fixture = await BinaryFixture.StartAsync(ct);
        var document = new NamingOnlyCompatibilityDocument
        {
            Id = 10_012,
            Payload = new NamingOnlyPayload { PayloadBytes = [10, 20, 30] }
        };

        await using (var writer = await fixture.CreateStoreAsync(ct, ConfigureNamingOnlySerializer))
        await using (var session = await writer.LightweightSessionAsync(ct))
        {
            session.Store(document);
            await session.SaveChangesAsync(ct);
        }

        var stored = await fixture.ReadNamingOnlyShapeAsync(document.Id, ct);
        stored.WirePayloadBytesAreBytes.ShouldBeTrue();
    }

    [Test]
    public void Generated_metadata_is_registered_for_the_binary_root_document_without_registering_standalone_nested_types()
    {
        MetadataRegistry.TryGet<NativeBinaryParameterDocument>().ShouldNotBeNull();
        MetadataRegistry.TryGet<NativeBinaryEnvelope>().ShouldBeNull();
        MetadataRegistry.TryGet<NativeBinaryListItem>().ShouldBeNull();
    }

    private static NativeBinaryParameterDocument CreateDocument(long id) => new()
    {
        Id = id,
        Name = "typed-generated",
        State = NativeBinaryState.Active,
        Payload = [1, 2, 3],
        EmptyPayload = [],
        Envelope = new NativeBinaryEnvelope { Payload = [4, 5, 6] },
        Items = [new NativeBinaryListItem { Payload = Enumerable.Range(0, 24).Select(value => (byte)value).ToArray() }],
        Numbers = [7, 8, 9]
    };

    private static void AssertDocument(NativeBinaryParameterDocument expected, NativeBinaryParameterDocument actual)
    {
        actual.Id.ShouldBe(expected.Id);
        actual.Name.ShouldBe(expected.Name);
        actual.State.ShouldBe(expected.State);
        actual.Payload.ShouldBe(expected.Payload);
        actual.EmptyPayload.ShouldBe(expected.EmptyPayload);
        actual.Envelope.ShouldNotBeNull();
        actual.Envelope!.Payload.ShouldBe(expected.Envelope!.Payload);
        actual.Items.Single().Payload.ShouldBe(expected.Items.Single().Payload);
        actual.Numbers.ShouldBe(expected.Numbers);
    }

    private static void ConfigureRuntimeSerializer(StoreOptions options)
    {
        options.ConfigureSerializer(serializer =>
        {
            serializer.PropertyNamingPolicy = WirePrefixNamingPolicy.Instance;
            serializer.Converters.Add(new RuntimeConverterPayloadConverter());
        });
    }

    private static void ConfigureNullNamingPolicy(StoreOptions options)
    {
        options.SerializerOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = null
        };
    }

    private static void ConfigureNumberHandling(StoreOptions options)
    {
        options.ConfigureSerializer(serializer =>
        {
            serializer.NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString;
        });
    }

    private static void ConfigureNamingOnlySerializer(StoreOptions options)
    {
        options.ConfigureSerializer(serializer =>
        {
            serializer.PropertyNamingPolicy = WirePrefixNamingPolicy.Instance;
        });
    }

    public sealed class NativeBinaryParameterDocument : SableDocument<long>
    {
        public string Name { get; set; } = string.Empty;

        public NativeBinaryState State { get; set; }

        public byte[] Payload { get; set; } = [];

        public byte[] EmptyPayload { get; set; } = [];

        public NativeBinaryEnvelope? Envelope { get; set; }

        public List<NativeBinaryListItem> Items { get; set; } = [];

        public int[] Numbers { get; set; } = [];
    }

    public sealed class EncryptedBinaryOnlyDocument : SableDocument<long>
    {
        public string PlainLabel { get; set; } = string.Empty;
        public byte[] ProtectedBytes { get; set; } = [];
    }

    public sealed class NativeBinaryEnvelope
    {
        public byte[] Payload { get; set; } = [];
    }

    public sealed class NativeBinaryListItem
    {
        public byte[] Payload { get; set; } = [];
    }

    public enum NativeBinaryState { Unknown, Active }

    public sealed class RuntimeSerializerCompatibilityDocument : SableDocument<long>
    {
        public string DisplayLabel { get; set; } = string.Empty;
        public DateTimeOffset CapturedAt { get; set; }
        public NativeBinaryState State { get; set; }
        public RuntimeConverterPayload ConverterPayload { get; set; } = new();
        public RuntimeNamingPayload NamingPayload { get; set; } = new();
    }

    public sealed class RuntimeConverterPayload
    {
        public string Value { get; set; } = string.Empty;
    }

    public sealed class RuntimeNamingPayload
    {
        public string OriginalValue { get; set; } = string.Empty;
    }

    public sealed class RuntimeCollectionCompatibilityDocument : SableDocument<long>
    {
        public NativeBinaryState[] States { get; set; } = [];
        public DateTimeOffset[] OccurredAt { get; set; } = [];
    }

    public sealed class NullNamingCompatibilityDocument : SableDocument<long>
    {
        public NestedPascalPayload NestedPayload { get; set; } = new();
        public string? OptionalSimple { get; set; }
    }

    public sealed class NestedPascalPayload
    {
        public string PascalName { get; set; } = string.Empty;
    }

    public sealed class RuntimeNumberCompatibilityDocument : SableDocument<long>
    {
        public RuntimeNumberPayload NumberPayload { get; set; } = new();
    }

    public sealed class RuntimeNumberPayload
    {
        public decimal DecimalValue { get; set; }
    }

    public sealed class NamingOnlyCompatibilityDocument : SableDocument<long>
    {
        public NamingOnlyPayload Payload { get; set; } = new();
    }

    public sealed class NamingOnlyPayload
    {
        public byte[] PayloadBytes { get; set; } = [];
    }

    private sealed class RuntimeConverterPayloadConverter : JsonConverter<RuntimeConverterPayload>
    {
        public override RuntimeConverterPayload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var stored = reader.GetString() ?? throw new JsonException("The runtime converter payload must be a string.");
            return stored.StartsWith("runtime:", StringComparison.Ordinal)
                ? new RuntimeConverterPayload { Value = stored["runtime:".Length..] }
                : throw new JsonException("The runtime converter payload has an invalid prefix.");
        }

        public override void Write(Utf8JsonWriter writer, RuntimeConverterPayload value, JsonSerializerOptions options)
        {
            writer.WriteStringValue($"runtime:{value.Value}");
        }
    }

    private sealed class WirePrefixNamingPolicy : JsonNamingPolicy
    {
        public static WirePrefixNamingPolicy Instance { get; } = new();

        public override string ConvertName(string name) => $"wire_{name.ToLowerInvariant()}";
    }

    private sealed class BinaryShapeProbe
    {
        [CborProperty("payload_is_bytes")]
        public bool PayloadIsBytes { get; set; }
        [CborProperty("empty_payload_is_bytes")]
        public bool EmptyPayloadIsBytes { get; set; }
        [CborProperty("envelope_payload_is_bytes")]
        public bool EnvelopePayloadIsBytes { get; set; }
        [CborProperty("first_list_payload_is_bytes")]
        public bool FirstListPayloadIsBytes { get; set; }
        [CborProperty("numbers_are_array")]
        public bool NumbersAreArray { get; set; }
        [CborProperty("name")]
        public string Name { get; set; } = string.Empty;
        [CborProperty("state")]
        public string State { get; set; } = string.Empty;
    }

    private sealed class IntegerEnumProbe
    {
        [CborProperty("state")]
        public long State { get; set; }
    }

    private sealed class RuntimeSerializerShapeProbe
    {
        [CborProperty("display_label")]
        public string DisplayLabel { get; set; } = string.Empty;
        [CborProperty("captured_at_is_datetime")]
        public bool CapturedAtIsDateTime { get; set; }
        [CborProperty("state")]
        public string State { get; set; } = string.Empty;
        [CborProperty("converter_payload")]
        public string ConverterPayload { get; set; } = string.Empty;
        [CborProperty("naming_payload_original_value")]
        public string NamingPayloadOriginalValue { get; set; } = string.Empty;
    }

    private sealed class EncryptedBytesProbe
    {
        [CborProperty("protected_bytes_is_envelope")]
        public bool ProtectedBytesIsEnvelope { get; set; }
        [CborProperty("protected_bytes_are_not_plaintext")]
        public bool ProtectedBytesAreNotPlaintext { get; set; }
    }

    private sealed class RuntimeCollectionShapeProbe
    {
        [CborProperty("states_are_array")]
        public bool StatesAreArray { get; set; }
        [CborProperty("first_state")]
        public string FirstState { get; set; } = string.Empty;
        [CborProperty("first_occurred_at_is_datetime")]
        public bool FirstOccurredAtIsDateTime { get; set; }
    }

    private sealed class NullNamingShapeProbe
    {
        [CborProperty("nested_pascal_name")]
        public string NestedPascalName { get; set; } = string.Empty;
        [CborProperty("optional_simple_is_none")]
        public bool OptionalSimpleIsNone { get; set; }
    }

    private sealed class RuntimeNumberShapeProbe
    {
        [CborProperty("decimal_value")]
        public string DecimalValue { get; set; } = string.Empty;
    }

    private sealed class NamingOnlyShapeProbe
    {
        [CborProperty("wire_payloadbytes_are_bytes")]
        public bool WirePayloadBytesAreBytes { get; set; }
    }

    private sealed class BinaryFixture : IAsyncDisposable
    {
        private const string Label = "aerodb.testfixture=native-binary-parameter";
        private const string User = "native_binary_test";
        private const string Password = "native-binary-local-only";
        private readonly string _container;
        private readonly int _port;
        private readonly string _database;

        private BinaryFixture(string container, int port, string database) => (_container, _port, _database) = (container, port, database);

        public static async Task<BinaryFixture> StartAsync(CancellationToken ct)
        {
            var fixture = new BinaryFixture(
                $"aerodb-native-binary-{Guid.NewGuid():N}",
                GetAvailablePort(),
                $"native_binary_{Guid.NewGuid():N}");
            await DockerAsync(["run", "-d", "--rm", "--name", fixture._container, "--label", Label,
                "-p", $"127.0.0.1:{fixture._port}:8000", "surrealdb/surrealdb:v4.0.2@sha256:78f3d9b702c9c5b4d8b3906d53b9936c641d20c6427a1414978deda5523f47a6", "start",
                "--user", User, "--pass", Password, "memory"], ct);
            try { await fixture.WaitReadyAsync(ct); return fixture; }
            catch { await fixture.DisposeAsync(); throw; }
        }

        public async Task<IDocumentStore> CreateStoreAsync(CancellationToken ct, Action<StoreOptions>? configure = null)
        {
            var store = Documents.For(options =>
            {
                options.Endpoint = $"ws://127.0.0.1:{_port}/rpc";
                options.Namespace = "native_binary";
                options.Database = _database;
                options.Username = User;
                options.Password = Password;
                configure?.Invoke(options);
            });
            try { await store.InitializeAsync(ct); return store; }
            catch { await store.DisposeAsync(); throw; }
        }

        public async Task<bool> IsAnonymousSqlDeniedAsync(CancellationToken ct)
        {
            using var http = new HttpClient();
            using var response = await http.PostAsync($"http://127.0.0.1:{_port}/sql", new StringContent("RETURN 1;"), ct);
            return response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
        }

        public async Task<BinaryShapeProbe> ReadBinaryShapeAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                """
                SELECT type::is_bytes(payload) AS payload_is_bytes,
                       type::is_bytes(empty_payload) AS empty_payload_is_bytes,
                       type::is_bytes(envelope.payload) AS envelope_payload_is_bytes,
                       type::is_bytes(items[0].payload) AS first_list_payload_is_bytes,
                       type::is_array(numbers) AS numbers_are_array,
                       name, state
                FROM native_binary_parameter_document WHERE id = type::record($id);
                """,
                new Dictionary<string, object?> { ["id"] = $"native_binary_parameter_document:{id}" },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<BinaryShapeProbe>>(0)!.Single();
        }

        public async Task<long> ReadIntegerEnumStateAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                "SELECT state FROM native_binary_parameter_document WHERE id = type::record($id);",
                new Dictionary<string, object?> { ["id"] = $"native_binary_parameter_document:{id}" },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<IntegerEnumProbe>>(0)!.Single().State;
        }

        public async Task<RuntimeSerializerShapeProbe> ReadRuntimeSerializerShapeAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                """
                SELECT display_label,
                       type::is_datetime(captured_at) AS captured_at_is_datetime,
                       state,
                       converter_payload,
                       naming_payload.wire_originalvalue AS naming_payload_original_value
                FROM runtime_serializer_compatibility_document WHERE id = type::record($id);
                """,
                new Dictionary<string, object?> { ["id"] = $"runtime_serializer_compatibility_document:{id}" },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<RuntimeSerializerShapeProbe>>(0)!.Single();
        }

        public async Task<EncryptedBytesProbe> ReadEncryptedBytesShapeAsync(long id, byte[] plaintext, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                """
                SELECT type::is_object(protected_bytes) AS protected_bytes_is_envelope,
                       protected_bytes != $plaintext AS protected_bytes_are_not_plaintext
                FROM encrypted_binary_only_document WHERE id = type::record($id);
                """,
                new Dictionary<string, object?>
                {
                    ["id"] = $"encrypted_binary_only_document:{id}",
                    ["plaintext"] = plaintext
                },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<EncryptedBytesProbe>>(0)!.Single();
        }

        public async Task<RuntimeCollectionShapeProbe> ReadRuntimeCollectionShapeAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                """
                SELECT type::is_array(states) AS states_are_array,
                       states[0] AS first_state,
                       type::is_datetime(occurred_at[0]) AS first_occurred_at_is_datetime
                FROM runtime_collection_compatibility_document WHERE id = type::record($id);
                """,
                new Dictionary<string, object?> { ["id"] = $"runtime_collection_compatibility_document:{id}" },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<RuntimeCollectionShapeProbe>>(0)!.Single();
        }

        public async Task<NullNamingShapeProbe> ReadNullNamingShapeAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                """
                SELECT nested_payload.PascalName AS nested_pascal_name,
                       optional_simple IS NONE AS optional_simple_is_none
                FROM null_naming_compatibility_document WHERE id = type::record($id);
                """,
                new Dictionary<string, object?> { ["id"] = $"null_naming_compatibility_document:{id}" },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<NullNamingShapeProbe>>(0)!.Single();
        }

        public async Task<string> ReadRuntimeNumberShapeAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                "SELECT number_payload.decimalValue AS decimal_value FROM runtime_number_compatibility_document WHERE id = type::record($id);",
                new Dictionary<string, object?> { ["id"] = $"runtime_number_compatibility_document:{id}" },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<RuntimeNumberShapeProbe>>(0)!.Single().DecimalValue;
        }

        public async Task<NamingOnlyShapeProbe> ReadNamingOnlyShapeAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                """
                SELECT type::is_bytes(payload.wire_payloadbytes) AS wire_payloadbytes_are_bytes
                FROM naming_only_compatibility_document WHERE id = type::record($id);
                """,
                new Dictionary<string, object?> { ["id"] = $"naming_only_compatibility_document:{id}" },
                ct);
            response.EnsureAllOks();
            return response.GetValue<List<NamingOnlyShapeProbe>>(0)!.Single();
        }

        public async Task InsertNativeDriverDocumentAsync(long id, CancellationToken ct)
        {
            await using var store = await CreateStoreAsync(ct);
            var response = await store.Client.RawQuery(
                $$"""
                CREATE native_binary_parameter_document:{{id}} CONTENT {
                    id: native_binary_parameter_document:{{id}}, name: 'native-driver', state: 'Active',
                    payload: $payload, empty_payload: $empty_payload,
                    envelope: { payload: $envelope_payload },
                    items: [{ payload: $item_payload }], numbers: [7, 8, 9]
                };
                """,
                new Dictionary<string, object?>
                {
                    ["payload"] = new byte[] { 1, 2, 3 },
                    ["empty_payload"] = Array.Empty<byte>(),
                    ["envelope_payload"] = new byte[] { 4, 5, 6 },
                    ["item_payload"] = Enumerable.Range(0, 24).Select(value => (byte)value).ToArray()
                },
                ct);
            response.EnsureAllOks();
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var identity = await DockerAsync(["inspect", "--format", "{{.Name}}|{{index .Config.Labels \"aerodb.testfixture\"}}", _container], timeout.Token);
                if (identity == $"/{_container}|native-binary-parameter")
                    await DockerAsync(["rm", "-f", _container], timeout.Token, tolerateFailure: true);
            }
            catch { }
        }

        private async Task WaitReadyAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (!timeout.IsCancellationRequested)
            {
                try
                {
                    await using var store = await CreateStoreAsync(timeout.Token);
                    if ((await store.GetVersionAsync(timeout.Token))?.Contains("4.0.2", StringComparison.Ordinal) == true)
                        return;
                }
                catch { }
                await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
            }
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The isolated native binary fixture did not become ready.");
        }

        private static int GetAvailablePort()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static async Task<string> DockerAsync(IReadOnlyList<string> arguments, CancellationToken ct, bool tolerateFailure = false)
        {
            var start = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) throw new InvalidOperationException("Could not start Docker for the native binary fixture.");
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (!tolerateFailure && process.ExitCode != 0)
                throw new InvalidOperationException($"Docker command failed: {await error}{await output}");
            return (await output).Trim();
        }
    }
}
