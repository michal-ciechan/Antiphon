namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #388: one classified reply, as its learn signal records it, with the teams of its run.</summary>
public sealed record ReviewReplyReadingRow(string Classifier, string? OptionSet, string? Provider, string? Model, string? JudgementJson,
    IReadOnlyList<string> OwnerTeams, string? LayerTeam);

/// <summary>GitHub #388: the replies read in a period, for the reply bar's figures.</summary>
public interface IReviewReplyReadingStore
{
    /// <summary>The newest <paramref name="max"/> replies classified in the period on runs <paramref name="scope"/> reads.</summary>
    Task<IReadOnlyList<ReviewReplyReadingRow>> RepliesAsync(ReviewRunScope scope, string? repo, DateTime since, DateTime until, int max, CancellationToken ct);
}
