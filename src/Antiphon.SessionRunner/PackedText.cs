using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-2738: text that is kept but rarely read, held compressed. It packs the UTF-16 code units
/// themselves, so a surrogate pair cut in half by a trim comes back exactly as it went in.
/// </summary>
internal sealed class PackedText
{
    private readonly byte[] _bytes;

    private PackedText(byte[] bytes, int length) => (_bytes, Length) = (bytes, length);

    /// <summary>Characters in the text.</summary>
    internal int Length { get; }

    /// <summary>Bytes held for it.</summary>
    internal int PackedBytes => _bytes.Length;

    internal static PackedText Pack(StringBuilder text)
    {
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            foreach (var chunk in text.GetChunks())
                deflate.Write(MemoryMarshal.AsBytes(chunk.Span));
        }
        return new PackedText(packed.ToArray(), text.Length);
    }

    internal string Unpack() => string.Create(Length, _bytes, static (text, bytes) =>
    {
        using var deflate = new DeflateStream(new MemoryStream(bytes, writable: false), CompressionMode.Decompress);
        deflate.ReadExactly(MemoryMarshal.AsBytes(text));
    });
}
