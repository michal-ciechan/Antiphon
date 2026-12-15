namespace Antiphon.Server.Application.Interfaces;

/// <summary>What one image revision read found (CARD-2418 D-7).</summary>
public enum ImageRevisionStatus
{
    /// <summary>The image's <c>org.opencontainers.image.revision</c> is a full lowercase commit SHA: <see cref="ImageRevision.Sha"/>.</summary>
    Found,

    /// <summary>The image was read and carries no revision label that is a commit SHA: the range falls back to the ref template.</summary>
    Missing,

    /// <summary>The registry is not an <c>https</c> URI whose host is allowlisted: nothing was requested, and the range uses the ref template.</summary>
    NotAllowed,

    /// <summary>The read failed (timeout, non-success, a redirect off the host, an oversize body): the range is unresolved.</summary>
    Failed,
}

/// <summary>
/// CARD-2418 (D-7): the result of an image revision read. <see cref="Failure"/> names only the kind of failure or the HTTP status,
/// never a token, header or request URL.
/// </summary>
public sealed record ImageRevision(ImageRevisionStatus Status, string? Sha = null, string? Failure = null)
{
    public static ImageRevision Found(string sha) => new(ImageRevisionStatus.Found, sha);

    public static ImageRevision Missing { get; } = new(ImageRevisionStatus.Missing);

    public static ImageRevision NotAllowed { get; } = new(ImageRevisionStatus.NotAllowed);

    public static ImageRevision Failed(string failure) => new(ImageRevisionStatus.Failed, Failure: failure);
}

/// <summary>
/// CARD-2418 (D-7): reads the <c>org.opencontainers.image.revision</c> of an image tag from an allowlisted OCI registry (the
/// manifest, then its config blob; no layer). The registry client stays in Infrastructure; <c>ReviewShippedChanges.ResolveAsync</c>
/// is the only caller.
/// </summary>
public interface IImageRevisionReader
{
    /// <summary>
    /// The revision label of <paramref name="repository"/>:<paramref name="tag"/> on <paramref name="registry"/> (an <c>https</c> URI from
    /// configuration, never from the pull request). A registry whose host is not allowlisted is <see cref="ImageRevisionStatus.NotAllowed"/>
    /// and is not requested.
    /// </summary>
    Task<ImageRevision> ReadRevisionAsync(string registry, string repository, string tag, CancellationToken ct);
}
