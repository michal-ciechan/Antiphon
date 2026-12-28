using System.Diagnostics;
using System.Reflection;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>What an assembly with owned-child workers has to show (CARD-0646).</summary>
internal static class WorkerModeCheck
{
    /// <summary>
    /// A worker child exits before the shared store opens, so it never starts a container of its own. The malformed payload
    /// fails the worker at once, and its message names the state of the database fixture at that moment.
    /// </summary>
    /// <param name="treenodeFilter">A test of the assembly that reaches the store: a child that ignores its marker would run it.</param>
    internal static async Task ExitsBeforeTheSharedStoreOpensAsync(Assembly testAssembly, string marker, string treenodeFilter)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { testAssembly.Location, "--treenode-filter", treenodeFilter })
            start.ArgumentList.Add(argument);
        start.Environment[marker] = "{";
        using var child = Process.Start(start) ?? throw new InvalidOperationException("the worker child did not start");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await child.WaitForExitAsync(budget.Token); }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        var text = await stderr + await stdout;
        child.ExitCode.ShouldBe(1, text);
        text.ShouldContain(marker + " failed (dbLifecycle=never-requested)");
        text.ShouldNotContain("Test run summary");
    }

    /// <summary>The list names every type of the assembly called *Worker with a Marker constant.</summary>
    internal static void ListsEveryWorker(Assembly testAssembly, WorkerModes modes) =>
        modes.All.Select(mode => mode.Marker).Order(StringComparer.Ordinal).ShouldBe(testAssembly.GetTypes()
            .Where(type => type.Name.EndsWith("Worker", StringComparison.Ordinal))
            .Select(type => type.GetField("Marker", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static))
            .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(field => (string)field!.GetRawConstantValue()!).Order(StringComparer.Ordinal));
}
