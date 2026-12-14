namespace Antiphon.Checkpoints;

public interface IPlatform
{
    bool IsWindows { get; }
}

public sealed class RuntimePlatform : IPlatform
{
    public bool IsWindows => OperatingSystem.IsWindows();
}

// A driver that confines real builds lets the scheduler stamp files outside the write roots before it
// takes the build slot, re-check them once it is granted and verify them after release (CARD-1241).
public interface IConfinedDriver : IDriver
{
    BuildConfinement.LedgerCapture CaptureLedger(DriverRequest request);
}
