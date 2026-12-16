using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>
/// GitHub #294 follow-up: the build of the review engine (this assembly: the request builders, pack layout, prompt templates and
/// answer mapping) a run was made by, stamped on each run (<c>ReviewRun.EngineVersion</c>). An eval start's cache preview counts the
/// steps of an earlier run made by another build as misses: an engine upgrade changes the reviewer keys without the start changing
/// anything.
/// <para>
/// It is the first 12 hex digits of a SHA-256 over what the compiled engine is made of: its identifiers and string literals (the
/// #Strings and #US heaps), its signatures, constants and attribute values (the #Blob heap without the assembly's own attributes),
/// every method body, the data of initialised fields, and the embedded resources (the workflow and the seed checks). A deployed
/// build stamps its commit into the assembly's informational version, which changes the module version id on every deploy; leaving
/// the assembly attributes out keeps the version the same until the engine itself changes.
/// </para>
/// </summary>
public static class ReviewEngineVersion
{
    public static string Current { get; } = Of(typeof(ReviewEngineVersion).Assembly);

    public static string Of(Assembly assembly)
    {
        using var image = File.OpenRead(assembly.Location);
        return Of(image);
    }

    public static string Of(Stream image)
    {
        using var pe = new PEReader(image, PEStreamOptions.LeaveOpen | PEStreamOptions.PrefetchEntireImage);
        var md = pe.GetMetadataReader();
        var metadata = pe.GetMetadata().GetContent();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        Add(hash, Heap(md, metadata, HeapIndex.String));
        Add(hash, Heap(md, metadata, HeapIndex.UserString));
        // Blob by blob: the heap's padding grows and shrinks with the stamp's length, and empty blobs carry nothing.
        var stamped = md.GetCustomAttributes(EntityHandle.AssemblyDefinition).Select(h => md.GetCustomAttribute(h).Value).ToHashSet();
        for (var blob = md.GetNextHandle(default(BlobHandle)); !blob.IsNil; blob = md.GetNextHandle(blob))
        {
            var bytes = md.GetBlobReader(blob);
            if (bytes.Length > 0 && !stamped.Contains(blob))
                Add(hash, md.GetBlobBytes(blob));
        }

        foreach (var handle in md.MethodDefinitions)
        {
            var rva = md.GetMethodDefinition(handle).RelativeVirtualAddress;
            if (rva != 0)
                Add(hash, pe.GetSectionData(rva).GetContent(0, pe.GetMethodBody(rva).Size).AsSpan());
        }
        foreach (var handle in md.FieldDefinitions)
        {
            var field = md.GetFieldDefinition(handle);
            var rva = field.GetRelativeVirtualAddress();
            if (rva != 0 && DataSize(md, field) is > 0 and var size)
                Add(hash, pe.GetSectionData(rva).GetContent(0, size).AsSpan());
        }
        var resources = pe.PEHeaders.CorHeader!.ResourcesDirectory;
        foreach (var handle in md.ManifestResources)
        {
            var resource = md.GetManifestResource(handle);
            if (!resource.Implementation.IsNil)
                continue;
            var reader = pe.GetSectionData(resources.RelativeVirtualAddress).GetReader((int)resource.Offset, resources.Size - (int)resource.Offset);
            Add(hash, reader.ReadBytes(reader.ReadInt32()));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    private static ReadOnlySpan<byte> Heap(MetadataReader md, System.Collections.Immutable.ImmutableArray<byte> metadata, HeapIndex heap) =>
        metadata.AsSpan().Slice(md.GetHeapMetadataOffset(heap), md.GetHeapSize(heap));

    // An initialised field's data is as long as its type: a fixed-size struct (the compiler's array-initialiser types) or a primitive.
    private static int DataSize(MetadataReader md, FieldDefinition field)
    {
        var signature = md.GetBlobReader(field.Signature);
        signature.ReadSignatureHeader();
        var type = signature.ReadSignatureTypeCode();
        return type switch
        {
            SignatureTypeCode.Boolean or SignatureTypeCode.SByte or SignatureTypeCode.Byte => 1,
            SignatureTypeCode.Char or SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 => 2,
            SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or SignatureTypeCode.Single => 4,
            SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or SignatureTypeCode.Double => 8,
            SignatureTypeCode.TypeHandle when signature.ReadTypeHandle() is { Kind: HandleKind.TypeDefinition } t
                => md.GetTypeDefinition((TypeDefinitionHandle)t).GetLayout().Size,
            _ => 0,
        };
    }

    private static void Add(IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private static void Add(IncrementalHash hash, byte[] bytes) => Add(hash, bytes.AsSpan());
}
