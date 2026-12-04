using System.IO.Abstractions;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Integration")]
public sealed class DelegateWatchScriptTests
{
    private const string First = "da123456-1111-2222-3333-444444444444";
    private const string Second = "ab123456-1111-2222-3333-444444444444";
    private const string Prefix = "da123456";

    [Test]
    public void Reports_every_id_on_first_sight_including_already_finished_tasks()
    {
        using var watch = new Watch();
        var exit = watch.Run(id => id == Prefix ? Detail(First, "Succeeded") : Detail(Second, "Canceled"), Prefix, Second);

        exit.ShouldBe(0, watch.Error);
        watch.Requests.ShouldBe([Prefix, Second]);
        watch.Lines.Length.ShouldBe(2);
        watch.Lines[0].ShouldStartWith($"FIRST {First} Succeeded Code ");
        watch.Lines[1].ShouldStartWith($"FIRST {Second} Canceled Code ");
    }

    private static NightlyReportHttpResponse Detail(string id, string status) =>
        new(200, JsonSerializer.Serialize(new { summary = new { id, status, role = "Code", title = "Publish tests" } }));

    private sealed class Watch : IDisposable
    {
        private readonly NightlyFixture _fixture = NightlyFixture.Create("delegate-watch");
        private readonly FakeTimeProvider _clock = new(NightlyFixture.DefaultNow);
        private readonly StringWriter _output = new();
        private readonly StringWriter _error = new();

        public List<string> Requests { get; } = [];
        public string[] Lines => _output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        public string Error => _error.ToString();
        public string StatePath => _fixture.PathOf("watch.json");

        public int Run(Func<string, NightlyReportHttpResponse> respond, params string[] args)
        {
            Requests.Clear();
            _output.GetStringBuilder().Clear();
            _error.GetStringBuilder().Clear();
            var env = new DelegateCliEnvironment { Api = "http://delegate.test", WorkingDirectory = _fixture.Root };
            var host = new NightlyHost
            {
                Clock = _clock, Sleep = _clock.Advance, Git = new FakeGit().Run, Launcher = new RecordingLauncher(),
                Processes = new FakeProcessTable(), Probe = new FakeHostProbe(), Out = _output, Error = _error,
                Trace = TextWriter.Null,
            };
            NightlyReportHttp http = (method, url, headers, body) =>
            {
                method.ShouldBe("GET");
                body.ShouldBeNull();
                url.ShouldStartWith("http://delegate.test/api/agent-tasks/");
                var id = url["http://delegate.test/api/agent-tasks/".Length..];
                Requests.Add(id);
                return respond(id);
            };
            try
            {
                var options = DelegateCliOptions.Parse(["watch", "--state-file", StatePath, .. args], env);
                return DelegateCli.Run(options, host, new FileSystem(), http, http, null!);
            }
            catch (NightlyUsageException error)
            {
                _error.WriteLine(error.Message);
                return 2;
            }
        }

        public void Dispose()
        {
            _output.Dispose();
            _error.Dispose();
            _fixture.Dispose();
        }
    }
}
