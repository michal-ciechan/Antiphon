using System.Reflection;
using System.Text;
using TUnit.Core;

namespace Antiphon.TestSupport;

public sealed record ClassifiedTestClass(
    string FullName,
    string SimpleName,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> TestMethods,
    bool HasMethodLevelSlow,
    bool InheritsTests);

public static class TestClassificationMetadata
{
    public const string Slow = "Slow";
    public const string OptIn = "OptIn";
    /// <summary>The test runs the real .NET toolchain (dotnet build/test of a generated project): seconds per
    /// run. Filter it out with <c>[Category!=RealToolchain]</c>; nightly runs it.</summary>
    public const string RealToolchain = "RealToolchain";
    public const string Unit = "Unit";
    public const string Integration = "Integration";

    public static IReadOnlyList<ClassifiedTestClass> Read(Assembly assembly)
    {
        var list = new List<ClassifiedTestClass>();
        foreach (var type in assembly.GetTypes())
        {
            if (!type.IsClass || type.IsAbstract)
                continue;
            var methods = GetTestMethods(type);
            if (methods.Count == 0)
                continue;
            var categories = GetCategories(type);
            var methodSlow = methods.Any(m => GetCategories(m).Contains(Slow, StringComparer.Ordinal));
            var inherits = type.GetCustomAttributes(inherit: false)
                .Any(a => a.GetType().Name is "InheritsTestsAttribute" or "InheritsTests");
            list.Add(new ClassifiedTestClass(
                type.FullName ?? type.Name,
                type.Name,
                categories,
                methods.Select(m => m.Name).Distinct(StringComparer.Ordinal).ToArray(),
                methodSlow,
                inherits));
        }
        return list.OrderBy(c => c.FullName, StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<string> GetCategories(MemberInfo member)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attr in member.GetCustomAttributes(inherit: true))
        {
            string? value = null;
            if (attr is CategoryAttribute category)
                value = category.Category;
            else if (attr.GetType().Name is "CategoryAttribute" or "Category")
            {
                value = attr.GetType().GetProperty("Category")?.GetValue(attr) as string
                    ?? attr.GetType().GetProperty("Value")?.GetValue(attr) as string;
            }
            if (string.IsNullOrWhiteSpace(value))
                value = attr.GetType().GetProperty("Value")?.GetValue(attr) as string;
            if (!string.IsNullOrWhiteSpace(value))
                set.Add(value);
        }
        return set.OrderBy(c => c, StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<MethodInfo> GetTestMethods(Type type)
    {
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var inherits = type.GetCustomAttributes(inherit: false)
            .Any(a => a.GetType().Name is "InheritsTestsAttribute" or "InheritsTests");
        var methods = new List<MethodInfo>();
        foreach (var method in type.GetMethods(flags))
        {
            if (method.DeclaringType != type && !inherits)
                continue;
            if (method.GetCustomAttributes(inherit: true).Any(a => a.GetType().Name is "TestAttribute" or "Test"))
                methods.Add(method);
        }
        return methods;
    }

    public sealed record RegistryEntry(string Name, string Reason, int Line);

    public static IReadOnlyList<RegistryEntry> ReadRegistry(string path) =>
        ParseRegistry(File.ReadAllLines(path));

    private static IReadOnlyList<RegistryEntry> ParseRegistry(string[] lines)
    {
        var entries = new List<RegistryEntry>();
        string? pendingReason = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
                continue;
            if (trimmed.StartsWith('#'))
            {
                pendingReason = trimmed.TrimStart('#').Trim();
                continue;
            }
            entries.Add(new RegistryEntry(trimmed, pendingReason ?? "", i + 1));
            pendingReason = null;
        }
        return entries;
    }

    private static IEnumerable<string> ValidateRegistryLayout(string[] lines)
    {
        static bool IsReason(string line) =>
            line.StartsWith('#') && !line.StartsWith("##", StringComparison.Ordinal);

        var recordsStarted = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
                continue;
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (recordsStarted)
                    yield return $"header-after-entry line {i + 1}";
                continue;
            }

            recordsStarted = true;
            if (IsReason(line))
            {
                var next = i + 1 < lines.Length ? lines[i + 1].Trim() : "";
                if (next.Length == 0 || next.StartsWith('#'))
                    yield return $"orphan-reason line {i + 1}";
            }
            else if (line.StartsWith('#'))
            {
                yield return $"invalid-header line {i + 1}: use ## followed by a space";
            }
            else if (i == 0 || !IsReason(lines[i - 1].Trim()))
            {
                yield return $"missing-adjacent-reason line {i + 1} {line}";
            }
        }
    }

    public static string AssertRegistryMatches(Assembly assembly, string registryPath, bool repositoryMode)
    {
        var classes = Read(assembly);
        var errors = new List<string>();
        var slow = classes.Where(c => c.Categories.Contains(Slow, StringComparer.Ordinal)).ToArray();
        if (!File.Exists(registryPath))
        {
            if (slow.Length > 0)
                errors.Add("missing registry " + registryPath);
            return Format(errors);
        }
        var lines = File.ReadAllLines(registryPath);
        if (repositoryMode && string.Equals(assembly.GetName().Name, "Antiphon.Tests", StringComparison.OrdinalIgnoreCase))
            errors.AddRange(ValidateRegistryLayout(lines));
        var entries = ParseRegistry(lines);
        var bySimple = classes.ToLookup(c => c.SimpleName, StringComparer.OrdinalIgnoreCase);
        var byFull = classes.ToDictionary(c => c.FullName, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Reason) ||
                (entry.Reason.IndexOf("CARD-", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("http", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("real Git", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("measured", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("legacy", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("no Slow", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("capstone", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("aggregate", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("CARD-0484", StringComparison.OrdinalIgnoreCase) < 0 &&
                 entry.Reason.IndexOf("CARD-0487", StringComparison.OrdinalIgnoreCase) < 0))
            {
                errors.Add("missing-reason " + entry.Name);
            }
            if (repositoryMode && entry.Name.IndexOf('.') < 0)
                errors.Add("simple-name-refused " + entry.Name);
            if (!seen.Add(entry.Name))
                errors.Add("duplicate " + entry.Name);
            ClassifiedTestClass? match = null;
            if (byFull.TryGetValue(entry.Name, out var full))
                match = full;
            else if (!repositoryMode)
            {
                var simple = bySimple[entry.Name].ToArray();
                if (simple.Length > 1)
                    errors.Add("ambiguous " + entry.Name);
                else if (simple.Length == 1)
                    match = simple[0];
            }
            if (match is null)
                errors.Add("unknown " + entry.Name);
            else if (!match.Categories.Contains(Slow, StringComparer.Ordinal))
                errors.Add("unmarked-registered " + match.FullName);
        }

        foreach (var cls in classes)
        {
            if (cls.HasMethodLevelSlow)
                errors.Add("method-level-slow " + cls.FullName);
        }

        foreach (var cls in slow)
        {
            var registered = entries.Any(e =>
                string.Equals(e.Name, cls.FullName, StringComparison.OrdinalIgnoreCase) ||
                (!repositoryMode && string.Equals(e.Name, cls.SimpleName, StringComparison.OrdinalIgnoreCase)));
            if (!registered)
                errors.Add("unregistered-marked " + cls.FullName);
        }

        if (string.Equals(assembly.GetName().Name, "Antiphon.Tests", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var cls in classes)
            {
                var unit = cls.Categories.Contains(Unit, StringComparer.Ordinal);
                var integ = cls.Categories.Contains(Integration, StringComparer.Ordinal);
                if (unit == integ)
                    errors.Add("lane-xor " + cls.FullName);
            }
        }

        return Format(errors);
    }

    public static string FindRegistryPath(Assembly assembly)
    {
        var name = assembly.GetName().Name ?? "";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var sln = Path.Combine(dir.FullName, "Antiphon.sln");
            if (File.Exists(sln))
            {
                var relative = name switch
                {
                    "Antiphon.Tests.Checkpoints" => Path.Combine("tests", "Antiphon.Tests.Checkpoints", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.ApiKeys.Tests" => Path.Combine("tests", "Antiphon.Server.ApiKeys.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.AgentTui.Tests" => Path.Combine("tests", "Antiphon.Server.AgentTui.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.Hosting.Tests" => Path.Combine("tests", "Antiphon.Server.Hosting.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.PhoneHome.Tests" => Path.Combine("tests", "Antiphon.Server.PhoneHome.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.SessionQueue.Tests" => Path.Combine("tests", "Antiphon.Server.SessionQueue.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.CapacityRecovery.Tests" => Path.Combine("tests", "Antiphon.Server.CapacityRecovery.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.OutboundDelivery.Tests" => Path.Combine("tests", "Antiphon.Server.OutboundDelivery.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.LandDelivery.Tests" => Path.Combine("tests", "Antiphon.Server.LandDelivery.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.LandProtocol.Tests" => Path.Combine("tests", "Antiphon.Server.LandProtocol.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.LandCleanup.Tests" => Path.Combine("tests", "Antiphon.Server.LandCleanup.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.Projects.Tests" => Path.Combine("tests", "Antiphon.Server.Projects.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.RemoteControl.Tests" => Path.Combine("tests", "Antiphon.Server.RemoteControl.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.Herdr.Tests" => Path.Combine("tests", "Antiphon.Server.Herdr.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.Attention.Tests" => Path.Combine("tests", "Antiphon.Server.Attention.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.Supervision.Tests" => Path.Combine("tests", "Antiphon.Server.Supervision.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.CardFiles.Tests" => Path.Combine("tests", "Antiphon.Server.CardFiles.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.ServerStack.Tests" => Path.Combine("tests", "Antiphon.ServerStack.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Tests.Scripts" => Path.Combine("tests", "Antiphon.Tests.Scripts", "slow-tests-allowlist.txt"),
                    "Antiphon.Tests.Release" => Path.Combine("tests", "Antiphon.Tests.Release", "slow-tests-allowlist.txt"),
                    "Antiphon.TestHarness.Tests" => Path.Combine("tests", "Antiphon.TestHarness.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.WorktreeCleanup.Tests" => Path.Combine("tests", "Antiphon.Server.WorktreeCleanup.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.LandPublication.Tests" => Path.Combine("tests", "Antiphon.Server.LandPublication.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.TaskCommits.Tests" => Path.Combine("tests", "Antiphon.Server.TaskCommits.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.RunnerSettlement.Tests" => Path.Combine("tests", "Antiphon.Server.RunnerSettlement.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.Sessions.Tests" => Path.Combine("tests", "Antiphon.Server.Sessions.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.ReviewEvidence.Tests" => Path.Combine("tests", "Antiphon.Server.ReviewEvidence.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.PostLandMutation.Tests" => Path.Combine("tests", "Antiphon.Server.PostLandMutation.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.DispatchBase.Tests" => Path.Combine("tests", "Antiphon.Server.DispatchBase.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.DispatchPipeline.Tests" => Path.Combine("tests", "Antiphon.Server.DispatchPipeline.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.StackContracts.Tests" => Path.Combine("tests", "Antiphon.Server.StackContracts.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.TaskCreate.Tests" => Path.Combine("tests", "Antiphon.Server.TaskCreate.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.TaskReply.Tests" => Path.Combine("tests", "Antiphon.Server.TaskReply.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.OperatorCli.Tests" => Path.Combine("tests", "Antiphon.OperatorCli.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Server.TaskParking.Tests" => Path.Combine("tests", "Antiphon.Server.TaskParking.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Tests.Checkpoints.Contracts" => Path.Combine("tests", "Antiphon.Tests.Checkpoints.Contracts", "slow-tests-allowlist.txt"),
                    "Antiphon.Tests" => Path.Combine("tests", "Antiphon.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.SessionRunner.Tests" => Path.Combine("tests", "Antiphon.SessionRunner.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Herdr.Tests" => Path.Combine("tests", "Antiphon.Herdr.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Agents.Codex.Tests" => Path.Combine("tests", "Antiphon.Agents.Codex.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.PtyHost.Tests" => Path.Combine("tests", "Antiphon.PtyHost.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Agents.Pty.Tests" => Path.Combine("tests", "Antiphon.Agents.Pty.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.Messaging.Tests" => Path.Combine("tests", "Antiphon.Messaging.Tests", "slow-tests-allowlist.txt"),
                    "Antiphon.E2E" => Path.Combine("tests", "Antiphon.E2E", "slow-tests-allowlist.txt"),
                    _ => Path.Combine("slow-tests-allowlist.txt")
                };
                return Path.Combine(dir.FullName, relative);
            }
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "slow-tests-allowlist.txt");
    }

    private static string Format(IReadOnlyList<string> errors)
    {
        if (errors.Count == 0)
            return "";
        var sb = new StringBuilder();
        const string unregistered = "unregistered-marked ";
        var missing = new List<string>();
        foreach (var error in errors)
        {
            if (error.StartsWith(unregistered, StringComparison.Ordinal))
                missing.Add(error[unregistered.Length..]);
        }
        if (missing.Count > 0)
            sb.Append("missing classes: ").AppendLine(string.Join(", ", missing));
        foreach (var error in errors)
            sb.AppendLine(error);
        return sb.ToString();
    }
}
