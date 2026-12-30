using System.Collections.Concurrent;
using Microsoft.Build.Evaluation;

namespace Antiphon.LandGraphAudit;

/// <summary>D-6(b): compare evaluated properties, every item type and duplicate imports.</summary>
internal sealed class EvaluationSnapshot(string repo, string sourceRepo)
{
    private readonly ConcurrentDictionary<string, string[]> _projects = new(StringComparer.Ordinal);
    private readonly (string Full, string WithoutRoot)[] _roots = new[] { repo, sourceRepo }.Distinct()
        .OrderByDescending(path => path.Length).Select(path => (path, path[Path.GetPathRoot(path)!.Length..])).ToArray();

    // The unnormalised FullPath behind each item row, so a comparison can ask what the file is.
    private readonly ConcurrentDictionary<string, string> _itemPaths = new(StringComparer.Ordinal);

    private string Normalize(string value)
    {
        // Repository relocation is the only normalization. Do not discard arbitrary properties,
        // item types, environment properties, or values changed by documentation.
        foreach (var (root, withoutRoot) in _roots)
        {
            value = value.Replace(root, "{repo}", StringComparison.Ordinal);
            value = value.Replace(withoutRoot, "{repo-no-root}", StringComparison.Ordinal);
        }
        return value;
    }

    public void Add(Project project, Dictionary<string, string> globals, (ProjectItem Item, string Path)[] items)
    {
        var key = Normalize(project.FullPath + "\0" + string.Join('\0', globals.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => p.Key + "=" + p.Value)));
        var itemRows = new string[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var (item, path) = items[i];
            var row = "item\0" + item.ItemType + "\0" + Normalize(path);
            itemRows[i] = row;
            if (repo == sourceRepo) _itemPaths.TryAdd(row, path);
        }
        var rows = project.AllEvaluatedProperties.Select(p => "property\0" + p.Name + "\0" + Normalize(p.EvaluatedValue))
            .Concat(itemRows)
            .Concat(project.ImportsIncludingDuplicates.Select(i => "import\0" + Normalize(i.ImportedProject.FullPath)))
            .Order(StringComparer.Ordinal).ToArray();
        if (!_projects.TryAdd(key, rows))
            throw new InvalidOperationException("duplicate normalized project evaluation: " + project.FullPath);
    }

    /// <param name="ignoredFile">
    /// The canary's <see cref="CanaryRepository.IsIgnoredRepositoryFile"/>. The only tolerated row is
    /// an item row of this (repository) pass that the canary pass lacks entirely and whose FullPath is
    /// a git-ignored repository file: such a file is present only because a local run left it in a
    /// default glob, and the clean canary holds none. Every other row is compared: properties,
    /// imports, multiplicity, rows of copied or changed files, rows the canary pass adds, and rows
    /// gated on an ignored file (the canary pass evaluates the clean state for those).
    /// </param>
    public string? Difference(EvaluationSnapshot other, Func<string, bool> ignoredFile)
    {
        var keys = _projects.Keys.Order(StringComparer.Ordinal);
        if (!keys.SequenceEqual(other._projects.Keys.Order(StringComparer.Ordinal))) return "evaluated project/global-property closure changed";
        foreach (var project in keys)
        {
            var all = _projects[project];
            var theirs = other._projects[project];
            if (all.SequenceEqual(theirs)) continue;
            var present = theirs.ToHashSet(StringComparer.Ordinal);
            var rows = all.Where(row => present.Contains(row)
                || !(_itemPaths.TryGetValue(row, out var path) && ignoredFile(path))).ToArray();
            if (rows.SequenceEqual(theirs)) continue;
            var changed = rows.Except(theirs).Concat(theirs.Except(rows)).FirstOrDefault();
            var label = changed is null ? "multiplicity" : string.Join(' ', changed.Split('\0').Take(2));
            return $"{project.Split('\0')[0]} {label} changed";
        }
        return null;
    }
}
