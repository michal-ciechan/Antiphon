using System.Globalization;

namespace Antiphon.LandGraphAudit;

/// <summary>
/// One wait per phase. The production tool supplies a wall clock; tests supply a clock whose
/// elapsed time moves only when the fake evaluator advances it. Neither clock can print approval.
/// </summary>
internal interface IPhaseClock
{
    /// <summary>Runs <paramref name="work"/>. Returns false if the timeout signal wins the wait.</summary>
    bool TryComplete(TimeSpan budget, Action work);

    /// <summary>This clock's own reading. A phase's elapsed time is the difference across its wait.</summary>
    TimeSpan Elapsed { get; }
}

internal static class PhaseClock
{
    internal const string TimeoutPrefix = "could not evaluate (time), graph not judged: ";

    /// <summary>Starting result. Replaced only when the phase work returns.</summary>
    public const int Refusal = 2;

    public static int Bound(IPhaseClock clock, TimeSpan budget, string solution, string phase, Func<int> work,
        TextWriter output, Action? onTimeout = null)
    {
        var result = Refusal;
        var start = clock.Elapsed;
        var duration = TimeSpan.Zero;
        var completed = clock.TryComplete(budget, () =>
        {
            result = work();
            // Timer delivery and the waiting thread can both be delayed. Timestamp the return here.
            duration = clock.Elapsed - start;
        });
        var elapsed = Seconds(completed ? duration : clock.Elapsed - start);
        if (completed && duration <= budget)
        {
            // CARD-2498: every finished phase records its duration against its budget, so a host's
            // measured pass time (the Windows floor is provisional until one is recorded) reaches the log.
            output.WriteLine($"timing: {solution} {phase} elapsed {elapsed} s of {budget.TotalSeconds:0} s");
            output.Flush();
            return result;
        }

        output.WriteLine(FormattableString.Invariant(
            $"{TimeoutPrefix}evaluating {solution} {phase} exceeded {budget.TotalSeconds:0} s (elapsed {elapsed} s)"));
        output.Flush();
        try
        {
            onTimeout?.Invoke();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"canary delete failed: {ex.GetType().Name}: {ex.Message}");
        }

        return Refusal;
    }

    private static string Seconds(TimeSpan elapsed) => elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
}

/// <summary>
/// Pass 1, the canary copy, then pass 2. Approval is printed here only after every phase
/// returned 0. A fake evaluator can return 0; it cannot skip this decision or emit approval itself.
/// </summary>
internal static class AuditPhases
{
    public const int Approved = 0;

    public static int Run(string solution, TextWriter output, IPhaseClock clock, TimeSpan passBudget,
        TimeSpan copyBudget, Func<int> pass1, Func<int> copy, Func<int> pass2, Action? onTimeout = null,
        IPhaseClock? copyClock = null)
    {
        var first = PhaseClock.Bound(clock, passBudget, solution, "pass 1", pass1, output, onTimeout);
        if (first != Approved) return first;
        var copied = PhaseClock.Bound(copyClock ?? clock, copyBudget, solution, "copy", copy, output, onTimeout);
        if (copied != Approved) return copied;
        var second = PhaseClock.Bound(clock, passBudget, solution, "pass 2", pass2, output, onTimeout);
        if (second != Approved) return second;
        output.WriteLine("approved");
        output.Flush();
        return Approved;
    }
}
