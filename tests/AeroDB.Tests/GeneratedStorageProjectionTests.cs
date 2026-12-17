using System.Text.Json.Serialization;
using AeroDB.Sable;
using AeroDB.Sable.Metadata;
using Shouldly;
using TUnit.Core;

namespace AeroDB.Tests;

public sealed class GeneratedStorageProjectionTests
{
    [Test]
    public void Generated_storage_projection_keeps_root_and_nested_owner_property_names_and_clones_binary_values()
    {
        var rootBytes = new byte[] { 1, 2, 3 };
        var nestedBytes = new byte[] { 4, 5, 6 };
        var listBytes = new byte[] { 7, 8, 9 };
        var document = new GeneratedStorageProjectionDocument
        {
            Id = 701L,
            RootBytes = rootBytes,
            Payload = new GeneratedStorageProjectionPayload { Binary = nestedBytes },
            Payloads = [new GeneratedStorageProjectionPayload { Binary = listBytes }]
        };

        MetadataRegistry.TryProjectStorage(document, out var projection).ShouldBeTrue();

        projection.SourceType.ShouldBe(typeof(GeneratedStorageProjectionDocument));
        var root = Property(projection, "RootBytes").Value.ShouldBeOfType<byte[]>();
        var payload = Property(projection, "Payload").Value.ShouldBeOfType<GeneratedStorageObject>();
        var nested = Property(payload, "Binary").Value.ShouldBeOfType<byte[]>();
        var payloads = Property(projection, "Payloads").Value
            .ShouldBeAssignableTo<IReadOnlyList<GeneratedStorageObject>>();
        var listed = Property(payloads!.Single(), "Binary").Value.ShouldBeOfType<byte[]>();

        root.ShouldBe(rootBytes);
        nested.ShouldBe(nestedBytes);
        listed.ShouldBe(listBytes);

        rootBytes[0] = 99;
        nestedBytes[0] = 99;
        listBytes[0] = 99;
        root.ShouldBe(new byte[] { 1, 2, 3 });
        nested.ShouldBe(new byte[] { 4, 5, 6 });
        listed.ShouldBe(new byte[] { 7, 8, 9 });
    }

    [Test]
    public void Generated_storage_projection_falls_back_for_custom_serialization_shapes()
    {
        MetadataRegistry.TryProjectStorage(
            new CustomSerializedStorageProjectionDocument { Id = 702L, Payload = [1, 2, 3] },
            out _).ShouldBeFalse();
    }

    private static GeneratedStorageProperty Property(GeneratedStorageObject storage, string propertyName) =>
        storage.Properties.Single(property => property.ClrPropertyName == propertyName);
}

public abstract class GeneratedStorageProjectionBase : SableDocument<long>
{
    public byte[] RootBytes { get; set; } = [];
}

public sealed class GeneratedStorageProjectionDocument : GeneratedStorageProjectionBase
{
    public GeneratedStorageProjectionPayload Payload { get; set; } = new();
    public List<GeneratedStorageProjectionPayload> Payloads { get; set; } = [];
}

public sealed class GeneratedStorageProjectionPayload
{
    public byte[] Binary { get; set; } = [];
}

public sealed class CustomSerializedStorageProjectionDocument : SableDocument<long>
{
    [JsonPropertyName("payload")]
    public byte[] Payload { get; set; } = [];
}
