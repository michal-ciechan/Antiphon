using System.Reflection;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Invariants;

internal static class RepositoryInvariantRosterAudit
{
    private const string RosterPath = "docs/superpowers/plans/2026-11-26-card-2082-candidate-roster.json";
    private const string Category = "RepositoryInvariant";

    /// <summary>
    /// CARD-2082 follow-up: the server-free repository invariants of Antiphon.Tests compile in this project. A roster
    /// owner recorded against Antiphon.Tests is found in either assembly; the namespace stays Antiphon.Tests.Invariants.
    /// </summary>
    internal const string InvariantProject = "Antiphon.Tests.Invariants";

    internal static IReadOnlyList<string> Check(string root, string project, IReadOnlyList<LiveLaneNode> cases)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, RosterPath)));
        var roster = document.RootElement;
        var statuses = roster.GetProperty("implementation").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        var obligations = from section in new[] { roster, roster.GetProperty("earlierMixed") }
                          from fixture in section.GetProperty("fixtures").EnumerateArray()
                          let assembly = fixture.GetProperty("assembly").GetString()
                          let type = fixture.GetProperty("type").GetString()
                          from method in fixture.GetProperty("methods").EnumerateArray()
                          let disposition = method[4].GetString()
                          where disposition is "MOVE" or "SPLIT"
                          select (Assembly: assembly, Name: assembly + "/" + type + "/" + method[0].GetString(), Disposition: disposition);
        var errors = new List<string>();
        var byOwner = cases.ToLookup(test => test.Project + "/" + test.Namespace + "."
            + NightlyCensus.BareClassIdentity(test.TypeOrClass) + "/" + test.Method, StringComparer.Ordinal);

        foreach (var (assembly, name, disposition) in obligations)
        {
            if (!statuses.Remove(name, out var entry))
            {
                errors.Add(name + ": missing application status");
                continue;
            }
            var checkCases = assembly == project;
            var original = byOwner[name];
            var (ordinaryProject, ordinaryOwner) = OrdinaryOwner(entry, assembly!, name[(name.IndexOf('/') + 1)..]);
            switch (entry.GetProperty("status").GetString())
            {
                case "applied":
                    var owner = assembly + "/" + entry.GetProperty("owner").GetString();
                    var observed = OwnerCases(assembly, entry.GetProperty("owner").GetString()).ToArray();
                    if (checkCases && (observed.Length == 0 || observed.Any(test => !Invariant(test))))
                        errors.Add($"{name}: no compiled invariant cases at {owner}");
                    var expected = entry.GetProperty("uids").EnumerateArray().Select(value => value.GetString()).Order(StringComparer.Ordinal);
                    if (checkCases && !expected.SequenceEqual(observed.Select(test => test.Uid).Order(StringComparer.Ordinal)))
                        errors.Add($"{name}: expanded {disposition} cases disagree with the roster");
                    if (disposition == "MOVE")
                    {
                        if (checkCases && original.Any(test => !Invariant(test)))
                            errors.Add(name + ": moved case still compiles in an ordinary owner");
                    }
                    else if (checkCases)
                    {
                        var retained = byOwner[ordinaryProject + "/" + ordinaryOwner];
                        if (!retained.Any() || retained.Any(Classified))
                            errors.Add(name + ": compiled SPLIT needs the extracted and retained cases");
                    }
                    break;
                case "deferred":
                    if (entry.GetProperty("phase").GetString()?.EndsWith("/" + assembly, StringComparison.Ordinal) != true
                        || string.IsNullOrWhiteSpace(entry.GetProperty("reason").GetString()))
                        errors.Add(name + ": deferred disposition needs a phase and reason");
                    var owners = entry.GetProperty("pendingOwners").EnumerateArray().Select(target => target.GetString()).ToArray();
                    if (owners.Length == 0 || owners.Any(string.IsNullOrWhiteSpace))
                        errors.Add(name + ": deferred disposition needs owner candidates");
                    var candidates = owners.Prepend(ordinaryOwner);
                    var bound = candidates.SelectMany(candidate => OwnersOfDeferredCase(ordinaryProject, candidate)).ToArray();
                    if (checkCases && bound.Length == 0)
                        errors.Add(name + ": no compiled ordinary owner for deferred disposition");
                    if (checkCases && bound.Any(test => Classified(test) || test.Namespace.EndsWith(".Invariants", StringComparison.Ordinal)))
                        errors.Add(name + ": deferred case is already compiled in the invariant lane");
                    break;
                case "retired":
                    if (!entry.TryGetProperty("reason", out var reason) || string.IsNullOrWhiteSpace(reason.GetString()))
                        errors.Add(name + ": retired disposition needs a reason");
                    if (checkCases && original.Any())
                        errors.Add(name + ": retired case still compiles");
                    break;
                case "reclassified":
                    // CARD-2082 follow-up: the extracted case left the invariant lane. It is an ordinary, path-scoped
                    // case of another test project (the Persistence migration and model checks), outside .Invariants.
                    var destination = entry.TryGetProperty("project", out var destinationValue) ? destinationValue.GetString() : null;
                    var destinationOwner = entry.TryGetProperty("owner", out var ownerValue) ? ownerValue.GetString() : null;
                    if (string.IsNullOrWhiteSpace(destination) || string.IsNullOrWhiteSpace(destinationOwner)
                        || !entry.TryGetProperty("reason", out var why) || string.IsNullOrWhiteSpace(why.GetString()))
                    {
                        errors.Add(name + ": reclassified disposition needs a project, an owner and a reason");
                        break;
                    }
                    var target = destination + "/" + destinationOwner;
                    var ordinary = byOwner[target].ToArray();
                    if (checkCases && (ordinary.Length == 0
                        || ordinary.Any(test => Classified(test) || test.Namespace.EndsWith(".Invariants", StringComparison.Ordinal))))
                        errors.Add($"{name}: no compiled ordinary cases at {target}");
                    if (checkCases && disposition == "MOVE" && original.Any())
                        errors.Add(name + ": moved case still compiles in its original owner");
                    if (checkCases && disposition == "SPLIT" && (!original.Any() || original.Any(Classified)))
                        errors.Add(name + ": compiled SPLIT needs the retained case");
                    break;
                default:
                    errors.Add(name + ": unknown application status");
                    break;
            }
        }
        errors.AddRange(statuses.Keys.Select(key => key + ": status has no MOVE or SPLIT obligation"));
        return errors;

        // An applied owner recorded against Antiphon.Tests may compile in the server-free invariant project.
        IEnumerable<LiveLaneNode> OwnerCases(string? assembly, string? owner) =>
            assembly == "Antiphon.Tests"
                ? byOwner[assembly + "/" + owner].Concat(byOwner[InvariantProject + "/" + owner])
                : byOwner[assembly + "/" + owner];

        IEnumerable<LiveLaneNode> OwnersOfDeferredCase(string? assembly, string? owner)
        {
            var original = byOwner[assembly + "/" + owner];
            // CARD-1729 moved the linked Checkpoints fixtures out of Antiphon.Tests without
            // renaming their types. The roster records the assembly at the original census pin. Group-110 round 16 moved
            // the real-git and real-build contract classes on to Antiphon.Tests.Checkpoints.Contracts, same namespace.
            return assembly == "Antiphon.Tests" && owner?.StartsWith(CheckpointCensusAssembly.Project + ".", StringComparison.Ordinal) == true
                ? original.Concat(byOwner[CheckpointCensusAssembly.Project + "/" + owner])
                    .Concat(byOwner[CheckpointCensusAssembly.ContractsProject + "/" + owner])
                : original;
        }
    }

    // The census key stays pinned when the ordinary fixture moves. Both discovery and reflection use its current owner.
    private static (string Project, string Owner) OrdinaryOwner(JsonElement entry, string project, string owner) => (
        entry.TryGetProperty("ordinaryProject", out var movedProject) ? movedProject.GetString()! : project,
        entry.TryGetProperty("ordinaryOwner", out var movedOwner) ? movedOwner.GetString()! : owner);

    private static bool Classified(LiveLaneNode test) => test.Categories.Contains(Category, StringComparer.Ordinal);

    private static bool Invariant(LiveLaneNode test) =>
        test.Namespace.EndsWith(".Invariants", StringComparison.Ordinal) && Classified(test);

    internal static IReadOnlyList<string> CheckSplitExecutionMetadata(string root, Assembly assembly)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, RosterPath)));
        var roster = document.RootElement;
        var statuses = roster.GetProperty("implementation");
        var project = assembly.GetName().Name!;
        var errors = new List<string>();
        foreach (var section in new[] { roster, roster.GetProperty("earlierMixed") })
        foreach (var fixture in section.GetProperty("fixtures").EnumerateArray())
        {
            if (fixture.GetProperty("assembly").GetString() != project)
                continue;
            var type = fixture.GetProperty("type").GetString()!;
            foreach (var method in fixture.GetProperty("methods").EnumerateArray().Where(method => method[4].GetString() == "SPLIT"))
            {
                var original = type + "/" + method[0].GetString();
                var disposition = statuses.GetProperty(project + "/" + original);
                if (disposition.GetProperty("status").GetString() != "applied")
                    continue;
                var extracted = disposition.GetProperty("owner").GetString()!;
                var (ordinaryProject, ordinaryOwner) = OrdinaryOwner(disposition, project, original);
                var ordinaryAssembly = ordinaryProject == CompiledCheckoutCases.CoreProject
                    ? System.Reflection.Assembly.LoadFrom(CompiledCheckoutCases.CorePath) : assembly;
                var before = ordinaryAssembly.GetName().Name == ordinaryProject ? Method(ordinaryAssembly, ordinaryOwner) : null;
                var after = Method(assembly, extracted);
                if (before is null || after is null)
                {
                    errors.Add($"{project}/{original} -> {extracted}: compiled SPLIT method missing");
                    continue;
                }
                var missing = ExecutionAttributes(before).Except(ExecutionAttributes(after), StringComparer.Ordinal).ToArray();
                if (missing.Length > 0)
                    errors.Add($"{project}/{original} -> {extracted}: missing {string.Join(", ", missing)}");
            }
        }
        return errors;
    }

    private static MethodInfo? Method(Assembly assembly, string owner)
    {
        var slash = owner.LastIndexOf('/');
        return assembly.GetType(owner[..slash])?
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .SingleOrDefault(method => method.Name == owner[(slash + 1)..]
                && method.CustomAttributes.Any(attribute => attribute.AttributeType.Name == "TestAttribute"));
    }

    private static IEnumerable<string> ExecutionAttributes(MethodInfo method)
    {
        var attributes = method.CustomAttributes.AsEnumerable();
        for (var type = method.DeclaringType; type is not null; type = type.BaseType)
            attributes = attributes.Concat(type.CustomAttributes);
        return attributes.Where(attribute => attribute.AttributeType.Name.Split('`')[0] switch
        {
            "ParallelLimiterAttribute" or "NotInParallelAttribute" or "TimeoutAttribute" or "RetryAttribute"
                or "DependsOnAttribute" or "RunOnAttribute" or "ParallelGroupAttribute" => true,
            "CategoryAttribute" => attribute.ConstructorArguments.Any(argument => argument.Value as string == "Slow"),
            _ => false,
        }).Select(attribute => attribute.ToString());
    }
}
