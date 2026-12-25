using System.Reflection;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The operator commands reach this machine (processes, ports, the Task Scheduler, Docker, git, HTTP) through a few production
/// types and factories of Antiphon.Nightly. A test drives a command over fakes, so a test class that names one of those doors is
/// an exception that its project lists with a reason. The rule reads compiled bodies; it does not see a door that a command
/// opens by itself when a test leaves a seam out.
/// </summary>
internal static class HostReachRules
{
    private const string Commands = "Antiphon.Nightly";

    // The other production platforms end in Os (AppHostOs, DevStackOs, RunnerRestartOs, QualificationOs, OperatorToolOs, ...).
    private static readonly HashSet<string> DoorTypes = new(StringComparer.Ordinal)
    {
        "AppHostHttp", "AppHostTasks", "BuildSlotPlatform", "CustodyLauncher", "LiveLanePlainLauncher", "NightlyHostProbe", "NightlyNativeGit",
        "NightlyProcessTable", "OwnedLauncher", "RunnerProcesses", "ScheduledTaskRegistry", "WatchedLauncher",
    };

    private static readonly HashSet<string> Factories = new(StringComparer.Ordinal) { "CancellableHttpTransport", "HttpTransport", "Production" };

    // The production value of a seam, where it is a method of the command's own class, and the host whose omitted parts are real.
    private static readonly HashSet<string> DoorMethods = new(StringComparer.Ordinal)
    {
        "AmServiceDeploy.Http", "DaemonSupervisor.StartService", "HostLoad.Transport", "NightlyHost.Create", "PgQps.Psql",
        "PhoneHomeRunnerStart.RunProcess", "StatusSnapshot.ReadGit", "ToolchainFloor.VersionText",
    };

    /// <summary>"TestClass: Door" for each top-level type of the assembly whose code, nested types included, names a door.</summary>
    internal static SortedSet<string> Doors(Assembly assembly)
    {
        const BindingFlags declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(declared).Cast<MethodBase>().Concat(type.GetConstructors(declared)))
            {
                if (method.GetMethodBody() is not { } body)
                    continue;
                foreach (var member in ScriptModelLaneRules.ReferencedMembers(method, body))
                {
                    if (Door(member) is { } door)
                        found.Add(TopLevel(type).Name + ": " + door);
                }
            }
        }

        return found;
    }

    /// <summary>The listed doors that Antiphon.Nightly no longer has, so a rename cannot switch the rule off.</summary>
    internal static string[] MissingDoors()
    {
        var types = System.Reflection.Assembly.Load(Commands).GetTypes();
        return
        [
            .. DoorTypes.Except(types.Select(type => type.Name), StringComparer.Ordinal),
            .. DoorMethods.Where(door => !types.Any(type => type.GetMethods().Any(method => type.Name + "." + method.Name == door))),
        ];
    }

    private static string? Door(MemberInfo member)
    {
        var owner = member as Type ?? member.DeclaringType;
        if (owner is null || owner.Assembly.GetName().Name != Commands)
            return null;
        if (member is MethodInfo method && (Factories.Contains(method.Name) || DoorMethods.Contains(owner.Name + "." + method.Name)))
            return owner.Name + "." + method.Name;
        return DoorTypes.Contains(owner.Name) || owner.Name.EndsWith("Os", StringComparison.Ordinal) ? owner.Name : null;
    }

    private static Type TopLevel(Type type)
    {
        while (type.DeclaringType is { } outer)
            type = outer;
        return type;
    }
}
