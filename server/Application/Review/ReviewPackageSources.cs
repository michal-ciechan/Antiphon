using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #232: a first-party package the change's projects resolve, mapped to its source: the repo, the tag its version maps to
/// and the commit that tag names (null when no tag matched, with <see cref="Problem"/> saying why). <see cref="Newer"/> are the
/// versions tagged after it (newest last) and <see cref="Commits"/> the commit subjects of <see cref="CommitRange"/>, so a reviewer
/// can see that a later version changed the behaviour. <see cref="Groups"/> are the reviewer groups it was offered to.
/// </summary>
public sealed record ResolvedPackageSource(
    string PackageId,
    string Version,
    string Repo,
    string Tag,
    string? Sha,
    string? Problem,
    IReadOnlyList<string> Projects,
    bool Bumped)
{
    public IReadOnlyList<string> Paths { get; init; } = [];
    public IReadOnlyList<PackageSourceRelease> Newer { get; init; } = [];
    public string? CommitRange { get; init; }
    public IReadOnlyList<string> Commits { get; init; } = [];
    public int CommitsOmitted { get; init; }
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>GitHub #253: the code host id the package repo was read on; null in packs recorded before #253 (or with no exact version).</summary>
    public string? Host { get; init; }

    /// <summary>The folder (relative to the reviewer's working directory) the source is checked out into.</summary>
    public string Folder => $"{ReviewPackageSources.FolderRoot}/{ReviewPackageSources.Safe(PackageId)}@{ReviewPackageSources.Safe(Version)}";
}

/// <summary>GitHub #232: a version tagged after the resolved one, and its release notes when the host has a release for it.</summary>
public sealed record PackageSourceRelease(string Version, string Tag, string? Notes);

/// <summary>
/// GitHub #232: a reviewer worktree is a checkout of the reviewed repository only, so a change that relies on what a first-party
/// package does cannot be checked: the reviewer infers it and the verifier drops the finding as speculation. With
/// <c>Review:Policy:PackageSources</c> configured, the projects the change touches are read at the head (lock file, else the
/// declared versions), each package whose id has a configured prefix maps to its repo and tag, and the reviewers whose checks
/// name it or whose pack references it get a read-only checkout and a pack section; the verifier gets the package units a
/// finding names.
/// </summary>
public static partial class ReviewPackageSources
{
    /// <summary>
    /// GitHub #253: the host and target a package repo is read through, given the repo and the host id its entry (or its resolved
    /// package) names, if any. The walk's binder is <see cref="CodeHostRouter.ResolveRelatedRepo"/>; it may throw
    /// <see cref="CodeHostException"/> for a host that is not configured. Absent, the reviewed repo's host reads it.
    /// </summary>
    public delegate CodeHostBinding PackageRepoBinder(string repo, string? hostId);

    /// <summary>The folder of the reviewer's working directory that holds the package checkouts.</summary>
    public const string FolderRoot = ".antiphon-packages";

    /// <summary>
    /// The most project folders read per change, the changed project files first (GitHub #245). The step only reads files, so the cap
    /// is wide; a folder counts once however many project files it holds.
    /// </summary>
    public const int MaxProjects = 16;

    /// <summary>The most packages mapped per change.</summary>
    public const int MaxPackages = 6;

    private const int MaxNewer = 5;
    private const int MaxCommits = 40;
    private const int MaxNotesChars = 800;
    private const int MaxScanFiles = 150;
    private const int MaxVerifyFiles = 3;
    private const int MaxVerifyChars = 8_000;

    /// <summary>The scorer name a finding's package units are recorded under (<c>contextSelections</c> on the verify output).</summary>
    public const string Scorer = "package-source";

    /// <summary>
    /// The mapped packages of the change at <paramref name="headSha"/>, with the base's versions to mark a bump. Failures to read a
    /// package repo are recorded on the package; nothing throws for them. Projects left out by <see cref="MaxProjects"/> are named in
    /// <paramref name="warnings"/>, so a package that is missing from the summary can be traced to the cap.
    /// </summary>
    public static async Task<IReadOnlyList<ResolvedPackageSource>> ResolveAsync(ICodeHost host, CodeHostTarget target, string headSha, string? baseSha,
        IReadOnlyList<CodeHostChangedFile> files, IReadOnlyList<ReviewPackageSource> sources, CancellationToken ct, ICollection<string>? warnings = null,
        PackageRepoBinder? repoHost = null)
    {
        var usable = sources.Where(s => !string.IsNullOrWhiteSpace(s.IdPrefix) && !string.IsNullOrWhiteSpace(s.Repo)).ToList();
        if (usable.Count == 0 || !host.Capabilities.CanReadFiles || files.Count == 0)
            return [];

        var headTree = await TreeAsync(host, target, headSha, ct);
        var selection = SelectProjects(files.Select(f => f.Path.Replace('\\', '/')).ToList(), headTree);
        var projects = selection.Read;
        if (selection.LeftOut.Count > 0)
            warnings?.Add($"Package sources: {selection.LeftOut.Count} more {(selection.LeftOut.Count == 1 ? "project was" : "projects were")} not read "
                + $"(cap of {MaxProjects} folders): " + string.Join(", ", selection.LeftOut.Take(5)) + (selection.LeftOut.Count > 5 ? ", ..." : ""));
        if (projects.Count == 0)
            return [];

        var head = await PackagesAsync(host, target, headSha, projects, headTree, ct);
        var mapped = head
            .Select(p => (p.Package, p.Project, Source: SourceFor(usable, p.Package.Id)))
            .Where(p => p.Source is not null)
            .GroupBy(p => (Id: p.Package.Id.ToLowerInvariant(), p.Package.Version))
            .Take(MaxPackages)
            .ToList();
        if (mapped.Count == 0)
            return [];

        var baseVersions = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(baseSha))
        {
            var baseTree = await TreeAsync(host, target, baseSha, ct);
            foreach (var (package, _) in await PackagesAsync(host, target, baseSha, projects, baseTree, ct))
            {
                if (!baseVersions.TryGetValue(package.Id, out var versions))
                    baseVersions[package.Id] = versions = new(StringComparer.OrdinalIgnoreCase);
                versions.Add(package.Version);
            }
        }

        var tags = new Dictionary<string, IReadOnlyList<CodeHostTag>?>(StringComparer.OrdinalIgnoreCase);
        var releases = new Dictionary<string, IReadOnlyList<CodeHostRelease>?>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<ResolvedPackageSource>();
        foreach (var group in mapped)
        {
            var first = group.First();
            var source = first.Source!;
            var id = first.Package.Id;
            var version = first.Package.Version;
            var repo = source.Repo.Trim();
            var bumped = !string.IsNullOrEmpty(baseSha) && !(baseVersions.TryGetValue(id, out var before) && before.Contains(version));
            var projectsUsing = group.Select(p => p.Project).Distinct(StringComparer.Ordinal).ToList();
            var tag = TagFor(source, id, version);
            var paths = source.Paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim().Trim('/')).ToList();
            if (Exact(version) is not { } exact)
            {
                resolved.Add(new ResolvedPackageSource(id, version, repo, tag, null,
                    $"the version is declared as {version}, a range with no resolved version (add a lock file)", projectsUsing, bumped) { Paths = paths });
                continue;
            }

            var (binding, bindProblem) = Bind(repoHost, host, target, repo, source.Host);
            if (binding is null)
            {
                resolved.Add(new ResolvedPackageSource(id, exact, repo, tag, null,
                    $"the tags of {repo} could not be read: {bindProblem}", projectsUsing, bumped) { Paths = paths });
                continue;
            }

            var (repoHostAdapter, repoTarget) = binding;
            var repoKey = $"{repoTarget.HostId}|{repo}";
            if (!tags.TryGetValue(repoKey, out var repoTags))
                tags[repoKey] = repoTags = await ReadAsync(() => repoHostAdapter.ListTagsAsync(repoTarget, ct));
            if (repoTags is null)
            {
                resolved.Add(new ResolvedPackageSource(id, exact, repo, tag, null,
                    $"the tags of {repo} could not be read on code host '{repoTarget.HostId}' with its credential", projectsUsing, bumped)
                    { Paths = paths, Host = repoTarget.HostId });
                continue;
            }

            var versions = TagVersions(repoTags, source, id);
            var match = repoTags.FirstOrDefault(t => string.Equals(t.Name, tag, StringComparison.Ordinal));
            var current = PackageVersion.Parse(exact);
            var newer = current is null ? [] : versions.Where(v => v.Version.CompareTo(current) > 0 && (current.Prerelease.Length > 0 || v.Version.Prerelease.Length == 0))
                .OrderBy(v => v.Version).ToList();
            string? problem = null;
            if (match is null)
            {
                var lower = current is null ? null : versions.Where(v => v.Version.CompareTo(current) < 0).OrderBy(v => v.Version).LastOrDefault();
                problem = $"{repo} has no tag {tag}" + (lower is null ? "" : $" (the nearest lower is {lower.Tag})")
                    + (versions.Count == 0 && repoTags.Count > 0 ? $"; its tags look like {string.Join(", ", repoTags.Take(3).Select(t => t.Name))}" : "");
            }

            var package = new ResolvedPackageSource(id, exact, repo, tag, match?.Sha, problem, projectsUsing, bumped) { Paths = paths, Host = repoTarget.HostId };
            if (newer.Count > 0)
            {
                var from = match?.Name ?? (current is null ? null : versions.Where(v => v.Version.CompareTo(current) < 0).OrderBy(v => v.Version).LastOrDefault()?.Tag);
                var to = newer[^1].Tag;
                if (!releases.TryGetValue(repoKey, out var repoReleases))
                    releases[repoKey] = repoReleases = await ReadAsync(() => repoHostAdapter.ListReleasesAsync(repoTarget, ct));
                var shown = newer.TakeLast(MaxNewer).Select(v => new PackageSourceRelease(v.Version.ToString(), v.Tag,
                    Notes(repoReleases?.FirstOrDefault(r => string.Equals(r.TagName, v.Tag, StringComparison.Ordinal))?.Body))).ToList();
                package = package with { Newer = shown };
                if (from is not null)
                {
                    var commits = await ReadAsync(() => repoHostAdapter.ListCommitsAsync(repoTarget, from, to, ct));
                    if (commits is { Count: > 0 })
                    {
                        var subjects = commits.Where(c => !c.IsMerge).Select(c => $"{c.Sha[..Math.Min(7, c.Sha.Length)]} {c.Subject}").ToList();
                        package = package with
                        {
                            CommitRange = $"{from}..{to}",
                            Commits = subjects.TakeLast(MaxCommits).ToList(),
                            CommitsOmitted = Math.Max(0, subjects.Count - MaxCommits),
                        };
                    }
                }
            }

            resolved.Add(package);
        }

        return resolved;
    }

    /// <summary>
    /// The groups each package is offered to: a group whose checks name the package (its id or the namespace its id starts with) or
    /// whose pack references it; every group when the change bumps the package.
    /// </summary>
    public static IReadOnlyList<ResolvedPackageSource> Offer(IReadOnlyList<ResolvedPackageSource> packages,
        IReadOnlyList<(string Group, string Pack, IReadOnlyList<ReviewCheck> Checks)> groups) =>
        packages.Select(p => p with
        {
            Groups = groups.Where(g => p.Bumped || Names(p, g.Pack) || g.Checks.Any(c => Names(p, CheckText(c)))).Select(g => g.Group).ToList(),
        }).ToList();

    /// <summary>The read-only checkouts the reviewers' working folders get: every offered package whose tag resolved.</summary>
    public static IReadOnlyList<ReviewPackageCheckout> Checkouts(IReadOnlyList<ResolvedPackageSource>? packages) =>
        packages?.Where(p => p.Sha is not null && p.Groups.Count > 0).Select(p => new ReviewPackageCheckout(p.Repo, p.Sha!, p.Folder)).ToList() ?? [];

    /// <summary>Whether <paramref name="text"/> names the package: its id, or the first two segments of its id as a namespace.</summary>
    public static bool Names(ResolvedPackageSource package, string text)
    {
        if (text.Contains(package.PackageId, StringComparison.OrdinalIgnoreCase))
            return true;
        var segments = package.PackageId.Split('.');
        return segments.Length > 2 && text.Contains(string.Join('.', segments.Take(2)) + ".", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The packs-step summary line: each package, its source and how many groups it was offered to; empty when none.</summary>
    public static string Notes(IReadOnlyList<ResolvedPackageSource> packages) =>
        packages.Count == 0 ? "" : "\nPackage sources: " + string.Join("; ", packages.Select(p => $"{p.PackageId} {p.Version} -> "
            + (p.Sha is null ? $"not checked out ({p.Problem})" : $"{p.Repo} {p.Tag}")
            + $", offered to {p.Groups.Count} {(p.Groups.Count == 1 ? "group" : "groups")}"
            + (p.Newer.Count > 0 ? $", newest {p.Newer[^1].Version}" : "")));

    /// <summary>The pack section for one group's packages; empty when none was offered to it.</summary>
    public static string Section(IReadOnlyList<ResolvedPackageSource>? packages, string group)
    {
        var offered = packages?.Where(p => p.Groups.Contains(group, StringComparer.Ordinal)).ToList() ?? [];
        return offered.Count == 0 ? "" : Render(offered,
            "This change relies on first-party packages whose source is readable (GitHub #232). A folder below is a read-only checkout of the "
            + "package's repository at the version this change resolves, not part of the pull request: read it to confirm what the package "
            + "does (and cite the file), and raise no finding on its own code. A folder missing from your working directory could not be "
            + "checked out; use the release notes and commits listed here.");
    }

    /// <summary>The verifier's view of every package that resolved, whatever group it was offered to; empty when none.</summary>
    public static string VerifySection(IReadOnlyList<ResolvedPackageSource>? packages) =>
        packages is not { Count: > 0 } ? "" : Render(packages,
            "First-party packages this change resolves, mapped to their source at that version (GitHub #232).");

    private static string Render(IReadOnlyList<ResolvedPackageSource> packages, string lead)
    {
        var text = new StringBuilder("\n## First-party package sources\n\n").Append(lead).Append("\n\n");
        foreach (var p in packages)
        {
            text.Append("- ").Append(p.PackageId).Append(' ').Append(p.Version);
            if (p.Bumped)
                text.Append(" (changed by this pull request)");
            text.Append(", used by ").Append(string.Join(", ", p.Projects)).Append(": ");
            text.Append(p.Sha is { } sha
                ? $"{p.Repo} at tag {p.Tag} ({sha[..Math.Min(7, sha.Length)]}), in `{p.Folder}/`"
                    + (p.Paths.Count == 0 ? "" : $" (the package source is under {string.Join(", ", p.Paths.Select(x => $"`{x}/`"))})")
                : $"source not checked out: {p.Problem}");
            text.Append('\n');
            if (p.Newer.Count > 0)
            {
                text.Append("  Newer versions: ").Append(string.Join(", ", p.Newer.Select(n => n.Version))).Append(" (newest last).\n");
                foreach (var release in p.Newer.Where(n => !string.IsNullOrWhiteSpace(n.Notes)))
                    text.Append("  Release notes ").Append(release.Version).Append(": ").Append(release.Notes).Append('\n');
            }

            if (p.CommitRange is not null)
            {
                text.Append("  Commits ").Append(p.CommitRange).Append(p.CommitsOmitted > 0 ? $" (the newest {p.Commits.Count} of {p.Commits.Count + p.CommitsOmitted})" : "")
                    .Append(":\n");
                foreach (var commit in p.Commits)
                    text.Append("  - ").Append(commit).Append('\n');
            }
        }

        return text.Append('\n').ToString();
    }

    /// <summary>
    /// The verify context of each finding that names a resolved package: the package's units (at its tag) that hold the code
    /// identifiers the finding names, from the files that hold most of them.
    /// </summary>
    internal static async Task<IReadOnlyList<ReviewUnitContext>> VerifyContextsAsync(ICodeHost host, CodeHostTarget target,
        IReadOnlyList<ResolvedPackageSource>? packages, IReadOnlyList<Execution.FindingCandidate> candidates,
        IEnumerable<IReviewUnitSplitter> splitters, CancellationToken ct, PackageRepoBinder? repoHost = null)
    {
        var readable = packages?.Where(p => p.Sha is not null).ToList() ?? [];
        if (readable.Count == 0 || candidates.Count == 0)
            return [];
        var splitterList = splitters.ToList();
        var trees = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
        var texts = new Dictionary<(string Sha, string Path), string?>();
        var contexts = new List<ReviewUnitContext>();
        foreach (var finding in candidates)
        {
            var said = $"{finding.Title}\n{finding.Body}\n{finding.Anchor}";
            var named = readable.Where(p => Names(p, said)).ToList();
            // A segment of the package's own name (AspNetCore in Acme.Identity.AspNetCore) says which package, not what it does.
            var words = CodeWords(said).Where(w => !named.Any(p => p.PackageId.Split('.').Contains(w, StringComparer.OrdinalIgnoreCase)))
                .ToHashSet(StringComparer.Ordinal);
            if (named.Count == 0 || words.Count == 0)
                continue;

            var text = new StringBuilder();
            var selected = new List<ReviewSelectedUnit>();
            foreach (var package in named)
            {
                // GitHub #253: read on the host the package was resolved on, not the reviewed repo's (a local eval case's host reads no other repo).
                if (Bind(repoHost, host, target, package.Repo, package.Host).Binding is not (var repoHostAdapter, var repoTarget)
                    || !repoHostAdapter.Capabilities.CanReadFiles)
                    continue;
                if (!trees.TryGetValue(package.Sha!, out var tree))
                    trees[package.Sha!] = tree = await ReadAsync(() => repoHostAdapter.ListFilesAsync(repoTarget, package.Sha!, "", ct));
                var candidatesFiles = (tree ?? []).Where(path => ReviewRelatedFiles.IsSource(path) && !ReviewRelatedFiles.IsTest(path)
                        && (package.Paths.Count == 0 || package.Paths.Any(root => path.StartsWith(root + "/", StringComparison.Ordinal))))
                    .OrderByDescending(path => words.Count(w => Path.GetFileNameWithoutExtension(path).Contains(w, StringComparison.OrdinalIgnoreCase)))
                    .ThenBy(path => path, StringComparer.Ordinal)
                    .Take(MaxScanFiles)
                    .ToList();
                var hits = new List<(string Path, string Source, int Hits)>();
                foreach (var path in candidatesFiles)
                {
                    if (!texts.TryGetValue((package.Sha!, path), out var source))
                        texts[(package.Sha!, path)] = source = await ReadAsync(() => repoHostAdapter.ReadFileAsync(repoTarget, package.Sha!, path, ct));
                    if (string.IsNullOrEmpty(source) || source.Contains('\0'))
                        continue;
                    var count = words.Count(w => source.Contains(w, StringComparison.Ordinal));
                    if (count > 0)
                        hits.Add((path, source, count));
                }

                foreach (var (path, source, _) in hits.OrderByDescending(h => h.Hits).ThenBy(h => h.Path, StringComparer.Ordinal).Take(MaxVerifyFiles))
                {
                    var label = $"{package.Repo}@{package.Tag}/{path}";
                    var units = ReviewVerifyUnits.Split(label, source, 4_000, splitterList.FirstOrDefault(s => s.Supports(path))?.Split(path, source, 4_000, ct) ?? [], ct)
                        .Select(u => (Unit: u, Hits: words.Count(u.Identifiers.Contains)))
                        .Where(u => u.Hits > 0)
                        .OrderByDescending(u => u.Hits)
                        .ToList();
                    foreach (var (unit, score) in units)
                    {
                        if (text.Length == 0)
                        {
                            text.Append("Source of first-party packages this finding names, at the version the reviewed head resolves (read-only, not part of the change). ")
                                .Append("Code here is evidence of what the package does.\n");
                        }

                        var block = unit.Header + unit.Source[unit.Start..unit.End];
                        if (text.Length + block.Length + 1 > MaxVerifyChars)
                            break;
                        text.Append('\n').Append(block);
                        selected.Add(new(unit.Id, unit.Kind, unit.Name, label, unit.StartLine, unit.EndLine, unit.Tokens, score, false));
                    }
                }
            }

            if (selected.Count > 0)
                contexts.Add(new ReviewUnitContext(text.ToString(), new ReviewFindingContext(finding.Cid, Scorer, selected)));
        }

        return contexts;
    }

    /// <summary>The tag a version maps to: <c>{version}</c> and <c>{id}</c> in the source's pattern.</summary>
    public static string TagFor(ReviewPackageSource source, string id, string version) =>
        (string.IsNullOrWhiteSpace(source.TagPattern) ? "v{version}" : source.TagPattern.Trim())
            .Replace("{version}", Exact(version) ?? version, StringComparison.Ordinal).Replace("{id}", id, StringComparison.Ordinal);

    /// <summary>The source whose prefix is the longest that <paramref name="id"/> starts with; null when none.</summary>
    public static ReviewPackageSource? SourceFor(IReadOnlyList<ReviewPackageSource> sources, string id) =>
        sources.Where(s => id.StartsWith(s.IdPrefix.Trim(), StringComparison.OrdinalIgnoreCase)).MaxBy(s => s.IdPrefix.Trim().Length);

    /// <summary>An exact version (<c>1.5.3</c>, <c>[1.5.3]</c>); null for a range or a floating version.</summary>
    public static string? Exact(string version)
    {
        var text = version.Trim();
        if (text.Length > 2 && text[0] == '[' && text[^1] == ']' && !text.Contains(','))
            text = text[1..^1].Trim();
        return PackageVersion.Parse(text) is null ? null : text;
    }

    /// <summary>
    /// The changed files' nearest projects (a NuGet project file, else an npm <c>package.json</c>), nearest first, and the ones the cap
    /// left out. GitHub #245: every changed project file is listed first and on its own, so a sibling in the same folder (a stray
    /// backup copy, a second project) cannot crowd it out of the cap. Then a changed lock file or <c>package.json</c>, then each changed
    /// file's nearest project folder, add that folder's project files. A folder is counted once against <see cref="MaxProjects"/>: one
    /// already listed through its changed project file adds no siblings.
    /// </summary>
    internal static (IReadOnlyList<string> Read, IReadOnlyList<string> LeftOut) SelectProjects(IReadOnlyList<string> changed, IReadOnlyList<string>? tree)
    {
        var folders = new List<string>();
        var byFolder = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var known = (tree ?? []).Concat(changed).Where(IsProject).Distinct(StringComparer.Ordinal).GroupBy(Dir, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);

        // A folder's project files stand for it (their lock file is read with them); a lock file alone, then package.json, otherwise.
        IEnumerable<string> Representatives(string dir)
        {
            var found = known[dir];
            var projectFiles = found.Where(IsProjectFile).ToList();
            if (projectFiles.Count > 0)
                return projectFiles;
            var locks = found.Where(p => Name(p).Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)).ToList();
            return locks.Count > 0 ? locks : found;
        }

        void AddFolder(string dir, IEnumerable<string> paths)
        {
            if (byFolder.ContainsKey(dir))
                return;
            byFolder[dir] = paths.ToList();
            folders.Add(dir);
        }

        foreach (var path in changed.Where(IsProjectFile))
        {
            var dir = Dir(path);
            if (!byFolder.TryGetValue(dir, out var listed))
            {
                byFolder[dir] = listed = [];
                folders.Add(dir);
            }

            if (!listed.Contains(path, StringComparer.Ordinal))
                listed.Add(path);
        }

        foreach (var path in changed.Where(p => IsProject(p) && !IsProjectFile(p)))
            AddFolder(Dir(path), Representatives(Dir(path)));
        foreach (var path in changed)
        {
            for (var dir = Dir(path); ; dir = Dir(dir))
            {
                if (known.ContainsKey(dir))
                {
                    AddFolder(dir, Representatives(dir));
                    break;
                }

                if (dir.Length == 0)
                    break;
            }
        }

        return (folders.Take(MaxProjects).SelectMany(d => byFolder[d]).ToList(), folders.Skip(MaxProjects).SelectMany(d => byFolder[d]).ToList());
    }

    private static async Task<IReadOnlyList<(ResolvedPackage Package, string Project)>> PackagesAsync(ICodeHost host, CodeHostTarget target, string sha,
        IReadOnlyList<string> projects, IReadOnlyList<string>? tree, CancellationToken ct)
    {
        var found = new List<(ResolvedPackage, string)>();
        foreach (var project in projects)
        {
            try
            {
                var dir = Dir(project);
                if (Name(project).Equals("package.json", StringComparison.OrdinalIgnoreCase))
                {
                    var npmLock = await TryReadAsync(host, target, sha, Join(dir, "package-lock.json"), tree, ct);
                    var graph = npmLock is not null ? ReviewDependencyGraph.ParsePackageLock(npmLock, project)
                        : await TryReadAsync(host, target, sha, project, tree, ct) is { } manifest ? ReviewDependencyGraph.ParsePackageJson(manifest, project) : null;
                    found.AddRange((graph?.Packages ?? []).Select(p => (p, project)));
                    continue;
                }

                var lockPath = Name(project).Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase) ? project : Join(dir, "packages.lock.json");
                if (await TryReadAsync(host, target, sha, lockPath, tree, ct) is { } lockText)
                {
                    found.AddRange(ReviewDependencyGraph.ParseNuGetLock(lockText, project).SelectMany(g => g.Packages)
                        .DistinctBy(p => (p.Id.ToLowerInvariant(), p.Version)).Select(p => (p, project)));
                    continue;
                }

                if (!IsProjectFile(project) || await TryReadAsync(host, target, sha, project, tree, ct) is not { } projectText)
                    continue;
                string? central = null;
                for (var up = dir; ; up = Dir(up))
                {
                    var props = Join(up, "Directory.Packages.props");
                    if (await TryReadAsync(host, target, sha, props, tree, ct) is { } text)
                    {
                        central = text;
                        break;
                    }

                    if (up.Length == 0)
                        break;
                }

                found.AddRange(ReviewDependencyGraph.ParseProjectReferences(projectText, central, project).Packages.Select(p => (p, project)));
            }
            catch (Exception ex) when (ex is JsonException or System.Xml.XmlException)
            {
                // A project that cannot be read or parsed maps no packages; the rest still do.
            }
        }

        return found;
    }

    /// <summary>
    /// GitHub #253: the binding a package repo is read through, or null and why. Without a binder, the reviewed repo's host and
    /// credential, as before #253.
    /// </summary>
    private static (CodeHostBinding? Binding, string? Problem) Bind(PackageRepoBinder? binder, ICodeHost host, CodeHostTarget target, string repo,
        string? hostId)
    {
        if (binder is null)
            return (new CodeHostBinding(host, target with { Repo = repo, PrNumber = null, HeadRef = null, BaseRef = null, LocalPath = null, Repository = null }), null);
        try
        {
            return (binder(repo, hostId), null);
        }
        catch (CodeHostException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>A file's text, or null when the tree (when listed) does not hold it or the host cannot read it.</summary>
    private static async Task<string?> TryReadAsync(ICodeHost host, CodeHostTarget target, string sha, string path, IReadOnlyList<string>? tree,
        CancellationToken ct) =>
        tree is not null && !tree.Contains(path, StringComparer.Ordinal) ? null : await ReadAsync(() => host.ReadFileAsync(target, sha, path, ct));

    private static async Task<IReadOnlyList<string>?> TreeAsync(ICodeHost host, CodeHostTarget target, string sha, CancellationToken ct) =>
        await ReadAsync(() => host.ListFilesAsync(target, sha, "", ct));

    private static async Task<T?> ReadAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    private sealed record TagVersion(string Tag, string Sha, PackageVersion Version);

    private static List<TagVersion> TagVersions(IReadOnlyList<CodeHostTag> tags, ReviewPackageSource source, string id)
    {
        var pattern = string.IsNullOrWhiteSpace(source.TagPattern) ? "v{version}" : source.TagPattern.Trim();
        var regex = new Regex("^" + Regex.Escape(pattern).Replace(@"\{version}", "(?<version>[0-9][0-9A-Za-z.+-]*)", StringComparison.Ordinal)
            .Replace(@"\{id}", Regex.Escape(id), StringComparison.Ordinal) + "$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        var strict = tags.Select(t => (t, Match: regex.Match(t.Name))).Where(x => x.Match.Success)
            .Select(x => (x.t.Name, x.t.Sha, Version: PackageVersion.Parse(x.Match.Groups["version"].Value)))
            .Where(x => x.Version is not null).Select(x => new TagVersion(x.Name, x.Sha, x.Version!)).ToList();
        if (strict.Count > 0)
            return strict;
        // No tag fits the pattern: read a version out of any tag, so newer versions and their notes are still listed.
        return tags.Select(t => (t, Match: LooseVersion().Match(t.Name))).Where(x => x.Match.Success)
            .Select(x => (x.t.Name, x.t.Sha, Version: PackageVersion.Parse(x.Match.Value)))
            .Where(x => x.Version is not null).Select(x => new TagVersion(x.Name, x.Sha, x.Version!)).ToList();
    }

    private static string? Notes(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        var flat = Whitespace().Replace(body.Trim(), " ");
        return flat.Length <= MaxNotesChars ? flat : flat[..MaxNotesChars] + " [truncated]";
    }

    private static string CheckText(ReviewCheck check) =>
        check.Id + "\n" + check.Title + "\n" + string.Join("\n", check.Sections.Select(s => s.Body));

    /// <summary>Identifiers in prose that look like code: a capital after the first letter (<c>OnTokenValidated</c>, <c>userInfo</c>).</summary>
    internal static IReadOnlySet<string> CodeWords(string text) =>
        ReviewVerifyUnits.Words(text).Where(w => w.Length >= 4 && w.Skip(1).Any(char.IsUpper) && w.Any(char.IsLower)).ToHashSet(StringComparer.Ordinal);

    internal static string Safe(string text) => new(text.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+' ? c : '_').ToArray());

    private static bool IsProject(string path) =>
        IsProjectFile(path) || Name(path).Equals("package.json", StringComparison.OrdinalIgnoreCase)
        || Name(path).Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsProjectFile(string path) =>
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    private static string Dir(string path) => path.LastIndexOf('/') is var slash and >= 0 ? path[..slash] : "";

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Join(string dir, string name) => dir.Length == 0 ? name : dir + "/" + name;

    [GeneratedRegex(@"[0-9]+(\.[0-9]+)+(-[0-9A-Za-z.-]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex LooseVersion();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}

/// <summary>GitHub #232: a semantic version (numeric parts, then an optional pre-release), compared as NuGet and npm do.</summary>
public sealed record PackageVersion(IReadOnlyList<int> Parts, string Prerelease) : IComparable<PackageVersion>
{
    public static PackageVersion? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var value = text.Trim();
        var plus = value.IndexOf('+');
        if (plus >= 0)
            value = value[..plus];
        var dash = value.IndexOf('-');
        var core = dash >= 0 ? value[..dash] : value;
        var pre = dash >= 0 ? value[(dash + 1)..] : "";
        var parts = new List<int>();
        foreach (var part in core.Split('.'))
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
                return null;
            parts.Add(number);
        }

        return parts.Count is 0 or > 4 ? null : new PackageVersion(parts, pre);
    }

    public int CompareTo(PackageVersion? other)
    {
        if (other is null)
            return 1;
        for (var i = 0; i < Math.Max(Parts.Count, other.Parts.Count); i++)
        {
            var compared = (i < Parts.Count ? Parts[i] : 0).CompareTo(i < other.Parts.Count ? other.Parts[i] : 0);
            if (compared != 0)
                return compared;
        }

        // A release sorts after its pre-releases.
        if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
            return (Prerelease.Length == 0 ? 1 : 0) - (other.Prerelease.Length == 0 ? 1 : 0);
        var mine = Prerelease.Split('.');
        var theirs = other.Prerelease.Split('.');
        for (var i = 0; i < Math.Min(mine.Length, theirs.Length); i++)
        {
            var bothNumbers = int.TryParse(mine[i], out var a) & int.TryParse(theirs[i], out var b);
            var compared = bothNumbers ? a.CompareTo(b) : string.Compare(mine[i], theirs[i], StringComparison.OrdinalIgnoreCase);
            if (compared != 0)
                return compared;
        }

        return mine.Length.CompareTo(theirs.Length);
    }

    public override string ToString() => string.Join('.', Parts) + (Prerelease.Length == 0 ? "" : "-" + Prerelease);
}
