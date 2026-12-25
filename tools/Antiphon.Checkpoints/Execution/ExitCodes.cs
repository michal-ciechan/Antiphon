namespace Antiphon.Checkpoints;

public static class ExitCodes
{
    public const int Green = 0;
    public const int FailedTests = 1;
    public const int Invalid = 2;
    public const int RosterOrMin = 3;
    public const int SlotTimeout = 4;
    public const int Timeout = 5;
    public const int ExecutorCrashed = 6;
    public const int OwnerEnded = 7;
    public const int RestoreFailed = 8;
    // 9 is the shell launcher's tool startup failure.
    public const int OwnerUnverified = 10;
    public const int OwnerReplaced = 11;
    public const int StillRunning = 75;
    // Caller cancellation is a command/executor outcome, not a row precedence.
    public const int Canceled = 130;

    // Terminal owner outcomes take precedence over row results, as in the bound executor.
    // A known replacement is more specific than settlement, and both outrank uncertainty.
    // PC-10 swaps the 1 and 2 entries; leave that pair alone.
    private static readonly int[] Precedence = [OwnerReplaced, OwnerEnded, OwnerUnverified, 8, 2, 6, 4, 5, 1, 3, 0];

    internal static int ForOwnerReason(string? reason) => reason switch
    {
        "owner-ended" => OwnerEnded,
        "owner-replaced" => OwnerReplaced,
        _ => OwnerUnverified,
    };

    internal static bool IsOwnerOutcome(int code) => code is OwnerEnded or OwnerUnverified or OwnerReplaced;

    public static int FromRowStates(IEnumerable<int> states)
    {
        var set = states as ISet<int> ?? states.ToHashSet();
        foreach (var code in Precedence)
        {
            if (set.Contains(code))
                return code;
        }

        return Green;
    }
}
