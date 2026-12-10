using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2402 D-7: the runner sidecar carries the bypass launch fact so an attach can answer the
/// Bypass Permissions dialog only for a session whose own argv asked for bypass.
/// </summary>
public class PermissionBypassLaunchSidecarTests
{
    [Test]
    public void C2402_PermissionBypassLaunch_roundtrips_and_defaults_false()
    {
        var root = Path.Combine(Path.GetTempPath(), "c2402-sidecar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var id = Guid.NewGuid();
            var path = TranscriptSidecar.PathFor(root, id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // A sidecar written before CARD-2402 has no property: it reads closed.
            File.WriteAllText(path, $$"""{"schemaVersion":1,"sessionId":"{{id}}","resumeLaunch":true}""");
            var old = TranscriptSidecar.TryLoad(path);
            old.ShouldNotBeNull();
            old.ResumeLaunch.ShouldBeTrue("the fixture is a real sidecar shape");
            old.PermissionBypassLaunch.ShouldBeFalse();

            new TranscriptSidecar { SessionId = id, PermissionBypassLaunch = true }.SaveAtomic(path);
            TranscriptSidecar.TryLoad(path)!.PermissionBypassLaunch.ShouldBeTrue();
            File.ReadAllText(path).ShouldContain("\"permissionBypassLaunch\": true");

            TranscriptSidecar.IsPermissionBypassLaunch(["--dangerously-skip-permissions"]).ShouldBeTrue();
            TranscriptSidecar.IsPermissionBypassLaunch(["--model", "opus", "--dangerously-skip-permissions=true"]).ShouldBeTrue();
            TranscriptSidecar.IsPermissionBypassLaunch(["--dangerously-skip-permissions-extra"]).ShouldBeFalse();
            TranscriptSidecar.IsPermissionBypassLaunch(["--append-system-prompt", "never pass --dangerously-skip-permissions"]).ShouldBeFalse();
            TranscriptSidecar.IsPermissionBypassLaunch([]).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
