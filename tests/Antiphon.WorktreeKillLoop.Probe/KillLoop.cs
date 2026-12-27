using System.Collections.Concurrent;
using System.Diagnostics;

namespace Antiphon.WorktreeKillLoop.Probe;

/// <summary>What one case did. JournalsLeft holds one entry per dead journal file a kill left.</summary>
internal sealed record CaseResult(
    string Variant, string State, string Outcome, bool Good, int Kills, IReadOnlyList<string> JournalsLeft,
    int AnswersWithJournal, int RefusedByJournal, IReadOnlyList<string> Log);

internal static class KillLoop
{
    public static int Run(int cases, int seed, int parallel, bool keepJournals)
    {
        var folder = Path.Combine(Path.GetTempPath(), "antiphon-kill-loop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.WriteLine($"cases {cases}, seed {seed}, parallel {parallel}, dead journals {(keepJournals ? "kept" : "deleted after each kill")}, folder {folder}");
        var watch = Stopwatch.StartNew();
        var results = new ConcurrentBag<CaseResult>();
        try
        {
            Parallel.For(0, cases, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = stop.Token },
                i => results.Add(new KillCase(folder, i, unchecked(seed * 100_003 + i), keepJournals, stop.Token).Run()));
        }
        catch (Exception error) when (stop.IsCancellationRequested && error is OperationCanceledException or AggregateException)
        {
            Console.WriteLine("stopped");
            if (error is AggregateException several && several.InnerExceptions.Any(inner => inner is not OperationCanceledException)) throw;
        }
        finally
        {
            DeleteTree(folder);
        }

        return Report([.. results], watch.Elapsed, keepJournals) && results.Count == cases ? 0 : 1;
    }

    /// <summary>Git writes read-only object files, which Windows does not delete.</summary>
    internal static void DeleteTree(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(path, recursive: true);
    }

    private static bool Report(CaseResult[] results, TimeSpan time, bool keepJournals)
    {
        foreach (var result in results.Where(result => !result.Good && result.Outcome != KillCase.RefusedByJournal))
            Console.WriteLine($"--- {result.Variant}; {result.State}; {result.Outcome}\n    " + string.Join("\n    ", result.Log).ReplaceLineEndings("\n    "));

        Console.WriteLine("count | start | left by the kills | next attempts");
        foreach (var row in results.GroupBy(result => (result.Variant, result.State, result.Outcome))
                     .OrderBy(row => row.Key.Variant, StringComparer.Ordinal).ThenByDescending(row => row.Count()).ThenBy(row => row.Key.State, StringComparer.Ordinal))
            Console.WriteLine($"{row.Count(),5} | {row.Key.Variant} | {row.Key.State} | {row.Key.Outcome}");

        Console.WriteLine();
        Console.WriteLine($"{results.Length} cases, {results.Sum(result => result.Kills)} kills, {time.TotalSeconds:0} seconds");
        foreach (var row in results.GroupBy(result => result.Outcome).OrderByDescending(row => row.Count()))
            Console.WriteLine($"{row.Count(),5}  {row.Key}");
        var journals = results.SelectMany(result => result.JournalsLeft).ToArray();
        Console.WriteLine($"dead journals left by the kills: {journals.Length}"
            + string.Concat(journals.GroupBy(kind => kind).OrderByDescending(kind => kind.Count()).Select(kind => $"; {kind.Count()} {kind.Key}")));
        var refused = results.Sum(result => result.RefusedByJournal);
        if (keepJournals)
            Console.WriteLine($"next attempts that met a dead journal: {results.Sum(result => result.AnswersWithJournal)}, refused as repository_busy: {refused}");
        return refused == 0 && results.All(result => result.Good);
    }
}
