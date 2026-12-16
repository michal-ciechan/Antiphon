using System.Text.Json;

namespace Antiphon.Server.Application.Services;

/// <summary>GitHub #290: one icon of the set: its key (the file <c>client/public/avatars/icons/&lt;key&gt;.svg</c>), name and search tags.</summary>
public sealed record AvatarIconDto(string Key, string Name, IReadOnlyList<string> Tags);

/// <summary>
/// GitHub #290: the avatar icon set shipped with the product (about 550 Fluent Emoji Flat pictures of animals, food, objects, vehicles
/// and places; MIT, notice beside the files), read from the embedded <c>avatar-icons.json</c>. The order is fixed: the hash fallback
/// indexes it, and the client does the same.
/// </summary>
public static class AvatarIconSet
{
    private const string ResourceName = "Antiphon.Server.People.avatar-icons.json";

    private static readonly Lazy<(IReadOnlyList<AvatarIconDto> All, IReadOnlySet<string> Keys)> Loaded = new(Load);

    public static IReadOnlyList<AvatarIconDto> All => Loaded.Value.All;

    public static IReadOnlySet<string> Keys => Loaded.Value.Keys;

    public static bool Contains(string key) => Keys.Contains(key);

    /// <summary>The icon of a person nobody stored one for: the set indexed by a hash of the lower-cased login (the client's loginHash).</summary>
    public static string FallbackFor(string login) => All[(int)(LoginHash(login) % (uint)All.Count)].Key;

    /// <summary>FNV-1a over the code points of the lower-cased login (as the client's <c>loginHash</c>).</summary>
    public static uint LoginHash(string login)
    {
        var hash = 0x811c9dc5u;
        foreach (var rune in login.ToLowerInvariant().EnumerateRunes())
        {
            hash ^= (uint)rune.Value;
            hash *= 0x01000193u;
        }

        return hash;
    }

    private static (IReadOnlyList<AvatarIconDto>, IReadOnlySet<string>) Load()
    {
        using var stream = typeof(AvatarIconSet).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The avatar icon set ({ResourceName}) is not embedded.");
        using var document = JsonDocument.Parse(stream);
        var icons = document.RootElement.GetProperty("icons").EnumerateArray()
            .Select(e => new AvatarIconDto(e.GetProperty("key").GetString()!, e.GetProperty("name").GetString()!,
                e.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!).ToList()))
            .ToList();
        return (icons, icons.Select(i => i.Key).ToHashSet(StringComparer.Ordinal));
    }
}

/// <summary>GitHub #290: the size of a PNG from its header (signature and IHDR), without decoding it.</summary>
public static class PngHeader
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>True for bytes that start with the PNG signature and an IHDR chunk; its width and height come out.</summary>
    public static bool TryRead(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 33 || !bytes[..8].SequenceEqual(Signature))
            return false;
        // Chunk length 13, type IHDR, then width and height (big-endian).
        if (ReadInt(bytes[8..]) != 13 || bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R')
            return false;
        width = ReadInt(bytes[16..]);
        height = ReadInt(bytes[20..]);
        return width > 0 && height > 0;
    }

    private static int ReadInt(ReadOnlySpan<byte> b) => (b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3];
}
