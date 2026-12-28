// CARD-2810: the build slot broker knows a holder by its process: a second request of the same process gets the same slot
// back. test-linux runs several phases side by side, so each phase asks in the name of a process of its own. The checkpoint
// tool does the same with its "hold" verb (ProcessLeaseHolder); this assembly does not reference that tool. Plain C#. ASCII only.
#nullable disable
using System;
using System.ComponentModel;
using System.Diagnostics;

namespace Antiphon.Nightly
{
    /// <summary>A process that lives as long as one phase, in whose name the phase holds its build slot.</summary>
    public sealed class LinuxSlotHolder : IDisposable
    {
        private readonly Action _end;

        public LinuxSlotHolder(int pid, Action end)
        {
            Pid = pid;
            _end = end;
        }

        public int Pid { get; }

        /// <summary>
        /// Starts one. It reads a pipe that only this process can write to, so it also ends when this process is killed. In
        /// a session of its own it does not get the terminal's Ctrl+C: the slot is held until the phase's cleanup is done.
        /// </summary>
        public static LinuxSlotHolder Start()
        {
            var start = new ProcessStartInfo("setsid") { UseShellExecute = false, RedirectStandardInput = true };
            start.ArgumentList.Add("cat");
            Process process;
            try { process = LinuxBuildSlotProcessOwner.StartAlone(start); }
            catch (Win32Exception e) { throw new NightlyRefusal("the build slot's holder process did not start: " + e.Message); }
            return new LinuxSlotHolder(process.Id, () =>
            {
                using (process)
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(2000)) process.Kill();
                }
            });
        }

        public void Dispose() => _end();
    }
}
