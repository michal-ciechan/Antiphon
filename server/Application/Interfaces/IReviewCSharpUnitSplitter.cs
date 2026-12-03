namespace Antiphon.Server.Application.Interfaces;

internal interface IReviewCSharpUnitSplitter
{
    IReadOnlyList<ReviewUnitSpan> Split(string text, CancellationToken ct);
}

internal sealed record ReviewUnitSpan(string Kind, string Name, int Start, int End);
