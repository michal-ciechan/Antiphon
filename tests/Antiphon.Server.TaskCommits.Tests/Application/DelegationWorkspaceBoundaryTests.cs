using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Unit tests for the two pure pieces of delegation that carry the most weight: the path boundary
/// that decides where a delegate may run (a security control, since a task's directory is a
/// property of the TASK and can point at another repo), and the report shaping that decides how
/// much comes back to the caller.
/// </summary>
[Category("Unit")]
public class DelegationWorkspaceBoundaryTests
{
    [Test]
    public void directory_inside_an_allowed_root_is_within_it()
    {
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src", "antiphon", "server"),
            Path.Combine("C:", "src")).ShouldBeTrue();
    }

    [Test]
    public void a_root_contains_itself()
    {
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src"), Path.Combine("C:", "src")).ShouldBeTrue();
    }

    [Test]
    public void a_sibling_sharing_a_name_prefix_is_not_inside_the_root()
    {
        // The bug a naive StartsWith would ship: "C:\src\antiphon-evil" is NOT under
        // "C:\src\antiphon". Without the separator check this is how a delegate escapes its root.
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src", "antiphon-evil"),
            Path.Combine("C:", "src", "antiphon")).ShouldBeFalse();
    }

    [Test]
    public void a_parent_directory_is_not_inside_its_child()
    {
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src"),
            Path.Combine("C:", "src", "antiphon")).ShouldBeFalse();
    }

    [Test]
    public void a_traversal_escape_is_resolved_before_comparison()
    {
        // "C:\src\antiphon\..\..\Windows" normalises to "C:\Windows", which is outside the root.
        var traversal = Path.Combine("C:", "src", "antiphon", "..", "..", "Windows");

        DelegationWorkspaceResolver.IsWithinRoot(traversal, Path.Combine("C:", "src")).ShouldBeFalse();
    }

    [Test]
    public void a_trailing_separator_on_the_root_does_not_change_the_answer()
    {
        var candidate = Path.Combine("C:", "src", "antiphon");

        DelegationWorkspaceResolver.IsWithinRoot(candidate, "C:" + Path.DirectorySeparatorChar + "src" + Path.DirectorySeparatorChar)
            .ShouldBeTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public void an_empty_root_never_matches(string root)
    {
        DelegationWorkspaceResolver.IsWithinRoot(Path.Combine("C:", "src"), root).ShouldBeFalse();
    }

    [Test]
    public async Task a_directory_outside_every_allowed_root_is_rejected()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None));

            ex.Message.ShouldContain("outside the allowed roots");
        }
        finally
        {
            parent.Delete(true);
            stranger.Delete(true);
        }
    }

    [Test]
    public async Task the_callers_own_directory_is_always_allowed_even_with_no_roots_configured()
    {
        // The inherit case must keep working out of the box — otherwise delegation is unusable
        // until someone configures AllowedRoots.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        try
        {
            var resolved = await resolver.ResolveAsync(null, parent.FullName, [], CancellationToken.None);

            resolved.WorkingDirectory.ShouldBe(parent.FullName);
        }
        finally
        {
            parent.Delete(true);
        }
    }

    [Test]
    public async Task an_explicitly_allowed_root_permits_a_directory_in_another_repo()
    {
        // The cross-repo case: the whole point of the task carrying its own directory.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var otherRoot = Directory.CreateTempSubdirectory("antiphon-otherroot");
        var otherRepo = Directory.CreateDirectory(Path.Combine(otherRoot.FullName, "some-repo"));
        try
        {
            var resolved = await resolver.ResolveAsync(
                otherRepo.FullName, parent.FullName, [otherRoot.FullName], CancellationToken.None);

            resolved.WorkingDirectory.ShouldBe(otherRepo.FullName);
        }
        finally
        {
            parent.Delete(true);
            otherRoot.Delete(true);
        }
    }

    [Test]
    public async Task a_directory_that_does_not_exist_is_rejected_before_anything_launches()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        try
        {
            var missing = Path.Combine(parent.FullName, "no-such-dir");

            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(missing, parent.FullName, [parent.FullName], CancellationToken.None));

            ex.Message.ShouldContain("does not exist");
        }
        finally
        {
            parent.Delete(true);
        }
    }

    [Test]
    public async Task a_caller_with_no_directory_of_its_own_is_told_it_inherits_nothing()
    {
        // CARD-0020 S1: an EMPTY parentDirectory is exactly the token-less caller. It used to be the
        // server process's own cwd, so this branch was unreachable and the refusal never had to say
        // anything useful.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());

        var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
            () => resolver.ResolveAsync(null, string.Empty, [], CancellationToken.None));

        ex.Message.ShouldContain("none to inherit");
        ex.Message.ShouldContain("X-Antiphon-Task-Token");
    }

    [Test]
    public async Task an_outside_root_rejection_says_why_a_token_less_caller_has_no_root()
    {
        // The live 422 read "Add it to Delegation:AllowedRoots to permit it" and nothing else, which
        // an agent reads as "your path is wrong" — and the fix it suggests is editing a security
        // boundary the caller may not need to touch.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, string.Empty, [], CancellationToken.None));

            ex.Message.ShouldContain("outside the allowed roots");
            ex.Message.ShouldContain("inherits NOTHING");
        }
        finally
        {
            stranger.Delete(true);
        }
    }

    [Test]
    public async Task an_outside_root_rejection_stays_short_for_a_caller_that_does_have_a_root()
    {
        // The token path is unchanged: it HAS a tree of its own, so the AllowedRoots advice is the
        // whole story and the extra paragraph would be noise.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None));

            ex.Message.ShouldContain("outside the allowed roots");
            ex.Message.ShouldNotContain("inherits NOTHING");
        }
        finally
        {
            parent.Delete(true);
            stranger.Delete(true);
        }
    }

    // ---- CARD-0440: registered project paths as roots -------------------------------------

    [Test]
    public async Task C0440_a_registered_project_path_admits_a_directory_inside_it()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var project = Directory.CreateTempSubdirectory("antiphon-project");
        var inside = Directory.CreateDirectory(Path.Combine(project.FullName, "src"));
        try
        {
            var resolved = await resolver.ResolveAsync(
                inside.FullName, parent.FullName, [], CancellationToken.None, [project.FullName]);

            resolved.WorkingDirectory.ShouldBe(inside.FullName);
        }
        finally
        {
            parent.Delete(true);
            project.Delete(true);
        }
    }

    [Test]
    public async Task C0440_a_project_path_does_not_admit_a_name_prefix_sibling_or_a_traversal()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var outer = Directory.CreateTempSubdirectory("antiphon-outer");
        var project = Directory.CreateDirectory(Path.Combine(outer.FullName, "repo"));
        var sibling = Directory.CreateDirectory(Path.Combine(outer.FullName, "repo-evil"));
        try
        {
            foreach (var target in new[] { sibling.FullName, Path.Combine(project.FullName, "..", "repo-evil") })
            {
                var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                    () => resolver.ResolveAsync(target, string.Empty, [], CancellationToken.None, [project.FullName]));
                ex.Message.ShouldContain("outside the allowed roots");
            }
        }
        finally
        {
            outer.Delete(true);
        }
    }

    [Test]
    public async Task C0440_a_link_inside_a_project_path_does_not_lead_out_of_it()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var project = Directory.CreateTempSubdirectory("antiphon-project");
        var elsewhere = Directory.CreateTempSubdirectory("antiphon-elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere.FullName, "deeper"));
        var link = Path.Combine(project.FullName, "escape");
        try
        {
            try { Directory.CreateSymbolicLink(link, elsewhere.FullName); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Skip.Test("this account cannot create a directory link: " + ex.Message);
            }

            foreach (var target in new[] { link, Path.Combine(link, "deeper") })
            {
                var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                    () => resolver.ResolveAsync(target, string.Empty, [], CancellationToken.None, [project.FullName]));
                ex.Message.ShouldContain("outside the allowed roots");
            }
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            project.Delete(true);
            elsewhere.Delete(true);
        }
    }

    [Test]
    public void C0440_an_empty_relative_or_missing_project_path_adds_nothing()
    {
        var project = Directory.CreateTempSubdirectory("antiphon-project");
        try
        {
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, project.FullName);
            var missing = Path.Combine(project.FullName, "no-such-dir");

            DelegationWorkspaceResolver.UsableProjectRoots(["", "   ", relative, missing, project.FullName])
                .ShouldBe([project.FullName]);
            DelegationWorkspaceResolver.UsableProjectRoots(null).ShouldBeEmpty();
        }
        finally
        {
            project.Delete(true);
        }
    }

    [Test]
    public async Task C0440_the_refusal_names_both_ways_to_allow_a_folder_unless_the_caller_gets_no_project_paths()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var eligible = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None, []));
            eligible.Message.ShouldContain("Delegation:AllowedRoots");
            eligible.Message.ShouldContain("register an unarchived project whose local repository path contains it");

            var capability = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None, null));
            capability.Message.ShouldContain("Delegation:AllowedRoots");
            capability.Message.ShouldNotContain("register");
        }
        finally
        {
            parent.Delete(true);
            stranger.Delete(true);
        }
    }

    internal static Microsoft.Extensions.Logging.ILogger<T> NullLoggerFor<T>() =>
        Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;
}
