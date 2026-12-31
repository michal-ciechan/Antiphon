// CARD-2895: the priority a production scheduled task starts at. ITaskSettings.Priority 4, 5 and 6 are
// NORMAL_PRIORITY_CLASS. 5 is the middle of that band. The scheduler's default, when the Priority element is
// omitted, is 7 (BelowNormal, low I/O, low page priority), and a child inherits all three. ASCII only.
#nullable disable
namespace Antiphon.Nightly
{
    /// <summary>Windows start priority for the production tasks.</summary>
    public static class WindowsStartPriority
    {
        /// <summary>
        /// ITaskSettings.Priority for the AppHost and session-runner tasks. 5 is NORMAL_PRIORITY_CLASS
        /// (the band is 4-6) and, at process creation, normal I/O and page priority.
        /// </summary>
        public const int ProductionTaskPriority = 5;
    }
}
