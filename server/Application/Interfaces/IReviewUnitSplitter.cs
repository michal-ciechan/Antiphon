namespace Antiphon.Server.Application.Interfaces;

/// <summary>Recognizes repository file kinds and returns ordered, non-overlapping UTF-16 source spans.
/// Return an empty list when the source cannot be split structurally.</summary>
public interface IReviewUnitSplitter
{
    bool Supports(string path);
    IReadOnlyList<ReviewUnitSpan> Split(string path, string text, int preferredMaxChars, CancellationToken ct);

    ReviewUnitParse Parse(string path, string text, int preferredMaxChars, CancellationToken ct) =>
        new(Split(path, text, preferredMaxChars, ct), [], []);
}

public sealed record ReviewUnitParse(IReadOnlyList<ReviewUnitSpan> Spans, IReadOnlyList<string> Imports,
    IReadOnlyList<string> Namespaces);

public sealed record ReviewUnitSpan(string Kind, string Name, int Start, int End);
