using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: writes the hunks JSON from the unified diff at the pinned SHAs, with no model call. Hunk ids are <c>h1</c>, <c>h2</c>, ...
/// in diff order; each line carries its old and new line number. A file's anchor is <c>diff-</c> + the lower-case hex sha256 of its
/// path, the anchor the code host's Files tab uses, so a reader builds deep links with no network call.
/// </summary>
public static partial class ReviewDeckHunksBuilder
{
    public const int Version = 1;

    [GeneratedRegex(@"^@@ -(?<os>\d+)(?:,(?<ol>\d+))? \+(?<ns>\d+)(?:,(?<nl>\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    public static string Anchor(string path) =>
        "diff-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();

    public static DeckHunks Build(string? diff, IReadOnlyList<CodeHostChangedFile> changed, ReviewFileClassifier classifier, string headSha) =>
        FromSections(ReviewDiffAnchors.Sections(diff), changed, classifier, headSha);

    internal static DeckHunks FromSections(IReadOnlyDictionary<string, string> sections, IReadOnlyList<CodeHostChangedFile> changed,
        ReviewFileClassifier classifier, string headSha)
    {
        var files = new List<DeckFile>();
        var hunks = new List<DeckHunk>();
        var statuses = changed.ToDictionary(f => f.Path, f => f, StringComparer.Ordinal);
        foreach (var (path, section) in sections)
        {
            var (added, removed, oldPath) = (0, 0, (string?)null);
            DeckHunkDraft? current = null;
            var (oldLine, newLine) = (0, 0);
            foreach (var line in section.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (line.StartsWith(ReviewDiffAnchors.FileMarker, StringComparison.Ordinal))
                {
                    Close();
                    current = null;
                    continue;
                }
                if (line.StartsWith("--- ", StringComparison.Ordinal) && current is null)
                {
                    oldPath = ReviewDiffAnchors.HeaderPath(line[4..], "a/");
                    continue;
                }

                if (HunkHeader().Match(line) is { Success: true } header)
                {
                    Close();
                    oldLine = int.Parse(header.Groups["os"].Value);
                    newLine = int.Parse(header.Groups["ns"].Value);
                    current = new DeckHunkDraft(line, oldLine, Count(header.Groups["ol"]), newLine, Count(header.Groups["nl"]));
                    continue;
                }

                // A hunk ends when both sides have their counted lines; what follows (a trailing blank) is not part of it.
                if (current is null || current.OldSeen >= current.OldLines && current.NewSeen >= current.NewLines)
                    continue;
                if (line.StartsWith('+'))
                {
                    current.Lines.Add(new DeckLine("add", null, newLine++, line[1..]));
                    current.NewSeen++;
                    added++;
                }
                else if (line.StartsWith('-'))
                {
                    current.Lines.Add(new DeckLine("del", oldLine++, null, line[1..]));
                    current.OldSeen++;
                    removed++;
                }
                else if (line.StartsWith(' ') || line.Length == 0)
                {
                    current.Lines.Add(new DeckLine("ctx", oldLine++, newLine++, line.Length == 0 ? "" : line[1..]));
                    current.OldSeen++;
                    current.NewSeen++;
                }
            }

            Close();
            var status = statuses.TryGetValue(path, out var known) ? known.Status.ToString().ToLowerInvariant()
                : oldPath is null ? "added" : "modified";
            files.Add(new DeckFile(path, oldPath is not null && oldPath != path ? oldPath : null, status, added, removed, Anchor(path),
                classifier.Classify(path).ToString().ToLowerInvariant()));

            void Close()
            {
                if (current is null)
                    return;
                hunks.Add(new DeckHunk($"h{hunks.Count + 1}", path, current.Header, current.OldStart, current.OldLines, current.NewStart,
                    current.NewLines, current.Lines));
                current = null;
            }
        }

        // A changed file the diff does not show (binary, or cut by the host) still gets its row and anchor.
        foreach (var file in changed.Where(f => files.All(d => d.Path != f.Path)))
            files.Add(new DeckFile(file.Path, null, file.Status.ToString().ToLowerInvariant(), file.Additions, file.Deletions, Anchor(file.Path),
                classifier.Classify(file.Path).ToString().ToLowerInvariant()));

        return new DeckHunks(Version, headSha, files, hunks);
    }

    /// <summary>Whether <paramref name="line"/> is a new-side line (added or context) of a hunk of <paramref name="path"/>.</summary>
    public static bool InDiff(DeckHunks hunks, string path, int line) =>
        hunks.Hunks.Any(h => h.Path == path && h.Lines.Any(l => l.New == line));

    private static int Count(Group group) => group.Success ? int.Parse(group.Value) : 1;

    private sealed record DeckHunkDraft(string Header, int OldStart, int OldLines, int NewStart, int NewLines)
    {
        public List<DeckLine> Lines { get; } = [];
        public int OldSeen { get; set; }
        public int NewSeen { get; set; }
    }
}
