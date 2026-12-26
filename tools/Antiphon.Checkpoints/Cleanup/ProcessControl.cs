namespace Antiphon.Checkpoints;

public interface IProcessControl
{
    bool StopAndWait(ProcessIdentity identity, TimeSpan timeout);
}

public sealed class ProcessControl : IProcessControl
{
    public bool StopAndWait(ProcessIdentity identity, TimeSpan timeout)
    {
        using var process = Process.GetProcessById(identity.Pid);
        var current = new ProcessIdentityProbe().Observe(identity);
        if (current.Verdict != ProcessVerdict.AliveSame) return false;
        process.Kill(entireProcessTree: true);
        if (!process.WaitForExit((int)timeout.TotalMilliseconds)) return false;
        // The killed executor could not remove the temp folders of its dotnet children.
        Antiphon.Build.LeaseTempDirectory.RemoveOwnedBy(identity.Pid);
        return true;
    }
}
