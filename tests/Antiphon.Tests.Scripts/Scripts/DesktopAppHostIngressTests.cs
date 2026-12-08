using Antiphon.Nightly;
using Antiphon.AppHost;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class DesktopAppHostIngressTests
{
    private const string PublicHealth = "https://antiphon.desktop.codeperf.net/health";

    [Test]
    public void Client_resolves_absolute_node_past_the_cmd_path_limit()
    {
        using var world = new AppHostWorld();
        var executable = world.PathOf("node.exe");
        File.WriteAllText(executable, "");
        var unqualified = string.Join(Path.PathSeparator, Enumerable.Repeat("missing-directory", 600));
        var path = unqualified + Path.PathSeparator + "\"" + world.Root + "\"";
        path.Length.ShouldBeGreaterThan(8191);

        ClientNodeExecutable.Resolve(path).ShouldBe(executable);
        Should.Throw<InvalidOperationException>(() => ClientNodeExecutable.Resolve(unqualified));
    }

    [Test]
    public void Watchdog_reports_an_ingress_only_failure_without_restarting()
    {
        using var world = ReadyWithIngressDown();
        var restartCalls = 0;
        var options = AppHostWatchdogOptions.Parse([], world.Root);
        var exit = AppHostWatchdog.Run(options, world.Host(), world, () =>
        {
            restartCalls++;
            return new AppHostRestartCapture(0, "0=healthy", []);
        });

        exit.ShouldBe(0);
        world.Trace.ShouldContain("get " + PublicHealth);
        world.Out.ToString().ShouldContain("ingress=502");
        world.Out.ToString().ShouldNotContain("OK health=200 client=200");
        restartCalls.ShouldBe(0);
    }

    [Test]
    public void Verify_dev_stack_fails_when_only_public_ingress_is_down()
    {
        using var world = ReadyWithIngressDown();
        world.Listening.AddRange([17200, 17202, 17203, 17204, 17205, 17206]);
        world.Commands = (_, args) => new AppHostCommandResult(false, 0, args[0] switch
        {
            "version" => "Server: Docker Desktop",
            "ps" => "Up 3 hours (healthy)",
            _ => "",
        });

        var exit = DevStackVerify.Run(DevStackVerifyOptions.Parse(["--skip-browser"], world.Root), world.Host(), world);

        exit.ShouldBe(1);
        world.Trace.ShouldContain("get " + PublicHealth);
        world.Out.ToString().ShouldContain("Public ingress health: HTTP 502");
    }

    private static AppHostWorld ReadyWithIngressDown() => new()
    {
        Http = url => url == PublicHealth
            ? new AppHostHttpAnswer(502, null, null)
            : new AppHostHttpAnswer(200, "Healthy", null),
    };
}
