using System.IO.Abstractions;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// A start-windows-phone-home-runner run on a temporary checkout (an empty runner executable) and runner root (the secret
/// present): Windows, pwsh and claude on PATH, the build slot and the foreground run recorded.
/// </summary>
internal sealed class PhoneHomeStartStage : IDisposable
{
    private readonly NightlyFixture _fixture = NightlyFixture.Create("c1744g3-start");

    public PhoneHomeStartStage()
    {
        var bin = _fixture.PathOf("checkout", "src", "Antiphon.SessionRunner", "bin", "Debug", "net9.0");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "Antiphon.SessionRunner.exe"), "");
        Directory.CreateDirectory(Path.Combine(RunnerRoot, "secrets"));
        File.WriteAllText(Path.Combine(RunnerRoot, "secrets", "phone-home"), "offline fixture");
    }

    public string Checkout => _fixture.PathOf("checkout");
    public string RunnerRoot => _fixture.PathOf("runner");
    public string Home => _fixture.PathOf("home");
    public string PwshPath => _fixture.PathOf("tools", "pwsh.exe");
    public string ClaudePath => _fixture.PathOf("tools", "claude.exe");
    public bool Windows { get; init; } = true;
    public string? Version { get; init; } = "1.0.0+unknown";
    public int Exit { get; init; }
    public int BuildExit { get; init; }
    public FakeGit Git { get; } = new FakeGit("0123456789abcdef0123456789abcdef01234567\n");
    public Dictionary<string, string> Vars { get; } = [];
    public List<BuildSlotOptions> Builds { get; } = [];
    public List<PhoneHomeRunnerProcess> Started { get; } = [];

    public (int Exit, string Text) Run(params string[] arguments)
    {
        var output = new StringWriter();
        var host = new NightlyHost
        {
            Clock = new FakeTimeProvider(NightlyFixture.DefaultNow), Git = Git.Run, Launcher = new RecordingLauncher(), Processes = new FakeProcessTable(),
            Probe = new FakeHostProbe(), Out = output, Error = output, Trace = TextWriter.Null, Variables = name => Vars.GetValueOrDefault(name)!,
        };
        var machine = new PhoneHomeRunnerMachine(new FileSystem(), Windows, name => name == "pwsh" ? PwshPath : name == "claude" ? ClaudePath : null, Home,
            (options, capture) =>
            {
                Builds.Add(options);
                return BuildExit;
            },
            _ => Version, start =>
            {
                Started.Add(start);
                return Exit;
            });
        var exit = PhoneHomeRunnerStart.Run(PhoneHomeRunnerStartOptions.Parse(arguments, Checkout), host, machine);
        return (exit, output.ToString());
    }

    public void Dispose() => _fixture.Dispose();
}
