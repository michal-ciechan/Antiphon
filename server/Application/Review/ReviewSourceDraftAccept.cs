using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>Evaluates a plain source conversion and commits an approved proposal before moving its pin.</summary>
internal static partial class ReviewSourceDraftAccept
{
    internal const string Method = "source-draft";
    private const string Actor = "antiphon:source-draft";
    private const string Check = "check";
    private const string Instructions = "instructions";
    private const string DraftTruncated = "\n[draft truncated]";

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CategorySegment();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdSegment();

    internal static ReviewSourceDraftDto Parse(ReviewSourceDraftDto draft, ReviewSourceSettings source, ReviewSourceStatusDto status,
        ReviewSettings settings, bool convertedTextTruncated)
    {
        var conflicts = new List<string>();
        var envelope = ReadEnvelope(draft.Text, conflicts);
        if (envelope is null)
        {
            conflicts.Add("The model did not return a source conversion JSON object.");
            return draft with
            {
                Text = CapDraft(draft.Text),
                Gate = ReviewLayerReMerge.HumanGate,
                Conflicts = conflicts,
                Reasons = conflicts,
            };
        }

        var declared = ReviewSourceOutputsDto.Of(source);
        var outputs = BindOutputs(envelope.Outputs, declared, conflicts);
        var guards = new List<string>();
        var local = InspectOutputs(outputs, settings, conflicts, guards);
        var rendered = Render(envelope);
        if (draft.Text.Length > ReviewSourceDrafts.MaxDraftChars || rendered.Length > ReviewSourceDrafts.MaxDraftChars)
            conflicts.Add("The conversion draft exceeded its text limit.");
        if (convertedTextTruncated)
            conflicts.Add("The converted files sent to the model were truncated.");

        var confidence = envelope.Confidence;
        if (confidence is not null)
        {
            foreach (var output in envelope.Outputs.Where(o => !o.Unchanged && o.Confidence is not null))
                confidence = Math.Min(confidence.Value, output.Confidence!.Value);
        }

        var complete = local.Count == declared.Checks.Count + declared.Instructions.Count && local.Count == outputs.Count;
        var draftWithOutputs = draft with
        {
            Text = CapDraft(rendered),
            Method = Method,
            MergeMethod = ReviewLayerReMerge.AgentMethod,
            Confidence = confidence,
            Outputs = envelope.Outputs,
            Files = outputs.Where(o => !o.Unchanged && o.Text is not null).ToDictionary(Key, o => o.Text!, StringComparer.Ordinal),
            OldHash = complete ? Hash(local, proposed: false) : null,
            NewHash = complete ? Hash(local, proposed: true) : null,
            FromSha = status.PinnedSha,
        };
        return Decide(draftWithOutputs, status.Diff, settings, conflicts, guards);
    }

    private static ReviewSourceDraftDto Decide(ReviewSourceDraftDto draft, string? diff, ReviewSettings settings,
        List<string> conflicts, List<string> guards)
    {
        if (string.IsNullOrWhiteSpace(diff) || diff.StartsWith("(diff unavailable:", StringComparison.Ordinal))
            conflicts.Add("The upstream diff is unavailable.");
        else if (diff.Contains(ReviewSourceDrafts.DiffTruncated, StringComparison.Ordinal))
            conflicts.Add("The upstream diff was truncated by the watcher.");
        else if (diff.Length > ReviewSourceWatcher.MaxDiffChars)
            conflicts.Add("The upstream diff sent to the model was truncated.");

        var mergeGate = new ReviewLayerMergeGateDto(settings.SourceDraftMinConfidence, "Review:SourceDraftMinConfidence",
            settings.SourceDraftMaxDiffLines, "Review:SourceDraftMaxDiffLines");
        var lines = DiffLines(ReviewSourceDrafts.CapDiff(diff));
        var reasons = conflicts.Concat(guards).ToList();
        if (draft.Confidence is double confidence && confidence < mergeGate.MinConfidence)
            reasons.Add(FormattableString.Invariant($"confidence {confidence} < {mergeGate.MinConfidence} ({mergeGate.MinConfidenceFrom})"));
        if (mergeGate.MaxDiffLines > 0 && lines > mergeGate.MaxDiffLines)
            reasons.Add($"{lines} changed lines exceed {mergeGate.MaxDiffLines} ({mergeGate.MaxDiffLinesFrom})");
        if (!settings.SourceDraftAutoAccept)
            reasons.Add("Review:SourceDraftAutoAccept is off.");

        var approved = reasons.Count == 0;
        return draft with
        {
            Conflicts = conflicts,
            GuardHits = guards,
            DiffLines = lines,
            Reasons = reasons,
            Gate = approved ? ReviewLayerReMerge.AutoApproved : ReviewLayerReMerge.HumanGate,
            ApprovalRule = approved ? Method : null,
            MergeGate = mergeGate,
        };
    }

    /// <summary>A null result lets the next watch pass retry a failed store operation.</summary>
    internal static async Task<ReviewSourceDraftDto?> TryAcceptAsync(IReviewSourcePinStore? pins, ReviewSourceSettings source,
        ReviewSourceStatusDto status, ReviewSourceDraftDto draft, ReviewSettings settings, TimeProvider time, ILogger logger, CancellationToken ct)
    {
        if (draft.Gate != ReviewLayerReMerge.AutoApproved)
            return draft;
        if (pins is null)
        {
            const string reason = "The review source pin store is unavailable.";
            logger.LogWarning("Could not auto-accept review source {Source}: {Reason}", source.Name, reason);
            return Hold(draft, reason);
        }

        try
        {
            var events = await pins.EventsForAsync([source.Name], ct);
            var from = ReviewSourcePins.Effective(source, events);
            if (from is null || !string.Equals(from, status.PinnedSha, StringComparison.OrdinalIgnoreCase)
                || ReviewSourcePins.IsRejected(source, from, draft.UpstreamSha, events))
                return Hold(draft, "The source pin or decision changed while the conversion was drafting.");

            return await CommitAsync(pins, source, status, draft, settings, time, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not store the auto-accept of review source {Source} at {Upstream}: {ErrorType}",
                source.Name, draft.UpstreamSha, ex.GetType().Name);
            return null;
        }
    }

    internal static async Task<ReviewSourceDraftDto> CommitAsync(IReviewSourcePinStore pins, ReviewSourceSettings source,
        ReviewSourceStatusDto status, ReviewSourceDraftDto draft, ReviewSettings settings, TimeProvider time, CancellationToken ct)
    {
        if (settings.SourceDraftWritesFiles)
        {
            var conflicts = new List<string>();
            var guards = new List<string>();
            var outputs = InspectOutputs(draft.Outputs!, settings, conflicts, guards);
            if (conflicts.Count != 0 || guards.Count != 0)
                return Hold(draft with { Conflicts = conflicts, GuardHits = guards }, string.Join(" ", conflicts.Concat(guards)));
            if (Hash(outputs, proposed: false) != draft.OldHash)
                return Hold(draft, "The declared outputs changed before write.");
            ct.ThrowIfCancellationRequested();
            if (WriteDeclaredOutputs(outputs) is { } error)
                return Hold(draft, error);
        }

        var gate = draft.MergeGate!;
        var note = FormattableString.Invariant($"Source conversion (rule {draft.ApprovalRule}): confidence {draft.Confidence}, bar {gate.MinConfidence}, {draft.DiffLines} changed lines, limit {gate.LimitText}; upstream {status.PinnedSha} -> {draft.UpstreamSha}; chain {draft.Chain}, model {draft.Model ?? "unknown"}.");
        await pins.AddAsync(new ReviewSourcePinEvent
        {
            Id = Guid.NewGuid(),
            SourceName = source.Name,
            ConfigSha = source.Sha!.Trim(),
            FromSha = status.PinnedSha!,
            ToSha = draft.UpstreamSha,
            Action = ReviewSourcePins.Accepted,
            Actor = Actor,
            Note = note.Length > 2000 ? note[..2000] : note,
            ChangedPaths = status.ChangedPaths.ToList(),
            At = time.GetUtcNow().UtcDateTime,
            FlaggedOutputs = ReviewSourceOutputsDto.Of(source).Lines().ToList(),
            Draft = draft.Text,
            DraftOrigin = Method,
        }.WithMerge(draft), ct);
        return draft;
    }

    private static Envelope? ReadEnvelope(string text, List<string> conflicts)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("confidence", out _) && !root.TryGetProperty("outputs", out _))
                return null;
            if (HasDuplicateFields(root))
                conflicts.Add("The conversion object contains duplicate fields.");
            var confidence = ReadConfidence(root);
            if (confidence is null)
                conflicts.Add("The conversion needs confidence between 0 and 1.");

            var outputs = new List<ReviewSourceDraftOutputDto>();
            if (root.TryGetProperty("outputs", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var value in array.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Object)
                    {
                        conflicts.Add("Each declared output needs a JSON object.");
                        continue;
                    }

                    var name = ReadString(value, "name") ?? "";
                    var kind = ReadString(value, "kind") ?? "";
                    if (HasDuplicateFields(value))
                        conflicts.Add($"Output '{name}' contains duplicate fields.");
                    var unchangedValue = value.TryGetProperty("unchanged", out var flag) ? flag.ValueKind : JsonValueKind.False;
                    if (unchangedValue is not (JsonValueKind.True or JsonValueKind.False))
                        conflicts.Add($"Output '{name}' needs a boolean unchanged field.");
                    var unchanged = unchangedValue == JsonValueKind.True;
                    var rationale = ReadString(value, "rationale");
                    if (string.IsNullOrWhiteSpace(rationale))
                        conflicts.Add($"Output '{name}' needs a rationale.");
                    var outputConfidence = ReadConfidence(value);
                    var proposedText = unchanged ? null : ReadString(value, "text");
                    if (!unchanged && (outputConfidence is null || proposedText is null))
                        conflicts.Add($"Changed output '{name}' needs text and confidence between 0 and 1.");
                    outputs.Add(new(kind, name, rationale is { Length: > 500 } ? rationale[..500] : rationale, outputConfidence,
                        unchanged, proposedText));
                }
            }
            else
            {
                conflicts.Add("The conversion needs an outputs array.");
            }

            var dropped = root.TryGetProperty("dropped", out var notes) && notes.ValueKind == JsonValueKind.Array
                ? notes.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToList()
                : [];
            return new Envelope(confidence, outputs, dropped);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static List<ReviewSourceDraftOutputDto> BindOutputs(List<ReviewSourceDraftOutputDto> outputs, ReviewSourceOutputsDto declared,
        List<string> conflicts)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var bound = new List<ReviewSourceDraftOutputDto>();
        for (var i = 0; i < outputs.Count; i++)
        {
            var output = outputs[i];
            var declaredName = output.Kind switch
            {
                Check => declared.Checks.FirstOrDefault(id => string.Equals(id, output.Name, StringComparison.OrdinalIgnoreCase)),
                Instructions => declared.Instructions.FirstOrDefault(path => path == output.Name),
                _ => null,
            };
            if (declaredName is null)
            {
                conflicts.Add($"Unknown output '{Key(output)}'.");
                continue;
            }

            var item = output with { Name = declaredName };
            outputs[i] = item;
            if (seen.Add(Key(item)))
                bound.Add(item);
            else
                conflicts.Add($"Duplicate output '{Key(item)}'.");
        }

        foreach (var name in declared.Lines().Where(name => !seen.Contains(name)))
            conflicts.Add($"Missing output '{name}'.");
        if (declared.Checks.Distinct(StringComparer.OrdinalIgnoreCase).Count() != declared.Checks.Count
            || declared.Instructions.Distinct(StringComparer.Ordinal).Count() != declared.Instructions.Count)
            conflicts.Add("The source declares duplicate outputs.");
        return bound;
    }

    private static List<LocalOutput> InspectOutputs(IReadOnlyList<ReviewSourceDraftOutputDto> outputs, ReviewSettings settings,
        List<string> conflicts, List<string> guards)
    {
        var files = new List<LocalOutput>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var instancePath = settings.InstanceChecksPath;
        if (settings.SourceDraftWritesFiles && outputs.Any(o => o.Kind == Check && !o.Unchanged) && !Directory.Exists(instancePath))
            guards.Add("Review:InstanceChecksPath must exist to write checks.");

        IReadOnlyList<string>? checkFiles = null;
        foreach (var output in outputs)
        {
            var key = Key(output);
            if (HasParentSegment(output.Name))
            {
                guards.Add($"Output '{key}' contains a parent path segment.");
                continue;
            }
            if (output.Text is { Length: > ReviewSourceDrafts.MaxOutputChars })
            {
                guards.Add($"Output '{key}' exceeds the file text limit.");
                continue;
            }

            try
            {
                string? path;
                ReviewCheck? check = null;
                if (output.Kind == Check)
                {
                    if (output.Text is not null)
                    {
                        var parsed = ReviewCheckParser.Parse(output.Text, key);
                        check = parsed.Check;
                        if (parsed.Errors.Count != 0)
                            conflicts.AddRange(parsed.Errors);
                        if (check is not null && !string.Equals(check.Id, output.Name, StringComparison.OrdinalIgnoreCase))
                            conflicts.Add($"Output '{key}' has a mismatched front-matter id.");
                        if (check is not null && check.Status != "shadow")
                            guards.Add($"Output '{key}' must have status: shadow.");
                    }

                    checkFiles ??= Directory.Exists(instancePath) ? ReviewCheckCatalogue.InstanceFiles(instancePath!) : [];
                    path = ReviewSourceDrafts.FindCheckFile(checkFiles, output.Name);
                    if (path is null && check is not null)
                    {
                        if (!CategorySegment().IsMatch(check.Category) || !IdSegment().IsMatch(output.Name))
                            throw new IOException("A new check needs a single valid category and id segment.");
                        if (!string.IsNullOrWhiteSpace(instancePath))
                            path = Path.Combine(instancePath, check.Category, output.Name + ".md");
                    }
                    if (path is not null)
                    {
                        path = Path.GetFullPath(path);
                        var relative = Path.GetRelativePath(Path.GetFullPath(instancePath!), path);
                        if (relative == "." || Path.IsPathRooted(relative) || HasParentSegment(relative))
                            throw new IOException("The check is outside Review:InstanceChecksPath.");
                    }
                }
                else
                {
                    path = Path.GetFullPath(output.Name);
                    var configured = settings.RepoReviewerInstructions.Select(entry => entry.Path).Prepend(settings.ReviewerInstructionsPath);
                    if (!configured.Any(p => !string.IsNullOrWhiteSpace(p) && path == Path.GetFullPath(p.Trim())))
                        throw new IOException("The instruction path is not configured for reviewer instructions.");
                    if (settings.SourceDraftWritesFiles && !output.Unchanged && !Directory.Exists(Path.GetDirectoryName(path)))
                        throw new IOException("The instruction file's parent directory is missing.");
                }

                if (path is not null)
                {
                    EnsureUnlinked(path);
                    if (!paths.Add(path))
                        throw new IOException("Multiple declared outputs resolve to this file.");
                }

                var before = path is not null && File.Exists(path) ? File.ReadAllBytes(path) : null;
                if (check is not null && before is not null)
                {
                    var existing = ReviewCheckParser.Parse(OriginalText(before), key).Check;
                    if (existing is null || !string.Equals(existing.Id, output.Name, StringComparison.OrdinalIgnoreCase))
                        guards.Add($"The existing check for '{key}' could not be verified.");
                    else if (existing.RequiresHuman && !check.RequiresHuman)
                        guards.Add($"Output '{key}' lowers requiresHuman.");
                }

                files.Add(new LocalOutput(key, path, before, output.Text));
            }
            catch (Exception ex) when (PathFailure(ex))
            {
                guards.Add($"Output '{key}': {ex.Message}");
            }
        }

        if (settings.SourceDraftWritesFiles && files.Any(file => file.Path is not null && file.Text is not null && paths.Contains(TempPath(file.Path))))
            guards.Add("A declared output overlaps a staging path.");
        return files;
    }

    private static string? WriteDeclaredOutputs(IReadOnlyList<LocalOutput> outputs)
    {
        var staged = new List<string>();
        var replaced = new List<LocalOutput>();
        var errors = new List<string>();
        try
        {
            foreach (var file in outputs.Where(file => file.Text is not null))
            {
                var path = file.Path ?? throw new IOException($"Output '{file.Key}' has no write target.");
                EnsureUnlinked(path);
                Stage(path, Encoding.UTF8.GetBytes(file.Text!));
            }
            foreach (var file in outputs.Where(file => file.Text is not null))
            {
                var path = file.Path!;
                EnsureUnlinked(path);
                if (file.Before is null ? File.Exists(path) : !File.ReadAllBytes(path).AsSpan().SequenceEqual(file.Before))
                    throw new IOException($"Output '{file.Key}' changed before replacement.");
                Replace(path, file.Before is not null);
                replaced.Add(file);
            }
        }
        catch (Exception ex) when (PathFailure(ex))
        {
            errors.Add($"Writing source outputs failed: {ex.Message}");
            foreach (var file in Enumerable.Reverse(replaced))
            {
                var path = file.Path!;
                try
                {
                    EnsureUnlinked(path);
                    if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(file.Text!)))
                        throw new IOException("The file changed after replacement.");
                    if (file.Before is null)
                        File.Delete(path);
                    else
                    {
                        Stage(path, file.Before);
                        Replace(path, overwrite: true);
                    }
                }
                catch (Exception rollback) when (PathFailure(rollback))
                {
                    errors.Add($"Could not restore '{file.Key}': {rollback.Message}");
                }
            }
        }
        finally
        {
            foreach (var temp in staged)
            {
                try
                {
                    EnsureUnlinked(temp);
                    File.Delete(temp);
                }
                catch (Exception cleanup) when (PathFailure(cleanup))
                {
                    errors.Add($"Could not clear a source draft staging file: {cleanup.Message}");
                }
            }
        }

        return errors.Count == 0 ? null : string.Join(" ", errors);

        void Stage(string path, byte[] text)
        {
            var temp = TempPath(path);
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            staged.Add(temp);
            stream.Write(text);
        }

        void Replace(string path, bool overwrite)
        {
            var temp = TempPath(path);
            EnsureUnlinked(temp);
            File.Move(temp, path, overwrite);
            staged.Remove(temp);
        }
    }

    private static void EnsureUnlinked(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("A source draft output traverses a linked path.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // An absent leaf is a possible new output. Still check its ancestors.
            }
        }
    }

    private static bool PathFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static bool HasParentSegment(string path) => path.Split('/', '\\').Contains("..", StringComparer.Ordinal);

    private static string TempPath(string path) => path + ".antiphon-draft";

    private static string Key(ReviewSourceDraftOutputDto output) => output.Kind + ":" + output.Name;

    private static bool HasDuplicateFields(JsonElement value) =>
        value.EnumerateObject().GroupBy(field => field.Name, StringComparer.Ordinal).Any(group => group.Count() > 1);

    private static string? ReadString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static double? ReadConfidence(JsonElement value) =>
        value.TryGetProperty("confidence", out var score) && score.ValueKind == JsonValueKind.Number
            && score.TryGetDouble(out var number) && number is >= 0 and <= 1 ? number : null;

    private static int DiffLines(string? diff) => diff?.Split('\n').Count(line => line.Length != 0
        && line[0] is '+' or '-' && !line.StartsWith("+++", StringComparison.Ordinal) && !line.StartsWith("---", StringComparison.Ordinal)) ?? 0;

    private static ReviewSourceDraftDto Hold(ReviewSourceDraftDto draft, string reason) =>
        draft with { Gate = ReviewLayerReMerge.HumanGate, ApprovalRule = null, Reasons = [.. draft.Reasons ?? [], reason] };

    private static string CapDraft(string text) => text.Length <= ReviewSourceDrafts.MaxDraftChars
        ? text
        : text[..(ReviewSourceDrafts.MaxDraftChars - DraftTruncated.Length)] + DraftTruncated;

    private static string OriginalText(byte[]? bytes)
    {
        if (bytes is null)
            return "";
        using var reader = new StreamReader(new MemoryStream(bytes));
        return reader.ReadToEnd();
    }

    private static string Hash(IEnumerable<LocalOutput> files, bool proposed) => ReviewBundle.HashOf(
        files.ToDictionary(file => file.Key, file => (proposed ? file.Text : null) ?? OriginalText(file.Before), StringComparer.Ordinal));

    private static string Render(Envelope envelope)
    {
        var text = new StringBuilder();
        foreach (var output in envelope.Outputs)
        {
            text.Append("## ").AppendLine(Key(output)).AppendLine(output.Rationale);
            if (!output.Unchanged)
                text.AppendLine(output.Text);
            text.AppendLine();
        }
        text.AppendLine("## Unchanged");
        foreach (var output in envelope.Outputs.Where(o => o.Unchanged))
            text.Append("- ").AppendLine(Key(output));
        text.AppendLine().AppendLine("## Dropped");
        foreach (var note in envelope.Dropped)
            text.Append("- ").AppendLine(note);
        return text.ToString();
    }

    private sealed record Envelope(double? Confidence, List<ReviewSourceDraftOutputDto> Outputs, List<string> Dropped);

    private sealed record LocalOutput(string Key, string? Path, byte[]? Before, string? Text);
}
