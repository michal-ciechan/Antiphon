namespace Antiphon.Server.Application.Services;

public sealed record SourceMember(string OriginalRelativePath, string StoredFile, string? ZipEntry,
    long Length, string Sha256);
public sealed record OmittedSource(string OriginalRelativePath, long Length, string Reason);
public sealed record SourceManifest(int Version, bool Complete, IReadOnlyList<SourceMember> Sources,
    IReadOnlyList<OmittedSource> Omitted);
