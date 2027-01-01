using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Antiphon.GitApi;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Notes every question the landing code asks an interface and the answer it got. It wraps the real Git and the in-memory
/// one alike, so the same land can be compared call by call. Questions asked behind the interface are not recorded.
/// </summary>
public partial class LandingGitRecorder : DispatchProxy
{
    private object _inner = null!;
    private List<(string Question, object? Answer)> _calls = null!;
    private string _root = null!;

    internal static T Wrap<T>(T inner, string root, List<(string Question, object? Answer)> calls) where T : class
    {
        var proxy = Create<T, LandingGitRecorder>();
        var recorder = (LandingGitRecorder)(object)proxy;
        (recorder._inner, recorder._calls, recorder._root) = (inner, calls, root);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var question = targetMethod!.Name + "(" + string.Join(", ", (args ?? [])
            .Where(a => a is not CancellationToken and not Delegate).Select(Text)) + ")";
        // The place is taken before the call: a question that calls back into the landing code, which asks the next one
        // meanwhile, comes first however long either of them takes.
        int place;
        lock (_calls) { place = _calls.Count; _calls.Add((question, "no answer")); }
        object? answer;
        try { answer = targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null); }
        catch (Exception error) { lock (_calls) _calls[place] = (question, $"throws {error.GetType().Name}"); throw; }
        if (answer is IGitRepository repository) answer = Wrap(repository, _root, _calls);
        lock (_calls) _calls[place] = (question, answer is IGitRepository ? "a repository" : answer);
        return answer;
    }

    internal static async Task<string> AnswerAsync(object? answer)
    {
        if (answer is not Task task) return Text(answer);
        try { await task; }
        catch (Exception error) { return $"throws {error.GetType().Name}: {error.Message}"; }
        var type = task.GetType();
        while (type is not null && !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))) type = type.BaseType;
        return type is null || type.GenericTypeArguments[0].Name == "VoidTaskResult" ? "done" : Text(type.GetProperty("Result")!.GetValue(task));
    }

    private static string Text(object? value) => value switch
    {
        null => "null",
        string text => '"' + text.Replace('\0', '␀').Replace('\n', '␊') + '"',
        IEnumerable list => "[" + string.Join(" ", list.Cast<object?>().Select(Text)) + "]",
        _ when value.GetType() is { IsPrimitive: false, IsEnum: false } type && type.Namespace?.StartsWith("Antiphon", StringComparison.Ordinal) == true =>
            type.Name + "{" + string.Join(" ", type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetIndexParameters().Length == 0).Select(p => p.Name + "=" + Text(p.GetValue(value)))) + "}",
        _ => value.ToString()!,
    };

    /// <summary>Directories, commits and random names differ between two runs: each gets a name by its first appearance.</summary>
    internal sealed partial class Names(string root, IReadOnlyDictionary<string, string> known)
    {
        private readonly Dictionary<string, string> _names = new(known, StringComparer.OrdinalIgnoreCase);

        public string Apply(string text)
        {
            foreach (var form in new[] { root, root.Replace('\\', '/') }) text = text.Replace(form, "<root>", StringComparison.OrdinalIgnoreCase);
            return Id().Replace(text.Replace('\\', '/'), m => m.Value.All(c => c == '0') ? "<zero>"
                : _names.TryGetValue(m.Value, out var name) ? name : _names[m.Value] = $"<id{_names.Count}>");
        }

        [GeneratedRegex("(?<![0-9a-fA-F])(?:(?<=/land/)[0-9a-f]{12}|(?<=removing-)[0-9a-f]{16}|[0-9a-fA-F]{64}|[0-9a-f]{40}|[0-9a-f]{32}|[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})(?![0-9a-fA-F])")]
        private static partial Regex Id();
    }
}
