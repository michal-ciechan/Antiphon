using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0619. A dispatch failure that is a validation refusal names the field that was refused.
/// The text fits the failure column after its prefix, and it does not carry a secret.
/// </summary>
[Category("Unit")]
public sealed class DispatchFailureTextTests
{
    [Test]
    public void Generic_validation_names_the_refused_field()
    {
        var ex = new ValidationException("baseRef", "Base ref '--upload-pack=calc' is not a selector.");

        var detail = Store().DispatchFailureDetail(ex);

        detail.ShouldContain("baseRef");
        detail.ShouldContain("'--upload-pack=calc'");
        detail.ShouldNotBe("One or more validation errors occurred.");
    }

    [Test]
    public void Capacity_label_names_the_refused_field()
    {
        var ex = new ValidationException("branch", "Explicit delegate branch must own the task identifier.");

        Store().CapacityFailureLabel(ex).ShouldContain("branch");
    }

    [Test]
    public void Message_that_already_names_the_selector_keeps_it_and_adds_the_field()
    {
        var error = "Base ref 'deadbeef' failed validation: it does not resolve to a commit. Dispatch does not fetch.";
        var ex = new ValidationException("baseRef", error, "worktree_base_ref_unresolved", error);

        var detail = DispatchFailureText.Detail(ex);

        detail.ShouldContain("deadbeef");
        detail.ShouldContain("Dispatch does not fetch");
        detail.ShouldContain("baseRef");
        detail.ShouldContain("validation");
    }

    [Test]
    public void Wrapped_validation_names_the_field()
    {
        var ex = new InvalidOperationException(
            "prep failed",
            new ValidationException("repoPath", "Path must be a git working tree."));

        var detail = DispatchFailureText.Detail(ex);

        detail.ShouldContain("repoPath");
        detail.ShouldContain("Path must be a git working tree.");
    }

    [Test]
    public void Several_fields_are_all_named()
    {
        var ex = new ValidationException(new Dictionary<string, string[]>
        {
            ["baseRef"] = ["empty"],
            ["branch"] = ["must own the task"],
        });

        var detail = DispatchFailureText.Detail(ex);

        detail.ShouldContain("baseRef: empty");
        detail.ShouldContain("branch: must own the task");
    }

    [Test]
    public void A_secret_in_the_field_error_is_not_copied()
    {
        var ex = new ValidationException("token", "refused sk-abcdefghijklmnop");

        var detail = DispatchFailureText.Detail(ex);

        detail.ShouldContain("token");
        detail.ShouldNotContain("sk-abcdefghijklmnop");
        detail.ShouldContain("sk-***");
    }

    [Test]
    public void Field_text_fits_the_detail_budget()
    {
        var ex = new ValidationException("baseRef", new string('x', 10_000));

        var detail = DispatchFailureText.Detail(ex);

        detail.Length.ShouldBe(DispatchFailureText.DetailBudget);
        detail.ShouldEndWith("…");
        detail.ShouldContain("baseRef");
    }

    [Test]
    public void Detail_budget_leaves_room_for_the_admission_prefixes()
    {
        var exhausted = $"Dispatch database retry limit reached after {AgentTaskDispatcher.AdmissionDatabaseAttemptLimit} attempts: ";
        var beforeSession = "Dispatch failed before a session existed: ";

        (exhausted.Length + DispatchFailureText.DetailBudget).ShouldBeLessThanOrEqualTo(DispatchFailureText.FailureColumn);
        (beforeSession.Length + DispatchFailureText.DetailBudget).ShouldBeLessThanOrEqualTo(DispatchFailureText.FailureColumn);
        exhausted.Length.ShouldBeGreaterThanOrEqualTo(beforeSession.Length);
    }

    [Test]
    public void A_nul_in_the_field_error_does_not_survive()
    {
        var detail = DispatchFailureText.Detail(new ValidationException("baseRef", "bad\0selector"));

        detail.ShouldNotContain("\0");
        detail.ShouldContain("baseRef");
        detail.ShouldContain("bad\uFFFDselector");
    }

    [Test]
    public void An_ordinary_exception_keeps_its_message()
    {
        DispatchFailureText.Detail(new InvalidOperationException("not a git repo")).ShouldBe("not a git repo");
        Store().DispatchFailureDetail(new InvalidOperationException("not a git repo")).ShouldBe("not a git repo");
    }

    private static AgentTaskDispatcherStore Store() => new(
        null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
        null!, null!, null!, null!, null!, null!, null!);
}
