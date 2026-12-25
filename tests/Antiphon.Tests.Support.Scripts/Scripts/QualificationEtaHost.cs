using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;

namespace Antiphon.Tests.Scripts;

/// <summary>A nightly host over fakes with the test's writers and clock, for the qualification ETA and the commands that print it.</summary>
internal static class QualificationEtaHost
{
    /// <summary>The end of every projection line.</summary>
    internal const string SequentialNote = " Sequential test time only. Build and startup overhead are outside the projection.";

    /// <summary>A sleep it was not given fails the test.</summary>
    internal static NightlyHost Create(StringWriter output, StringWriter error, TimeProvider clock, Action<TimeSpan>? sleep = null) => new()
    {
        Clock = clock,
        Git = new FakeGit().Run,
        Launcher = new RecordingLauncher(),
        Processes = new FakeProcessTable(),
        Probe = new FakeHostProbe(),
        Out = output,
        Error = error,
        Trace = TextWriter.Null,
        Sleep = sleep ?? (_ => throw new InvalidOperationException("no sleep expected")),
    };
}
