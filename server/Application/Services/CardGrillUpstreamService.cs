using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #182: registers the grill-with-ui repo with the review source watcher (GitHub #67/#68/#119) as source
/// <c>grill-with-ui</c>, pinned at the vendored commit (pin.json), mode <c>watch</c>, its outputs the vendored files (so a move
/// flags them and, with <c>Review:SourceDraftChain</c>, an agent drafts the update).
/// </summary>
public sealed class CardGrillUpstreamSource(IOptions<CardGrillSettings> settings) : IReviewWatchedSourceProvider
{
    public const string VendoredDirectory = "server/ThirdParty/grill-with-ui";

    public IReadOnlyList<ReviewSourceSettings> Sources()
    {
        var upstream = settings.Value.Upstream;
        if (!upstream.Watch)
            return [];
        var pin = GrillUpstream.Pin;
        var source = new ReviewSourceSettings
        {
            Name = GrillUpstream.SourceName,
            Host = ReviewHost.GitHub,
            Repo = string.IsNullOrWhiteSpace(upstream.Repo) ? pin.Repo : upstream.Repo.Trim(),
            Sha = pin.Commit,
            Ref = string.IsNullOrWhiteSpace(upstream.Ref) ? pin.Ref : upstream.Ref.Trim(),
            Mode = ReviewSourceSettings.WatchMode,
        };
        source.Outputs.Instructions.AddRange(pin.Files.Select(f => $"{VendoredDirectory}/{f.Name}"));
        return [source];
    }
}

/// <summary>
/// GitHub #182: what the watcher last saw of the grill-with-ui upstream, classified for a pin bump: which changed files are the
/// page, the interview method (SKILL.md, the visual brief) or the schema and patch rules (server.mjs), which vendored files must
/// be refreshed, the proposed pin.json (the new commit and each refreshed file's hash, read from the code host), any send action
/// or state key the new SKILL.md documents that this pin does not (they already pass through: carried, queued, forwarded), and
/// the steps of the bump.
/// </summary>
public sealed class CardGrillUpstreamService(ReviewSourceWatcher watcher, CodeHostRouter router)
{
    public static readonly IReadOnlyList<string> BumpSteps =
    [
        "Clone the upstream at the new commit (git clone https://github.com/jasonku09/grill-with-ui && git checkout <commit>).",
        "Copy every file listed in pin.json byte for byte from the git blobs (git cat-file blob <commit>:<file> > server/ThirdParty/grill-with-ui/<file>), never through an editor.",
        "Write the proposed pin.json (commit and sha256 per file); GrillUpstreamPinTests checks every vendored file against it.",
        "If server.mjs changed, compare its patch rules with GrillPatch (and the cases in test/server.test.mjs with GrillPatchParityTests) and port any change.",
        "Run upstream's own tests in the clone: node --test test/ (and the page end-to-end tests: npm i -D playwright && node --test test/*.e2e.mjs).",
        "Run Antiphon's grill tests (GrillPatchParityTests, GrillBranchingTests, GrillUpstreamPinTests, CardGrillApiTests), then accept the move: POST /api/review-sources/grill-with-ui/accept.",
    ];

    public async Task<CardGrillUpstreamDto> StatusAsync(bool check, CancellationToken ct)
    {
        var pin = GrillUpstream.Pin;
        var statuses = check || watcher.Status.All(s => s.Name != GrillUpstream.SourceName) ? await watcher.CheckAsync(ct) : watcher.Status;
        var status = statuses.FirstOrDefault(s => s.Name == GrillUpstream.SourceName);
        if (status is null)
        {
            return new CardGrillUpstreamDto(GrillUpstream.SourceName, pin.Repo, pin.Ref, pin.Commit, "not-watched", null, 0, new Dictionary<string, IReadOnlyList<string>>(),
                [], null, BumpSteps, "CardGrill:Upstream:Watch is off.", GrillUpstream.SendActions, GrillUpstream.StateKeys);
        }

        var changed = status.ChangedPaths.GroupBy(GrillUpstream.Classify)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Order(StringComparer.Ordinal).ToList());
        var vendored = status.ChangedPaths.Where(p => pin.Files.Any(f => f.Name == p)).ToList();
        string? proposed = null;
        var detail = new StringBuilder(status.Detail ?? "");
        var state = status.State;
        if (!string.Equals(status.PinnedSha, pin.Commit, StringComparison.OrdinalIgnoreCase))
        {
            state = "accepted-not-vendored";
            detail.Append($" The watcher's pin is {status.PinnedSha} but the vendored files are still {pin.Commit}: take the pin bump.");
        }

        if (status is { State: "moved" or "rejected", UpstreamSha: { } upstream })
        {
            var (pinText, newActions, newKeys) = await ProposeAsync(status.Repo, upstream, pin, vendored, ct);
            proposed = pinText;
            if (newActions.Count > 0)
                detail.Append($" New send actions in the new SKILL.md (queued and forwarded already): {string.Join(", ", newActions)}.");
            if (newKeys.Count > 0)
                detail.Append($" New state keys in the new SKILL.md (carried through already): {string.Join(", ", newKeys)}.");
        }

        return new CardGrillUpstreamDto(status.Name, status.Repo, status.Ref ?? pin.Ref, pin.Commit, state, status.UpstreamSha, status.AheadBy, changed, vendored,
            proposed, BumpSteps, detail.ToString().Trim(), GrillUpstream.SendActions, GrillUpstream.StateKeys)
        {
            Diff = status.Diff,
        };
    }

    private async Task<(string Pin, IReadOnlyList<string> Actions, IReadOnlyList<string> Keys)> ProposeAsync(string repo, string upstream, GrillPin pin,
        IReadOnlyList<string> vendored, CancellationToken ct)
    {
        var binding = router.Resolve(ReviewHost.GitHub, repo, null, null, null);
        var files = new JsonObject();
        IReadOnlyList<string> actions = [];
        IReadOnlyList<string> keys = [];
        foreach (var file in pin.Files)
        {
            var hash = file.Sha256;
            if (vendored.Contains(file.Name))
            {
                try
                {
                    var text = await binding.Host.ReadFileAsync(binding.Target, upstream, file.Name, ct);
                    hash = text is null ? "(removed upstream)" : GrillUpstream.Sha256(Encoding.UTF8.GetBytes(text));
                    if (file.Name == "SKILL.md" && text is not null)
                        (actions, keys) = Documented(text);
                }
                catch (CodeHostException e)
                {
                    hash = $"(read it from {upstream} and hash it: {e.Message})";
                }
            }

            files[file.Name] = new JsonObject { ["sha256"] = hash, ["role"] = file.Role };
        }

        var proposed = new JsonObject
        {
            ["name"] = GrillUpstream.SourceName, ["source"] = pin.Source, ["repo"] = pin.Repo, ["ref"] = pin.Ref, ["commit"] = upstream, ["license"] = "MIT",
            ["files"] = files,
        };
        return (proposed.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), actions, keys);
    }

    private static (IReadOnlyList<string> Actions, IReadOnlyList<string> Keys) Documented(string skill) => GrillUpstreamDocs.Documented(skill);
}
