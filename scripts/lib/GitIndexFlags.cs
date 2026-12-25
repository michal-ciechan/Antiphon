#nullable enable
using System;

namespace Antiphon.SourceProof;

internal static class GitIndexFlags
{
    // git ls-files -v emits a status letter before each path. Skip-worktree is S,
    // and assume-unchanged lowercases the status letter.
    internal static string? Error(ReadOnlySpan<byte> bytes, byte terminator)
    {
        while (!bytes.IsEmpty)
        {
            var end = bytes.IndexOf(terminator);
            if (end < 3 || bytes[1] != (byte)' ')
                return "index_flags_invalid";
            var flag = bytes[0];
            if (flag == (byte)'S' || flag is >= (byte)'a' and <= (byte)'z')
                return "indexed_path_hidden";
            if (flag is < (byte)'A' or > (byte)'Z')
                return "index_flags_invalid";
            bytes = bytes[(end + 1)..];
        }
        return null;
    }
}
