using Antiphon.Nightly;
using Antiphon.AppHost;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class DesktopAppHostIngressTests
{
    private const string PublicVersion = "https://antiphon.desktop.codeperf.net/api/version";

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
    [Arguments(502, "502")]
    [Arguments(200, "200 invalid API version (malformed)")]
    public void Watchdog_reports_an_ingress_only_failure_without_restarting(int status, string detail)
    {
        using var world = ReadyWithIngress(status);
        var restartCalls = 0;
        var options = AppHostWatchdogOptions.Parse([], world.Root);
        var exit = AppHostWatchdog.Run(options, world.Host(), world, () =>
        {
            restartCalls++;
            return new AppHostRestartCapture(0, "0=healthy", []);
        });

        exit.ShouldBe(0);
        world.Out.ToString().ShouldContain("ingress=" + detail);
        world.Trace.ShouldContain("get " + PublicVersion);
        world.Out.ToString().ShouldNotContain("OK health=200 client=200");
        restartCalls.ShouldBe(0);
    }

    [Test]
    [Arguments(502, "502")]
    [Arguments(200, "200 invalid API version (malformed)")]
    public void Verify_dev_stack_fails_when_only_public_ingress_is_down(int status, string detail)
    {
        using var world = ReadyWithIngress(status);
        var exit = DevStackVerify.Run(DevStackVerifyOptions.Parse(["--skip-browser"], world.Root), world.Host(), world);

        exit.ShouldBe(1);
        world.Trace.ShouldContain("get " + PublicVersion);
        world.Out.ToString().ShouldContain("Public ingress health: HTTP " + detail);
    }

    [Test]
    public void Both_probes_accept_a_public_api_version_response()
    {
        using var world = ReadyWithIngress(200, "{\"version\":\"" + AppHostWorld.Head + "\"}");
        var restartCalls = 0;
        AppHostWatchdog.Run(AppHostWatchdogOptions.Parse([], world.Root), world.Host(), world, () =>
        {
            restartCalls++;
            return new AppHostRestartCapture(0, "0=healthy", []);
        }).ShouldBe(0);
        world.Out.ToString().ShouldContain("OK health=200 client=200 ingress=200");
        restartCalls.ShouldBe(0);
        DevStackVerify.Run(DevStackVerifyOptions.Parse(["--skip-browser"], world.Root), world.Host(), world).ShouldBe(0);
        world.Count("get " + PublicVersion).ShouldBe(2);
    }

    private static AppHostWorld ReadyWithIngress(int status, string body = "<!doctype html><title>Antiphon</title>")
    {
        var world = new AppHostWorld
        {
            Http = url => url == PublicVersion
                ? new AppHostHttpAnswer(status, body, null)
                : new AppHostHttpAnswer(200, url.EndsWith("/health", StringComparison.Ordinal)
                    && !url.StartsWith("https://", StringComparison.Ordinal) ? "Healthy" : "<!doctype html><title>Antiphon</title>", null),
            Commands = (_, args) => new AppHostCommandResult(false, 0, args[0] switch
            {
                "version" => "Server: Docker Desktop",
                "ps" => "Up 3 hours (healthy)",
                _ => "",
            }),
        };
        world.Listening.AddRange([17200, 17202, 17203, 17204, 17205, 17206]);
        return world;
    }
}
