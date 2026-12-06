using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #120: <see cref="ClaudeCliProcess"/> runs a CLI profile end to end against a fake executable (a batch file on
/// Windows, a shell script elsewhere) that prints recorded <c>codex exec --json</c> events and answers <c>--version</c>:
/// the answer is parsed by the profile's parser and the result carries the profile name and the reported version.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ReviewCliProfileProcessTests
{
    private const string Events = """
        {"type":"thread.started","thread_id":"01a21d07-2f88-7e43-ae73-9e82362e42a1"}
        {"type":"turn.started"}
        {"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"pong"}}
        {"type":"turn.completed","usage":{"input_tokens":120,"cached_input_tokens":100,"output_tokens":4}}
        """;

    [Test]
    public async Task A_codex_profile_runs_its_executable_parses_the_events_and_records_the_version()
    {
        var directory = Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var command = WriteFakeCodex(directory);
            var settings = new ReviewAgentSettings();
            settings.Cli.Profiles["codex"] = new ReviewCliProfileSettings { Command = command };
            var cli = new ClaudeCliProcess(Options.Create(settings), NullLogger<ClaudeCliProcess>.Instance);
            var lines = new List<string>();
            var request = new ClaudeCliRequest("ping", "gpt-5.6-mini", [], directory, TimeSpan.FromMinutes(1), "codex")
            {
                CaptureEventLineAsync = line =>
                {
                    lines.Add(line);
                    return Task.CompletedTask;
                },
            };

            var result = await cli.RunAsync(request, CancellationToken.None);
            var again = await cli.RunAsync(request with { CaptureEventLineAsync = null }, CancellationToken.None);

            result.ShouldBe(new ClaudeCliResult("pong", "gpt-5.6-mini", 120, 4, 0m, "codex", "0.172.0") { Models = result.Models });
            result.Models.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new ClaudeCliModelUsage("gpt-5.6-mini", 20, 4, 100, 0),
                "GitHub #152: the token split a price table prices");
            again.CliVersion.ShouldBe("0.172.0");
            lines.ShouldBe(Events.ReplaceLineEndings("\n").Split('\n'));
            File.ReadAllLines(Path.Combine(directory, "calls.txt")).Count(l => l.Trim() == "version").ShouldBe(1,
                "the version is read once per command");
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string WriteFakeCodex(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "events.jsonl"), Events.ReplaceLineEndings("\n") + "\n");
        if (OperatingSystem.IsWindows())
        {
            var batch = Path.Combine(directory, "fake-codex.cmd");
            File.WriteAllText(batch, string.Join("\r\n",
                "@echo off",
                "if \"%~1\"==\"--version\" (",
                "  echo version>>\"%~dp0calls.txt\"",
                "  echo codex-cli 0.172.0",
                "  exit /b 0",
                ")",
                "echo exec>>\"%~dp0calls.txt\"",
                "type \"%~dp0events.jsonl\"",
                "exit /b 0",
                ""));
            return batch;
        }

        var script = Path.Combine(directory, "fake-codex");
        File.WriteAllText(script, string.Join("\n",
            "#!/bin/sh",
            "here=$(dirname \"$0\")",
            "if [ \"$1\" = \"--version\" ]; then echo version >> \"$here/calls.txt\"; echo 'codex-cli 0.172.0'; exit 0; fi",
            "echo exec >> \"$here/calls.txt\"",
            "cat > /dev/null",
            "cat \"$here/events.jsonl\"",
            ""));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }
}
