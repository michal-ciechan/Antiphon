using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Nightly;

/// <summary>
/// Class obligations shared by scheduling and admission. Older pins used a lexical census and an incomplete
/// catalog. Admission must still account for their missing names and carry unpaid groups through a restart.
/// </summary>
internal static class RcImpactSelectedClass
{
    // One refusal code; the text after it names the place that refused.
    private const string Refusal = "impact-selected-class: ";
    internal const string Declared = Refusal + "declared in the booked project, compiled into it or under no project";
    internal const string Outside = Refusal + "no child row with a reason keeps the declaring project out of the rc";
    internal const string Undiscovered = Refusal + "no suite of the declaring project discovered it";
    internal const string OwnerUndispatched = Refusal + "a group of a suite that discovered it was not dispatched";
    internal const string BookedUndispatched = Refusal + "a group of its booked suite that holds it was not dispatched";

    internal static HashSet<string> Required(RcImpactPlan plan, string project) =>
        plan.Entries.Where(e => e.Project.Length == 0 || Same(project, RcImpactSelection.ProjectDirectory(e.Project)))
            .Select(e => RcImpactSelection.SimpleName(e.Class)).ToHashSet(StringComparer.Ordinal);

    internal static bool Holds(HashSet<string> required, IEnumerable<string> classes) =>
        required.Count > 0 && classes.Any(c => required.Contains(RcImpactSelection.SimpleName(c)));

    // A project with a suite is governed by the profile (including manual suites such as Herdr).
    // A directly booked project with no suite still needs the same child disposition as an indirect owner.
    internal static IEnumerable<RcImpactClass> WithoutSuite(ExecutionPolicy policy, RcImpactPlan plan)
    {
        var projects = policy.Suites.Values.Select(s => RcImpactSelection.ProjectDirectory(s.Project))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return plan.Entries.Where(e => !projects.Contains(e.Project));
    }

    /// <summary>
    /// The other project directories that really declare the class; none when it exists only in text (a string or a comment).
    /// Refuses a declaration in the project itself, one compiled into it through a link, and one under no known project.
    /// </summary>
    internal static string[] Owners(IReadOnlyDictionary<string, string> inputs, string project, string name)
    {
        var projects = inputs.Keys.Where(p => p.EndsWith(".csproj", StringComparison.Ordinal)).ToArray();
        var owners = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, text) in inputs)
        {
            if (!path.EndsWith(".cs", StringComparison.Ordinal) || !text.Contains(name, StringComparison.Ordinal)) continue;
            if (!Declares(text, name, out var mayHoldTests)) continue;
            var owner = projects.Select(RcImpactSelection.ProjectDirectory)
                .Where(dir => path.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)).MaxBy(dir => dir.Length) ?? "";
            if (owner.Length == 0 || Same(owner, project)
                || mayHoldTests && projects.Any(p => Same(RcImpactSelection.ProjectDirectory(p), project) && Compiles(inputs[p], project, path)))
                throw new NightlyRefusal(Declared);
            owners.Add(owner);
        }
        return owners.ToArray();
    }

    /// <summary>
    /// The reason the pinned policy gives for keeping the project out of every suite (a projectDispositions row of role
    /// child). A project with no such row, another role or no reason refuses.
    /// </summary>
    internal static string OutsideReason(ExecutionPolicy policy, string project)
    {
        var rows = (policy.ProjectDispositions ?? []).Where(r => Same(RcImpactSelection.ProjectDirectory(r.Project), project)).ToArray();
        if (rows.Length != 1 || rows[0].Role != "child" || string.IsNullOrWhiteSpace(rows[0].Reason)) throw new NightlyRefusal(Outside);
        return rows[0].Reason;
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // A type declared at any depth. Code this parse leaves out (#if) counts as declared: its symbols are not known here.
    // A partial with no attributed method, attribute or base (a launch builder shared by a link) holds no test.
    private static bool Declares(string text, string name, out bool mayHoldTests)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetRoot();
        var types = root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.Identifier.ValueText == name).ToArray();
        var disabled = root.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.DisabledTextTrivia)
            && Regex.IsMatch(t.ToString(), @"\b(?:class|record|struct)\s+" + Regex.Escape(name) + @"\b", RegexOptions.CultureInvariant));
        mayHoldTests = disabled || types.Any(t => t.BaseList != null || t.AttributeLists.Count > 0
            || t.Members.OfType<MethodDeclarationSyntax>().Any(m => m.AttributeLists.Count > 0));
        return disabled || types.Length > 0;
    }

    // An explicit Compile item naming the file, by path, by wildcard or through a property.
    private static bool Compiles(string projectText, string project, string path)
    {
        foreach (var item in XDocument.Parse(projectText).Descendants().Where(e => e.Name.LocalName == "Compile"))
            foreach (var entry in ((string)item.Attribute("Include") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var include = entry.Replace('\\', '/');
                if (include.Contains("$(", StringComparison.Ordinal)) { if (include.EndsWith(path.Substring(path.LastIndexOf('/')), StringComparison.OrdinalIgnoreCase) || include.Contains('*')) return true; continue; }
                var parts = new List<string>(project.Split('/'));
                foreach (var part in include.Split('/'))
                    if (part == ".." && parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                    else if (part is not ("." or "")) parts.Add(part);
                var full = string.Join('/', parts);
                var star = full.IndexOf('*');
                if (star < 0 ? Same(full, path) : path.StartsWith(full.Substring(0, star), StringComparison.OrdinalIgnoreCase)) return true;
            }
        return false;
    }
}
