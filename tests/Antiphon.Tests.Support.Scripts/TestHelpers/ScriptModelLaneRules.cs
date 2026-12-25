using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.RegularExpressions;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1984: the rules of the script-model lane, read from compiled bodies and sources. ScriptModelSpawnLaneTests and
/// ServerStackScriptLaneTests run them over the script-model classes of their own assembly. The limiters are assembly-local,
/// so the rules know them by name.
/// </summary>
internal static class ScriptModelLaneRules
{
    private const string WideLane = "ScriptModelSpawnLimit";
    private const string StrictLane = "ProcessSpawnLimit";

    /// <summary>Test methods of the families that carry two lanes, or the strict lane without a reason, or none while they start a process.</summary>
    internal static List<string> LaneMisses(Assembly assembly, IEnumerable<string> families, IReadOnlySet<string> strictKeep)
    {
        var misses = new List<string>();
        foreach (var name in families)
        {
            var type = assembly.GetType("Antiphon.Tests.Scripts." + name);
            if (type is null)
            {
                misses.Add(name + " was not found");
                continue;
            }

            foreach (var method in TestMethods(type))
            {
                var limiters = LimiterNames(method);
                var key = type.Name + "." + method.Name;
                if (limiters.Count > 1)
                    misses.Add(key + " carries " + string.Join(" and ", limiters));
                else if (limiters.Count == 1 && limiters[0] == WideLane)
                    continue;
                else if (limiters.Count == 1 && limiters[0] == StrictLane && strictKeep.Contains(key))
                    continue;
                else if (limiters.Count == 0 && !ReachesProcessStart(method))
                    continue;
                else
                    misses.Add(key + " carries [" + string.Join(", ", limiters) + "] and is not on the wide lane or the D-5 keep list");
            }
        }

        return misses;
    }

    /// <summary>Test methods of the families without a limiter that reach a process start.</summary>
    internal static List<string> UnlimitedProcessStarts(Assembly assembly, IEnumerable<string> families) =>
        [.. FamilyMethods(assembly, families).Where(method => LimiterNames(method).Count == 0 && ReachesProcessStart(method))
            .Select(method => method.DeclaringType!.Name + "." + method.Name)];

    /// <summary>Test methods anywhere in the assembly that reach a process start while neither they nor their class carry a limiter.</summary>
    internal static List<string> ProcessStartsWithoutLimiter(Assembly assembly) =>
        [.. assembly.GetTypes().Where(type => type is { IsClass: true, IsAbstract: false } && LimiterNames(type).Count == 0).SelectMany(TestMethods)
            .Where(method => LimiterNames(method).Count == 0 && ReachesProcessStart(method))
            .Select(method => method.DeclaringType!.Name + "." + method.Name).Distinct(StringComparer.Ordinal)];

    /// <summary>The families' test methods on the wide lane.</summary>
    internal static IEnumerable<MethodInfo> WideLaneMethods(Assembly assembly, IEnumerable<string> families) =>
        FamilyMethods(assembly, families).Where(method => LimiterNames(method).SequenceEqual([WideLane]));

    /// <summary>The checkout writers that the families' wide-lane methods reach.</summary>
    internal static SortedSet<string> WideLaneCheckoutWriters(Assembly assembly, IEnumerable<string> families)
    {
        var findings = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var method in WideLaneMethods(assembly, families))
        {
            foreach (var writer in ReachedCheckoutWriters(method))
                findings.Add(method.DeclaringType!.Name + "." + method.Name + " reaches " + writer);
        }

        return findings;
    }

    /// <summary>The fixed temp paths the files name, each with its file relative to the root.</summary>
    internal static List<string> FixedTempPaths(string root, IEnumerable<string> files) =>
        [.. files.SelectMany(file => FixedTempFindings(File.ReadAllText(file)).Select(finding => Path.GetRelativePath(root, file) + ": " + finding))];

    private static IEnumerable<MethodInfo> FamilyMethods(Assembly assembly, IEnumerable<string> families) =>
        families.Select(name => assembly.GetType("Antiphon.Tests.Scripts." + name)).OfType<Type>().SelectMany(TestMethods);

    private static IEnumerable<MethodInfo> TestMethods(Type type) =>
        type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttribute<TestAttribute>() is not null);

    // W-11 (round 2). C1008WrapperFixture ran the real scripts/deploy-server2.ps1 -Rolling with the shared
    // checkout as its working directory, and that script wrote .antiphon/rolling-server2/c727<hex> there,
    // so its callers keep the strict lane (D-5). Unit 65: it runs the deploy-server2 command in process in a
    // temporary checkout; the rule still keeps its callers off the wide lane.
    private static readonly string[] CheckoutWriters = ["C1008WrapperFixture"];

    internal static List<string> InProcessExecutableWrites(MethodBase root)
    {
        var findings = new List<string>();
        var helpers = new Dictionary<(Module Module, int Token), (bool ModeHelper, bool ScriptBuilder)>();
        foreach (var body in ReachedBodies(root))
        {
            var writes = new List<string>();
            var marks = new List<string>();
            var pending = false;
            foreach (var operand in Operands(body))
            {
                if (operand is string literal)
                {
                    if (literal.StartsWith("#!", StringComparison.Ordinal))
                        pending = true;
                    if (IsChmodLiteral(literal))
                        marks.Add("names chmod");
                    continue;
                }

                if (operand is not MethodBase called)
                    continue;
                if (IsFixtureExecutable(called.DeclaringType))
                {
                    pending = false;
                }
                else if (IsInProcessWrite(called))
                {
                    writes.Add(called.DeclaringType!.Name + "." + called.Name);
                    if (pending)
                        marks.Add("writes a \"#!\" script");
                    pending = false;
                }
                else if (IsModeSetter(called))
                {
                    marks.Add("sets a unix mode");
                }
                else if (InWalkScope(called))
                {
                    var helper = Helper(called, helpers);
                    if (helper.ModeHelper)
                        marks.Add("calls mode helper " + called.Name);
                    if (helper.ScriptBuilder)
                        pending = true;
                }
            }

            if (writes.Count > 0 && marks.Count > 0)
            {
                findings.Add((body.DeclaringType?.FullName ?? "?") + "." + body.Name + ": "
                    + string.Join(", ", writes.Distinct()) + " in process and " + string.Join(", ", marks.Distinct()));
            }
        }

        return findings;
    }

    internal static List<string> ReachedCheckoutWriters(MethodBase root)
    {
        var reached = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var body in ReachedBodies(root))
        {
            foreach (var operand in Operands(body))
            {
                var type = operand switch
                {
                    Type named => named,
                    MemberInfo member => member.DeclaringType,
                    _ => null,
                };
                for (var current = type; current is not null; current = current.DeclaringType)
                {
                    if (CheckoutWriters.Contains(current.Name, StringComparer.Ordinal))
                        reached.Add(current.Name);
                }
            }
        }

        return [.. reached];
    }

    private static (bool ModeHelper, bool ScriptBuilder) Helper(
        MethodBase method, Dictionary<(Module Module, int Token), (bool ModeHelper, bool ScriptBuilder)> cache)
    {
        if (cache.TryGetValue((method.Module, method.MetadataToken), out var known))
            return known;
        var own = new Stack<MethodBase>();
        own.Push(method);
        EnqueueCompilerMethods(method, own);
        bool mode = false, shebang = false;
        foreach (var part in own)
        {
            foreach (var operand in Operands(part))
            {
                if (operand is string literal && literal.StartsWith("#!", StringComparison.Ordinal))
                    shebang = true;
                else if (operand is MethodBase called && IsModeSetter(called))
                    mode = true;
            }
        }

        var result = (mode, shebang && method is MethodInfo { ReturnType: var returns } && returns == typeof(string));
        cache[(method.Module, method.MetadataToken)] = result;
        return result;
    }

    private static IEnumerable<MethodBase> ReachedBodies(MethodBase root)
    {
        var pending = new Stack<MethodBase>();
        var seen = new HashSet<(Module Module, int Token)>();
        pending.Push(root);
        EnqueueCompilerMethods(root, pending);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add((current.Module, current.MetadataToken)) || IsFixtureExecutable(current.DeclaringType))
                continue;
            var body = current.GetMethodBody();
            if (body is null)
                continue;
            yield return current;
            foreach (var member in ReferencedMembers(current, body))
            {
                if (member is MethodBase called && InWalkScope(called))
                {
                    pending.Push(called);
                    EnqueueCompilerMethods(called, pending);
                }
            }
        }
    }

    private static readonly Dictionary<short, OpCode> OpCodeByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(opCode => opCode.Value);

    /// <summary>The string literals and the members a body's IL names, in IL order.</summary>
    private static IEnumerable<object> Operands(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
            yield break;
        var typeArguments = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var offset = 0;
        while (offset < il.Length)
        {
            short value = il[offset++];
            if (value == 0xFE)
                value = unchecked((short)(0xFE00 | il[offset++]));
            if (!OpCodeByValue.TryGetValue(value, out var opCode))
                throw new InvalidOperationException($"{method.DeclaringType?.Name}.{method.Name}: unknown IL opcode 0x{value:X4} at {offset - 1}");
            var operandSize = opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => 4,
            };
            if (opCode.OperandType == OperandType.InlineString)
            {
                yield return method.Module.ResolveString(BitConverter.ToInt32(il, offset));
            }
            else if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
            {
                MemberInfo? member = null;
                try { member = method.Module.ResolveMember(BitConverter.ToInt32(il, offset), typeArguments, methodArguments); }
                catch (ArgumentException) { }
                if (member is not null)
                    yield return member;
            }

            offset += operandSize;
        }
    }

    private static readonly HashSet<string> FileWrites = new(StringComparer.Ordinal)
    {
        "WriteAllText", "WriteAllTextAsync", "WriteAllBytes", "WriteAllBytesAsync", "WriteAllLines", "WriteAllLinesAsync",
        "AppendAllText", "AppendAllTextAsync", "AppendAllLines", "AppendAllLinesAsync", "AppendText", "Create", "CreateText",
        "OpenWrite", "Copy", "Replace",
    };

    private static readonly HashSet<string> FileInfoWrites = new(StringComparer.Ordinal)
    {
        "Create", "CreateText", "OpenWrite", "AppendText", "CopyTo",
    };

    private static bool IsInProcessWrite(MethodBase method)
    {
        var owner = method.DeclaringType;
        if (owner == typeof(File))
            return FileWrites.Contains(method.Name);
        if (owner == typeof(FileInfo))
            return FileInfoWrites.Contains(method.Name);
        return method is ConstructorInfo && (owner == typeof(FileStream) || owner == typeof(StreamWriter));
    }

    private static bool IsModeSetter(MethodBase method) =>
        (method.DeclaringType == typeof(File) && method.Name == "SetUnixFileMode")
        || (method.DeclaringType == typeof(FileSystemInfo) && method.Name == "set_UnixFileMode")
        || (method.DeclaringType == typeof(FileStreamOptions) && method.Name == "set_UnixCreateMode");

    private static bool IsChmodLiteral(string literal) =>
        literal == "chmod" || literal.EndsWith("/chmod", StringComparison.Ordinal) || literal.StartsWith("chmod ", StringComparison.Ordinal);

    private static bool IsFixtureExecutable(Type? type)
    {
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            if (current == typeof(FixtureExecutable))
                return true;
        }

        return false;
    }

    private static readonly Regex TempLiteralRegex = new(
        @"(?<![A-Za-z0-9_.\/])(?:/tmp|/dev/shm)/[A-Za-z0-9_.$*\-]+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] ComparisonCalls =
    [
        "ShouldContain", "ShouldNotContain", "ShouldStartWith", "Contains",
        "StartsWith", "startsWith", "includes", "IndexOf",
    ];

    private static readonly string[] ExactTempTokens =
    [
        "/tmp/antiphon-pty-hosts",
        "/tmp/donor",
        "/tmp/escape",
        "/tmp/c994-command-sentinel",
    ];

    private static readonly Regex GuidInStatement = new(
        @"\{[^};]*Guid[^};]*\}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MktempOperand = new(
        @"mktemp\s+-d(?:\s+-p\s+\S+)?\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// W-5 rule R1. A finding is <c>/tmp/&lt;name&gt;</c> or <c>/dev/shm/&lt;name&gt;</c> that is not
    /// a comment, a unique suffix, an <c>mkdtemp</c>/<c>mktemp -d</c> argument, a same-file stem of
    /// one of those, a comparison or case-arm, or an exact allowed token.
    /// </summary>
    internal static List<string> FixedTempFindings(string source)
    {
        var blanked = BlankFullLineComments(source);
        var matches = TempLiteralRegex.Matches(blanked);
        if (matches.Count == 0)
            return [];

        var stems = new List<string>();
        foreach (Match match in matches)
        {
            if (IsCreationArgument(blanked, match.Index))
            {
                var stem = UniqueStem(match.Value);
                if (stem.Length > 0)
                    stems.Add(stem);
            }
        }

        var findings = new List<string>();
        foreach (Match match in matches)
        {
            if (IsAllowedTempLiteral(blanked, match, stems))
                continue;
            findings.Add(LineNumber(blanked, match.Index) + ":" + match.Value);
        }

        return findings;
    }

    internal static bool ReachesProcessStart(MethodBase method)
    {
        var pending = new Stack<MethodBase>();
        var seen = new HashSet<(Module Module, int Token)>();
        pending.Push(method);
        EnqueueCompilerMethods(method, pending);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add((current.Module, current.MetadataToken)))
                continue;
            var body = current.GetMethodBody();
            if (body is null)
                continue;
            foreach (var member in ReferencedMembers(current, body))
            {
                if (IsSpawnMember(member))
                    return true;
                if (member is MethodBase called && InWalkScope(called))
                {
                    pending.Push(called);
                    EnqueueCompilerMethods(called, pending);
                }
            }
        }

        return false;
    }

    private static bool IsAllowedTempLiteral(string source, Match match, List<string> stems)
    {
        var literal = match.Value;
        if (HasUniqueSuffix(literal) || GuidFollows(source, match.Index + match.Length))
            return true;
        if (IsCreationArgument(source, match.Index))
            return true;
        foreach (var stem in stems)
        {
            if (literal.StartsWith(stem, StringComparison.Ordinal))
                return true;
        }

        if (IsComparisonOrCaseArm(source, match.Index))
            return true;
        return ExactTempTokens.Contains(literal, StringComparer.Ordinal);
    }

    private static bool HasUniqueSuffix(string literal) =>
        literal.Contains("XXXX", StringComparison.Ordinal)
        || literal.Contains("$RANDOM", StringComparison.Ordinal)
        || literal.Contains("$BASHPID", StringComparison.Ordinal)
        || literal.Contains("$$", StringComparison.Ordinal);

    private static string UniqueStem(string literal)
    {
        var cut = literal.Length;
        foreach (var marker in new[] { "$RANDOM", "$BASHPID", "XXXX", "$$" })
        {
            var at = literal.IndexOf(marker, StringComparison.Ordinal);
            if (at >= 0 && at < cut)
                cut = at;
        }

        return cut == 0 ? "" : literal[..cut];
    }

    private static bool GuidFollows(string source, int from)
    {
        var lineEnd = source.IndexOf('\n', from);
        if (lineEnd < 0)
            lineEnd = source.Length;
        var semi = source.IndexOf(';', from, lineEnd - from);
        var region = source[from..(semi >= 0 ? semi : lineEnd)];
        return region.Contains("Guid.NewGuid()", StringComparison.Ordinal) || GuidInStatement.IsMatch(region);
    }

    private static bool IsCreationArgument(string source, int literalIndex)
    {
        foreach (var name in OpenCallNames(source, literalIndex))
        {
            if (name is "mkdtemp" or "mkdtempSync")
                return true;
        }

        var lineStart = source.LastIndexOf('\n', Math.Max(0, literalIndex - 1));
        var prefix = source[(lineStart + 1)..literalIndex];
        return MktempOperand.IsMatch(prefix);
    }

    private static bool IsComparisonOrCaseArm(string source, int literalIndex)
    {
        var names = OpenCallNames(source, literalIndex);
        if (names.Count > 0 && ComparisonCalls.Contains(names[^1], StringComparer.Ordinal))
            return true;
        return IsCaseArm(source, literalIndex);
    }

    private static bool IsCaseArm(string source, int literalIndex)
    {
        var lineStart = source.LastIndexOf('\n', Math.Max(0, literalIndex - 1)) + 1;
        var lineEnd = source.IndexOf('\n', literalIndex);
        if (lineEnd < 0)
            lineEnd = source.Length;
        var before = source[lineStart..literalIndex];
        var depth = 0;
        foreach (var c in before)
        {
            if (c == '(')
                depth++;
            else if (c == ')')
                depth--;
        }

        if (depth > 0)
            return false;
        var after = source[literalIndex..lineEnd];
        var stop = after.IndexOf(';');
        var region = stop >= 0 ? after[..stop] : after;
        return region.Contains(')');
    }

    private static List<string> OpenCallNames(string source, int end)
    {
        var stack = new List<string>();
        var quote = '\0';
        for (var i = 0; i < end; i++)
        {
            var c = source[i];
            if (quote != '\0')
            {
                if (quote != '\'' && c == '\\')
                {
                    i++;
                    continue;
                }

                if (c == quote)
                    quote = '\0';
                continue;
            }

            if (c is '\'' or '"' or '`')
            {
                quote = c;
                continue;
            }

            if (c == '(')
                stack.Add(CallName(source, i));
            else if (c == ')' && stack.Count > 0)
                stack.RemoveAt(stack.Count - 1);
        }

        return stack;
    }

    private static string CallName(string source, int parenIndex)
    {
        var i = parenIndex - 1;
        while (i >= 0 && char.IsWhiteSpace(source[i]))
            i--;
        var end = i + 1;
        while (i >= 0 && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
            i--;
        return source[(i + 1)..end];
    }

    private static string BlankFullLineComments(string source)
    {
        var builder = new StringBuilder(source.Length);
        var start = 0;
        while (start <= source.Length)
        {
            var end = source.IndexOf('\n', start);
            if (end < 0)
                end = source.Length;
            var line = source[start..end];
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#'))
                builder.Append(' ', line.Length);
            else
                builder.Append(line);
            if (end >= source.Length)
                break;
            builder.Append('\n');
            start = end + 1;
        }

        return builder.ToString();
    }

    private static int LineNumber(string source, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < source.Length; i++)
        {
            if (source[i] == '\n')
                line++;
        }

        return line;
    }

    private static bool IsSpawnMember(MemberInfo member)
    {
        if (member is Type type)
            return IsScriptHarness(type);
        var owner = member.DeclaringType;
        if (owner is null)
            return false;
        if (IsScriptHarness(owner))
            return true;
        if (owner == typeof(Process) && member.Name == "Start")
            return true;
        return owner == typeof(ProcessStartInfo) && member is ConstructorInfo;
    }

    private static bool IsScriptHarness(Type type)
    {
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            if (current.Name == "ScriptHarnessProcess")
                return true;
        }

        return false;
    }

    private static bool InWalkScope(MethodBase method)
    {
        var ns = method.DeclaringType?.Namespace;
        if (string.IsNullOrEmpty(ns))
            ns = Outermost(method.DeclaringType)?.Namespace;
        return ns is not null
            && (ns == "Antiphon.Tests" || ns.StartsWith("Antiphon.Tests.", StringComparison.Ordinal)
                || ns == "Antiphon.TestSupport" || ns.StartsWith("Antiphon.TestSupport.", StringComparison.Ordinal));
    }

    private static Type? Outermost(Type? type)
    {
        while (type?.DeclaringType is not null)
            type = type.DeclaringType;
        return type;
    }

    private static void EnqueueCompilerMethods(MethodBase method, Stack<MethodBase> pending)
    {
        var owner = method.DeclaringType;
        if (owner is null || method.Name.StartsWith('<'))
            return;
        var token = "<" + method.Name + ">";
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var sibling in owner.GetMethods(flags))
        {
            if (sibling.Name.StartsWith(token, StringComparison.Ordinal))
                pending.Push(sibling);
        }

        foreach (var nested in owner.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            var owned = nested.Name.StartsWith(token, StringComparison.Ordinal);
            foreach (var nestedMethod in nested.GetMethods(flags).Cast<MethodBase>().Concat(nested.GetConstructors(flags)))
            {
                if (owned || nestedMethod.Name.StartsWith(token, StringComparison.Ordinal))
                    pending.Push(nestedMethod);
            }
        }
    }

    internal static List<string> LimiterNames(MemberInfo method)
    {
        var names = new List<string>();
        foreach (var attribute in method.GetCustomAttributes(inherit: false))
        {
            var type = attribute.GetType();
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(ParallelLimiterAttribute<>))
                continue;
            names.Add(type.GetGenericArguments()[0].Name);
        }

        return names;
    }

    /// <summary>The methods, fields and types a body's IL names through metadata tokens.</summary>
    internal static IEnumerable<MemberInfo> ReferencedMembers(MethodBase method, MethodBody body)
    {
        var il = body.GetILAsByteArray();
        if (il is null)
            yield break;
        var typeArguments = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var offset = 0;
        while (offset < il.Length)
        {
            short value = il[offset++];
            if (value == 0xFE)
                value = unchecked((short)(0xFE00 | il[offset++]));
            if (!OpCodeByValue.TryGetValue(value, out var opCode))
                throw new InvalidOperationException($"{method.DeclaringType?.Name}.{method.Name}: unknown IL opcode 0x{value:X4} at {offset - 1}");
            var operandSize = opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => 4,
            };
            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
            {
                MemberInfo? member = null;
                try { member = method.Module.ResolveMember(BitConverter.ToInt32(il, offset), typeArguments, methodArguments); }
                catch (ArgumentException) { }
                if (member is not null)
                    yield return member;
            }
            offset += operandSize;
        }
    }
}
