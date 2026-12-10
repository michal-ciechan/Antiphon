using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// CARD-2402 repair: <see cref="ClaudeBlockingPromptDetector.TryAnswerDetailedAsync"/> is the
/// generic answerer. The bypass warning's affirmative key is Enter, and Enter on the default
/// highlight is "No, exit". Trust keeps its existing answer; effort stays withheld.
/// </summary>
[Category("Unit")]
public class ClaudeGenericAnswererTests
{
    private const string Ready = """
        >
        ? for shortcuts
        """;

    private const string NumberedTrust = """
        Quick safety check: Is this a project you created or one you trust?
        ❯ 1. Yes, I trust this folder
          2. No, exit
        Enter to confirm · Esc to cancel
        """;

    [Test]
    public async Task C2402_GenericAnswerer_writes_nothing_for_the_bypass_warning()
    {
        var trust = new KeyedScreen(NumberedTrust, clearOn: "1", thenShowing: Ready);
        var trustPrompt = ClaudeBlockingPromptDetector.Detect(trust.Screen)!;
        trustPrompt.Kind.ShouldBe(ClaudeBlockingPromptKind.TrustFolder);
        var trustAnswer = await ClaudeBlockingPromptDetector.TryAnswerDetailedAsync(
            trust.SnapshotAsync, trust.WriteAsync, trustPrompt, TimeSpan.FromSeconds(2));
        trustAnswer.Cleared.ShouldBeTrue(trust.Evidence);
        trust.Inputs.ShouldBe(["1"], "a Trust prompt must still be answered as before");

        var effort = new EffortTestScreen();
        var effortPrompt = ClaudeBlockingPromptDetector.Detect(effort.Screen)!;
        effortPrompt.Kind.ShouldBe(ClaudeBlockingPromptKind.EffortChoice);
        var effortAnswer = await ClaudeBlockingPromptDetector.TryAnswerDetailedAsync(
            effort.SnapshotAsync, effort.WriteAsync, effortPrompt, TimeSpan.FromMilliseconds(100));
        effortAnswer.Cleared.ShouldBeFalse();
        effort.Writes.ShouldBeEmpty("an Effort prompt must still be answered as before");

        var bypass = new KeyedScreen(BypassPermissionsFixture.Screen(), clearOn: null, thenShowing: Ready);
        var prompt = ClaudeBlockingPromptDetector.Detect(bypass.Screen)!;
        prompt.Kind.ShouldBe(ClaudeBlockingPromptKind.BypassPermissionsWarning);
        prompt.AffirmativeKey.ShouldBe("\r");
        var answer = await ClaudeBlockingPromptDetector.TryAnswerDetailedAsync(
            bypass.SnapshotAsync, bypass.WriteAsync, prompt, TimeSpan.FromMilliseconds(200));
        answer.Cleared.ShouldBeFalse();
        bypass.Inputs.ShouldBeEmpty("the generic answerer must write NOTHING for the bypass warning");
        answer.Detail.ShouldContain("nothing typed");
    }

    /// <summary>Clears only when the expected key arrives. A null key never clears.</summary>
    private sealed class KeyedScreen
    {
        private string _screen;
        private readonly string? _clearOn;
        private readonly string _thenShowing;

        public KeyedScreen(string screen, string? clearOn, string thenShowing)
        {
            _screen = screen;
            _clearOn = clearOn;
            _thenShowing = thenShowing;
        }

        public string Screen => _screen;
        public List<string> Inputs { get; } = [];
        public string Evidence => "inputs=[" + string.Join(",", Inputs.Select(ClaudeTrustDialogKeys.Name)) + "]\n" + _screen;

        public Task<string> SnapshotAsync(CancellationToken ct) => Task.FromResult(_screen);

        public Task WriteAsync(string input, CancellationToken ct)
        {
            Inputs.Add(input);
            if (_clearOn is not null && input == _clearOn)
                _screen = _thenShowing;
            return Task.CompletedTask;
        }
    }
}
