using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class RunnerDefaultSettingsUnitTests
{
    [Test]
    public Task Invalid_targets_kinds_and_missing_fields_leave_state_unchanged() =>
        RunnerDefaultSettingsTests.Invalid_targets_kinds_and_missing_fields_leave_state_unchangedAsync();

    [Test]
    public Task Aliases_clears_and_noop_have_distinct_semantics() =>
        RunnerDefaultSettingsTests.Aliases_clears_and_noop_have_distinct_semanticsAsync();

    [Test]
    public Task Human_protection_and_caller_attribution_are_enforced() =>
        RunnerDefaultSettingsTests.Human_protection_and_caller_attribution_are_enforcedAsync();
}
