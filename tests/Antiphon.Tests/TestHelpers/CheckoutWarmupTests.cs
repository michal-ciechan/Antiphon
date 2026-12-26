using Antiphon.IO.ReadThrough;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The checkout warm-up starts only for runs that select a repository invariant, and CheckoutText reads through the same
// process-wide cache it fills.
[Category("Unit")]
public sealed class CheckoutWarmupTests
{
    private static readonly (string? Namespace, IReadOnlyList<string> Categories)[] Tests =
    [
        ("Antiphon.Tests.Application", ["Unit"]),
        ("Antiphon.Tests.Invariants", ["Integration", "RepositoryInvariant"]),
        ("Antiphon.Tests.Scripts", ["Integration"]),
    ];

    [Test]
    public void A_run_that_selects_a_repository_invariant_is_warmed()
    {
        CheckoutWarmup.Selects(Tests, "/*/*.Invariants/*/*").ShouldBeTrue("the invariant row");
        CheckoutWarmup.Selects(Tests, "/*/*/*/*[Category=Integration]").ShouldBeTrue("a category that holds an invariant");
        CheckoutWarmup.Selects(Tests, "/*/*/ExpectedPlatformSkipRosterInvariantTests/*").ShouldBeTrue("TUnit already narrowed the list by name");
        CheckoutWarmup.Selects(Tests, null).ShouldBeTrue("no filter");
    }

    [Test]
    public void A_run_without_one_reads_nothing_ahead()
    {
        CheckoutWarmup.Selects(Tests, "/*/*.Application/*/*").ShouldBeFalse();
        CheckoutWarmup.Selects(Tests, "/*/*/*/*[Category=Unit]").ShouldBeFalse();
        CheckoutWarmup.Selects(Tests.Take(1), null).ShouldBeFalse();
        CheckoutWarmup.Selects([], null).ShouldBeFalse();
    }

    [Test]
    public void A_failed_warmup_listing_is_read_again_and_only_success_is_shared()
    {
        var listing = new TrackedCheckout.Listing();
        var reads = 0;
        string[] Read() => ++reads == 1 ? throw new TimeoutException("slow listing") : ["server/Program.cs"];

        Should.Throw<TimeoutException>(() => listing.Get(Read));
        listing.Get(Read).ShouldBe(new[] { "server/Program.cs" });
        listing.Get(Read).ShouldBe(new[] { "server/Program.cs" });
        reads.ShouldBe(2);
    }

    [Test]
    public void The_checkout_is_found_from_the_test_output()
    {
        var root = CheckoutWarmup.FindCheckout(AppContext.BaseDirectory);

        root.ShouldNotBeNull();
        File.Exists(Path.Combine(root, "Antiphon.sln")).ShouldBeTrue(root);
    }

    [Test]
    public void CheckoutText_reads_through_the_shared_cache()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var path = Path.Combine(root, "shared.cs");
            File.WriteAllText(path, "class Shared { }");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));

            var text = CheckoutText.Read(path);

            ReadThroughFileSystem.Shared.File.ReadAllText(path).ShouldBeSameAs(text);
            CheckoutText.ReadAll([path]).Single().ShouldBeSameAs(text);
            File.WriteAllText(path, "class Edited { }");
            CheckoutText.Read(path).ShouldBe("class Edited { }", "a rewrite is read again");
        }
        finally
        {
            ReadThroughFileSystem.Shared.Forget(Path.Combine(root, "shared.cs"));
            OwnedTempRoot.Release(root);
        }
    }
}
