using Antiphon.Server.Application.Services;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0491 V-2. The composer box row decides. The footer is not a prompt.
/// CARD-2390: Grok 1.0.92 draws the box with square corners; it reads the same as the rounded 1.0.41 box.
/// </summary>
[Category("Unit")]
public sealed class GrokComposerScreenTests
{
    [Test]
    [Arguments("empty-measured", GrokComposerState.Empty)]
    [Arguments("empty-trailing-spaces", GrokComposerState.Empty)]
    [Arguments("draft-ascii", GrokComposerState.Draft)]
    [Arguments("draft-marker", GrokComposerState.Draft)]
    [Arguments("null-screen", GrokComposerState.Unreadable)]
    [Arguments("blank-screen", GrokComposerState.Unreadable)]
    [Arguments("overlay-no-prompt", GrokComposerState.Unreadable)]
    [Arguments("prompt-not-last", GrokComposerState.Unreadable)]
    [Arguments("square-empty-1.0.92", GrokComposerState.Empty)]
    [Arguments("square-draft-1.0.92", GrokComposerState.Draft)]
    [Arguments("square-prompt-not-last-1.0.92", GrokComposerState.Unreadable)]
    [Arguments("linux-empty-1.0.41", GrokComposerState.Empty)]
    [Arguments("linux-draft-1.0.41", GrokComposerState.Draft)]
    [Arguments("linux-draft-of-two-lines", GrokComposerState.Unreadable)]
    [Arguments("linux-shell-command", GrokComposerState.Empty)]
    [Arguments("linux-shell-command-without-tasks", GrokComposerState.Empty)]
    [Arguments("linux-shell-command-draft", GrokComposerState.Draft)]
    [Arguments("working-1.0.41", GrokComposerState.Empty)]
    [Arguments("working-queue-hint", GrokComposerState.Empty)]
    [Arguments("working-queue-hint-draft", GrokComposerState.Draft)]
    public void C0491_ClassifiesTheComposer(string arm, GrokComposerState expected)
    {
        GrokComposerScreen.Classify(Screen(arm)).ShouldBe(expected, arm);
    }

    private static string? Screen(string arm) => arm switch
    {
        "empty-measured" => Fixture(),
        "empty-trailing-spaces" => WithPrompt(Fixture(), "   "),
        "draft-ascii" => WithPrompt(Fixture(), "GK-DRAFT"),
        "draft-marker" => WithPrompt(Fixture(), "[antiphon-task:"),
        "null-screen" => null,
        "blank-screen" => " \n\t\n",
        "overlay-no-prompt" => "Tasks\n  1. running\n  Esc to close\n",
        "prompt-not-last" => Fixture() + "\nstill on screen\n",
        "square-empty-1.0.92" => SquareFixture(),
        "square-draft-1.0.92" => WithPrompt(SquareFixture(), "GK-DRAFT"),
        "square-prompt-not-last-1.0.92" => SquareFixture() + "\nstill on screen\n",
        "linux-empty-1.0.41" => GrokScreens.LinuxEmpty(),
        "linux-draft-1.0.41" => GrokScreens.LinuxEmpty().Replace("\u276f         ", "\u276f GK-DRAFT"),
        "linux-draft-of-two-lines" => GrokScreens.LinuxDraftOfTwoLines(),
        "linux-shell-command" => GrokScreens.LinuxShellCommand(),
        "linux-shell-command-without-tasks" => GrokScreens.LinuxShellCommand("without-tasks"),
        "linux-shell-command-draft" => GrokScreens.LinuxShellCommand("draft"),
        "working-1.0.41" => GrokScreens.Working(),
        "working-queue-hint" => Fixture().Replace(GrokScreens.IdleHint, GrokScreens.QueueHint),
        "working-queue-hint-draft" => WithPrompt(Fixture(), "GK-DRAFT").Replace(GrokScreens.IdleHint, GrokScreens.QueueHint),
        _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, "unmapped composer row"),
    };

    private static string Fixture() =>
        File.ReadAllText(Path.Combine(
            DockerStackDocuments.RepoRoot, "tests", "Antiphon.Tests", "Fixtures", "grok-empty-composer.txt"));

    private static string SquareFixture() =>
        File.ReadAllText(Path.Combine(
            DockerStackDocuments.RepoRoot, "tests", "Antiphon.Tests", "Agents", "Fixtures", "grok-1.0.92",
            "windows-dashboard-120x30.txt"));

    private static string WithPrompt(string screen, string body)
    {
        var lines = screen.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var box = lines[i].IndexOf('\u2502');
            if (box < 0)
                continue;
            var cursor = box + 1;
            while (cursor < lines[i].Length && lines[i][cursor] == ' ')
                cursor++;
            if (cursor >= lines[i].Length || lines[i][cursor] != '>')
                continue;
            var close = lines[i].LastIndexOf('\u2502');
            lines[i] = lines[i][..(cursor + 1)] + " " + body + " " + lines[i][close..];
            break;
        }

        return string.Join('\n', lines);
    }
}
