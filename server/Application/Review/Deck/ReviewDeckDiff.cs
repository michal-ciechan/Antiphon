using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>GitHub #311: one deck.diff input and the file coverage recorded for that exact selection.</summary>
public sealed record ReviewDeckDiff(CompletionInput Input, IReadOnlyList<DeckDiffFile> Coverage)
{
    internal static ReviewDeckDiff Select(IReadOnlyList<string> paths, IReadOnlyDictionary<string, string> sections,
        ReviewFileClassifier classifier, int budget)
    {
        var pack = ReviewPackDiff.Build(paths, sections, budget, classifier, forDeck: true);
        var coverage = pack.Files.Select(file => new DeckDiffFile(file.Path, file.State switch
        {
            ReviewPackDiffState.Full => "full",
            ReviewPackDiffState.Headers => "headers",
            ReviewPackDiffState.Summarised => "summarised",
            _ => "noText",
        })).ToList();
        if (pack.Parts.Count == 0)
            return new(new("deck.diff", ReviewPromptInputs.Unavailable), coverage);

        var text = new StringBuilder();
        foreach (var part in pack.Parts)
            text.Append(part.Text);
        // Headers already name their file. Class counts and files with no patch still need a path.
        foreach (var file in coverage.Where(f => f.State is "summarised" or "noText"))
            text.Append("... ").Append(file.Path).Append(" (").Append(file.State).Append(")\n");
        return new(new("deck.diff", text.ToString()), coverage);
    }
}
