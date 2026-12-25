using System.Reflection;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The spawn lanes a type or method carries, read from its attributes. ProcessSpawnLimitTests applies the census to
/// Antiphon.Tests and to types emitted in memory; Antiphon.Tests.AssemblyCensus applies it to the compiled Checkpoints
/// assemblies.
/// </summary>
internal static class CheckpointLaneCensus
{
    internal const string CheckpointsNamespace = "Antiphon.Tests.Checkpoints";

    internal static bool IsSharedCheckoutChild(Type type) =>
        Attribute.GetCustomAttribute(type, typeof(SharedCheckoutChildAttribute), inherit: false) is not null;

    /// <summary>
    /// The Checkpoints limiter census over <paramref name="types"/>, from attributes alone; one line per miss.
    /// A limited class in <see cref="CheckpointsNamespace"/>, a sub-namespace, or a nested class of either
    /// carries CheckpointToolSpawnLimit unless it carries [SharedCheckoutChild], which requires ProcessSpawnLimit.
    /// The marker is refused outside that namespace. A class that lost both attributes is caught by the
    /// source walk, not by this attribute pass.
    /// </summary>
    internal static List<string> CheckpointLimiterMisses(IEnumerable<Type> types, out int limited)
    {
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var misses = new List<string>();
        limited = 0;
        foreach (var type in types)
        {
            var shared = IsSharedCheckoutChild(type);
            if (!IsCheckpointsCensusType(type))
            {
                if (shared)
                    misses.Add(type.FullName + " carries [SharedCheckoutChild] outside " + CheckpointsNamespace
                        + " (including its sub-namespaces and nested classes); remove it, the marker only selects the strict lane there");
                continue;
            }

            var strict = HasSpawnLimiter(type, typeof(ProcessSpawnLimit));
            var tool = HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit));
            var git = HasSpawnLimiter(type, typeof(CheckpointGitSpawnLimit));
            if (strict || tool || git)
                limited++;
            if (git && (strict || tool))
                misses.Add(type.FullName + " carries [ParallelLimiter<CheckpointGitSpawnLimit>] beside "
                    + (strict ? "ProcessSpawnLimit" : "CheckpointToolSpawnLimit") + "; a class is on one lane");
            if (git && shared)
                misses.Add(type.FullName + " carries [SharedCheckoutChild] and must not be on the checkpoint git lane; keep [ParallelLimiter<ProcessSpawnLimit>]");
            if (shared)
            {
                if (!strict)
                    misses.Add(type.FullName + " carries [SharedCheckoutChild] and must keep [ParallelLimiter<ProcessSpawnLimit>]");
                if (tool)
                    misses.Add(type.FullName + " carries [SharedCheckoutChild] and must not carry [ParallelLimiter<CheckpointToolSpawnLimit>]"
                        + "; remove the marker if its children run in a fixture-owned root");
            }
            else if (strict)
            {
                misses.Add(type.FullName + " carries [ParallelLimiter<ProcessSpawnLimit>] without [SharedCheckoutChild]: add [SharedCheckoutChild]"
                    + " if it starts a child with the shared checkout as its working directory, else use"
                    + " [ParallelLimiter<CheckpointToolSpawnLimit>] instead");
            }

            foreach (var method in type.GetMethods(declared))
            {
                var methodStrict = HasSpawnLimiter(method, typeof(ProcessSpawnLimit));
                var methodTool = HasSpawnLimiter(method, typeof(CheckpointToolSpawnLimit));
                if (HasSpawnLimiter(method, typeof(CheckpointGitSpawnLimit)) && (git || methodStrict || methodTool || strict || tool || shared))
                    misses.Add(type.FullName + "." + method.Name + " carries [ParallelLimiter<CheckpointGitSpawnLimit>] with another lane"
                        + " or on a git-lane or [SharedCheckoutChild] class; a method takes the git lane only alone on an otherwise unlimited class");
                if (!methodStrict && !methodTool)
                    continue;
                limited++;
                if (shared)
                {
                    if (!methodStrict || methodTool)
                        misses.Add(type.FullName + "." + method.Name + " is in a [SharedCheckoutChild] class and must keep only [ParallelLimiter<ProcessSpawnLimit>]");
                }
                else if (!methodTool || methodStrict)
                {
                    misses.Add(type.FullName + "." + method.Name + " must carry only [ParallelLimiter<CheckpointToolSpawnLimit>]");
                }
            }
        }

        return misses;
    }

    internal static List<string> ClassLanes(Type type)
    {
        var lanes = new List<string>();
        if (HasSpawnLimiter(type, typeof(ProcessSpawnLimit))) lanes.Add(nameof(ProcessSpawnLimit));
        if (HasSpawnLimiter(type, typeof(GitProcessSpawnLimit))) lanes.Add(nameof(GitProcessSpawnLimit));
        if (HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit))) lanes.Add(nameof(CheckpointToolSpawnLimit));
        if (HasSpawnLimiter(type, typeof(CheckpointGitSpawnLimit))) lanes.Add(nameof(CheckpointGitSpawnLimit));
        if (HasSpawnLimiter(type, typeof(ScriptModelSpawnLimit))) lanes.Add(nameof(ScriptModelSpawnLimit));
        if (HasSpawnLimiter(type, typeof(RepositoryReaderSpawnLimit))) lanes.Add(nameof(RepositoryReaderSpawnLimit));
        return lanes;
    }

    internal static List<string> MethodLanes(MethodInfo method)
    {
        var lanes = new List<string>();
        if (HasSpawnLimiter(method, typeof(ProcessSpawnLimit))) lanes.Add(nameof(ProcessSpawnLimit));
        if (HasSpawnLimiter(method, typeof(GitProcessSpawnLimit))) lanes.Add(nameof(GitProcessSpawnLimit));
        if (HasSpawnLimiter(method, typeof(CheckpointToolSpawnLimit))) lanes.Add(nameof(CheckpointToolSpawnLimit));
        if (HasSpawnLimiter(method, typeof(CheckpointGitSpawnLimit))) lanes.Add(nameof(CheckpointGitSpawnLimit));
        if (HasSpawnLimiter(method, typeof(ScriptModelSpawnLimit))) lanes.Add(nameof(ScriptModelSpawnLimit));
        if (HasSpawnLimiter(method, typeof(RepositoryReaderSpawnLimit))) lanes.Add(nameof(RepositoryReaderSpawnLimit));
        return lanes;
    }

    internal static bool HasSpawnLimiter(MemberInfo member, Type limit) =>
        Attribute.IsDefined(member, typeof(ParallelLimiterAttribute<>).MakeGenericType(
            member.Module.Assembly.GetType(limit.FullName!) ?? limit));

    internal static bool IsCheckpointsCensusType(Type type)
    {
        var ns = type.Namespace;
        return ns == CheckpointsNamespace
            || (ns is not null && ns.StartsWith(CheckpointsNamespace + ".", StringComparison.Ordinal));
    }

    internal static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(type => type is not null).Select(type => type!); }
    }
}
