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
/// Windows, a shell script elsewhere) that prints recorded events and answers <c>--version</c>: the answer is parsed
/// by the profile's parser and the result carries the profile name and the reported version. The Grok fixture also
/// copies the <c>--prompt-file</c> bytes. It does not prove that grok 1.0.41 honors <c>dontAsk</c>.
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

    [Test]
    public async Task A_grok_profile_runs_its_executable_with_permission_mode_dontAsk()
    {
        var directory = Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var command = WriteFakeGrok(directory);
            var settings = new ReviewAgentSettings();
            settings.Cli.Profiles["grok"] = new ReviewCliProfileSettings { Command = command };
            var cli = new ClaudeCliProcess(Options.Create(settings), NullLogger<ClaudeCliProcess>.Instance);
            var request = new ClaudeCliRequest("ping", "grok-4.6", ["Read", "Grep", "Glob"], directory, TimeSpan.FromMinutes(1), "grok");

            var result = await cli.RunAsync(request, CancellationToken.None);
            var again = await cli.RunAsync(request, CancellationToken.None);

            result.ShouldBe(new ClaudeCliResult("pong", "grok-4.6", 3, 1, 0m, "grok", "1.0.41") { Models = result.Models });
            result.Models.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new ClaudeCliModelUsage("grok-4.6", 3, 1, 0, 0));
            again.CliName.ShouldBe("grok");
            again.CliVersion.ShouldBe("1.0.41");
            again.Text.ShouldBe("pong");
            again.InputTokens.ShouldBe(3);
            again.OutputTokens.ShouldBe(1);
            again.CostUsd.ShouldBe(0m);
            File.ReadAllLines(Path.Combine(directory, "calls.txt")).Count(l => l.Trim() == "version").ShouldBe(1,
                "the version is read once per command");

            var argv = File.ReadAllLines(Path.Combine(directory, "argv.txt"));
            argv[0].ShouldBe("--prompt-file");
            File.ReadAllText(Path.Combine(directory, "prompt-copy.txt")).ShouldBe("ping");
            argv.Skip(2).ShouldBe([
                "--output-format", "streaming-json",
                "--cwd", directory,
                "--permission-mode", "dontAsk",
                "--no-subagents",
                "--disable-web-search",
                "--model", "grok-4.6"]);
            argv.ShouldNotContain("ping");
            argv.ShouldNotContain("-p");
            argv.ShouldNotContain("--sandbox");
            argv.ShouldNotContain("--tools");
            argv.ShouldNotContain("--always-approve");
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

    private static string WriteFakeGrok(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "events.jsonl"),
            "{\"type\":\"text\",\"data\":\"pong\"}\n{\"type\":\"end\",\"usage\":{\"input_tokens\":3,\"output_tokens\":1}}\n");
        if (OperatingSystem.IsWindows())
        {
            var batch = Path.Combine(directory, "fake-grok.cmd");
            File.WriteAllText(batch, FakeGrokBatch());
            return batch;
        }

        var script = Path.Combine(directory, "fake-grok");
        File.WriteAllText(script, string.Join("\n",
            "#!/bin/sh",
            "here=$(CDPATH= cd -- \"$(dirname \"$0\")\" && pwd)",
            "if [ \"$1\" = \"--version\" ]; then echo version >> \"$here/calls.txt\"; echo 'grok 1.0.41 (4220f3b224a6) [stable]'; exit 0; fi",
            ": > \"$here/argv.txt\"",
            "next=0",
            "for arg in \"$@\"; do",
            "  printf '%s\\n' \"$arg\" >> \"$here/argv.txt\"",
            "  if [ \"$next\" -eq 1 ]; then cp \"$arg\" \"$here/prompt-copy.txt\"; next=0;",
            "  elif [ \"$arg\" = \"--prompt-file\" ]; then next=1; fi",
            "done",
            "cat \"$here/events.jsonl\"",
            ""));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    /// <summary>
    /// rc 10c0fae6 (group 132): cmd.exe's <c>shift</c> also shifts <c>%0</c>, so a <c>%~dp0</c> read in or after the
    /// <c>shift</c> loop is the folder of the previous argument, not the batch file's. The prompt file path sent the
    /// <c>--output-format</c> line to %TEMP% and the <c>--cwd</c> value sent <c>--permission-mode</c> to its parent.
    /// Runs on every platform because the batch file itself only runs on Windows.
    /// </summary>
    [Test]
    public void The_windows_fake_grok_reads_its_own_folder_only_before_its_shift_loop()
    {
        var lines = FakeGrokBatch().Split("\r\n");
        var loop = Array.IndexOf(lines, ":loop");
        loop.ShouldBeGreaterThan(0);
        lines.ShouldContain("shift");
        lines.Skip(loop).Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, "%~?[a-z]*0")).ShouldBeEmpty(
            "after a shift %0 names the previous argument, so the batch file's folder must be captured before the loop");
    }

    // No parenthesized if. cmd.exe expands %1 when the block is parsed, and a ) in a
    // temp path closes the block, so the loop stops before --no-subagents and --disable-web-search.
    // HERE is read before the loop: each shift also shifts %0, so a later %~dp0 is the previous argument's folder.
    private static string FakeGrokBatch() => string.Join("\r\n",
        "@echo off",
        "setlocal EnableExtensions DisableDelayedExpansion",
        "set \"HERE=%~dp0\"",
        "if \"%~1\"==\"--version\" goto version",
        "break>\"%HERE%argv.txt\"",
        "set \"NEXTPROMPT=\"",
        ":loop",
        "if \"%~1\"==\"\" goto done",
        ">>\"%HERE%argv.txt\" echo(%~1",
        "if not defined NEXTPROMPT goto flag",
        "copy /y \"%~1\" \"%HERE%prompt-copy.txt\" >nul",
        "set \"NEXTPROMPT=\"",
        "goto advance",
        ":flag",
        "if not \"%~1\"==\"--prompt-file\" goto advance",
        "set \"NEXTPROMPT=1\"",
        ":advance",
        "shift",
        "goto loop",
        ":version",
        "echo version>>\"%HERE%calls.txt\"",
        "echo grok 1.0.41 (4220f3b224a6) [stable]",
        "exit /b 0",
        ":done",
        "type \"%HERE%events.jsonl\"",
        "exit /b 0",
        "");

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
