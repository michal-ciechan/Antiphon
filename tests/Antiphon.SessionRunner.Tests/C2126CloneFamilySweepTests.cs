using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C1677TempSweepTests;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2126. Four historical temp families, the 20 GiB ceiling, and the live-owner keep.
/// </summary>
[Category("Unit")]
[Timeout(60_000)] // Hang guard. Family matching is the deadline.
public sealed class C2126CloneFamilySweepTests
{
    private const string Land = "antiphon-d3005598-land.bIYSW6";
    private const string Card = "c2152-red-wt";

    [Test]
    public async Task four_families_match_measured_samples_and_reject_variants()
    {
        var families = RunnerTempSweep.RegisteredFamilies;
        families.ShouldContain(family => family.Id == "land-clone");
        families.ShouldContain(family => family.Id == "master-clone");
        families.ShouldContain(family => family.Id == "rc-checkout");
        families.ShouldContain(family => family.Id == "card-wt");
        families.Count.ShouldBe(24);

        (string Id, string Sample)[] measured =
        [
            ("land-clone", Land),
            ("master-clone", "antiphon-77ea6da9-master.zN4vha"),
            ("rc-checkout", "antiphon-rc25-9e44e4dd"),
            ("card-wt", Card),
        ];
        foreach (var (id, sample) in measured)
        {
            var family = families.Single(candidate => candidate.Id == id);
            family.Sample.ShouldBe(sample, id);
            family.Regex.IsMatch(sample).ShouldBeTrue(id);
            family.Regex.IsMatch(sample + "\n").ShouldBeFalse(id + " newline");
            family.Regex.IsMatch("x" + sample).ShouldBeFalse(id + " prefix");
            family.Regex.IsMatch(sample + "x").ShouldBeFalse(id + " suffix");
            family.MinAgeHours.ShouldBe(48, id);
            family.Producer.ShouldBeNull(id);
            family.Literal.ShouldBeNull(id);
            family.DefaultEnabled.ShouldBeTrue(id);
            var ceiling = family.GetType().GetProperty("InventoryCeiling");
            ceiling.ShouldNotBeNull(id);
            ceiling!.GetValue(family).ShouldBe(20L << 30, id);
        }

        families.Single(family => family.Id == "card-wt").Regex.IsMatch("c2152-red-blue-wt").ShouldBeFalse();
        families.Single(family => family.Id == "land-clone").Regex
            .IsMatch("antiphon-land-verify-" + new string('a', 32)).ShouldBeFalse();
        new TempSweepLimits().InventoryBytes.ShouldBe(1_073_741_824);
        foreach (var id in new[] { RunnerTempSweep.ClaudeScratch, RunnerTempSweep.DotnetSdkEmpty })
        {
            var family = families.Single(candidate => candidate.Id == id);
            family.Producer.ShouldBeNull(id);
            family.DefaultEnabled.ShouldBeFalse(id);
        }

        await Task.CompletedTask;
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 sends an evidence policy, which RunnerTempSweep refuses off Linux")]
    public async Task dry_run_would_remove_an_old_unheld_clone_and_leaves_the_directory(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var path = scratch.Entry(Land, TimeSpan.FromHours(49));
        var response = await scratch.Sweep(new TempSweepLimits(InventoryBytes: 100)).SweepAsync(
            Request(execute: false, liveOwners: Array.Empty<Guid>()), ct);

        var candidate = Single(response, Land);
        candidate.Verdict.ShouldBe(TempSweepCodes.WouldRemove, candidate.Reason);
        Directory.Exists(path).ShouldBeTrue();
        Directory.EnumerateFiles(path).Count().ShouldBe(3);
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 sends an evidence policy, which RunnerTempSweep refuses off Linux")]
    public async Task a_live_owner_prefix_is_kept_in_execute(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var path = scratch.Entry(Land, TimeSpan.FromHours(49));
        var owner = Guid.ParseExact("d3005598" + new string('0', 24), "N");
        owner.ToString("N").StartsWith("d3005598", StringComparison.Ordinal).ShouldBeTrue();

        var fitting = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: new[] { owner }), ct);
        KeptIntact(fitting, Land, "owner_not_terminal", path);

        var bounded = await scratch.Sweep().SweepAsync(
            Request(execute: true, liveOwners: new[] { owner }, maxBytes: 1), ct);
        KeptIntact(bounded, Land, "owner_not_terminal", path);
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 sends an evidence policy, which RunnerTempSweep refuses off Linux")]
    public async Task a_null_live_owner_list_keeps_the_clone(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var path = scratch.Entry(Land, TimeSpan.FromHours(49));
        var response = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: null), ct);
        KeptIntact(response, Land, "owner_not_terminal", path);
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 sends an evidence policy, which RunnerTempSweep refuses off Linux")]
    public async Task an_open_holder_is_kept(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var path = scratch.Entry(Land, TimeSpan.FromHours(49));
        scratch.Holders.Next = _ => new HolderScan(true, [new WorkspaceSlotHolder(4242, "fixture", "fd")]);
        var response = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: Array.Empty<Guid>()), ct);
        KeptIntact(response, Land, TempSweepCodes.LiveProcess, path);
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 sends an evidence policy, which RunnerTempSweep refuses off Linux")]
    public async Task a_clone_younger_than_48_hours_is_kept(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var path = scratch.Entry(Land, TimeSpan.FromHours(47));
        var response = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: Array.Empty<Guid>()), ct);
        KeptIntact(response, Land, TempSweepCodes.TooYoung, path);
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 sends an evidence policy, which RunnerTempSweep refuses off Linux")]
    public async Task denied_symlink_and_unknown_names_are_not_removed(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var denied = scratch.Entry("antiphon-pty-hosts", TimeSpan.FromHours(49));
        var prefixed = scratch.Entry("antiphon-pty-probe", TimeSpan.FromHours(49));
        var unknown = scratch.Entry("antiphon-not-a-clone", TimeSpan.FromHours(49));
        var target = scratch.Root + "/outside";
        Directory.CreateDirectory(target);
        File.WriteAllText(target + "/keep.txt", "keep");
        var link = "antiphon-77ea6da9-master.zN4vha";
        Directory.CreateSymbolicLink(scratch.Tmp + "/" + link, target);

        var response = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: Array.Empty<Guid>()), ct);

        response.Candidates.ShouldNotContain(candidate => candidate.Name == "antiphon-pty-hosts");
        response.Candidates.ShouldNotContain(candidate => candidate.Name == "antiphon-pty-probe");
        response.Candidates.ShouldNotContain(candidate => candidate.Name == "antiphon-not-a-clone");
        Directory.Exists(denied).ShouldBeTrue();
        Directory.Exists(prefixed).ShouldBeTrue();
        Directory.Exists(unknown).ShouldBeTrue();
        var symlink = Single(response, link);
        symlink.Verdict.ShouldBe(TempSweepCodes.Kept);
        symlink.Reason.ShouldBe(TempSweepCodes.Symlink);
        File.ReadAllText(target + "/keep.txt").ShouldBe("keep");
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 sends an evidence policy, which RunnerTempSweep refuses off Linux")]
    public async Task two_live_prefixes_and_card_wt_follow_the_owner_rule(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var landPath = scratch.Entry(Land, TimeSpan.FromHours(49));
        var first = Guid.ParseExact("d3005598" + new string('1', 24), "N");
        var second = Guid.ParseExact("d3005598" + new string('2', 24), "N");
        var kept = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: new[] { first, second }), ct);
        KeptIntact(kept, Land, "owner_not_terminal", landPath);

        var cardPath = scratch.Entry(Card, TimeSpan.FromHours(49));
        var dry = await scratch.Sweep().SweepAsync(Request(execute: false, liveOwners: Array.Empty<Guid>()), ct);
        var removed = Single(dry, Card);
        removed.Verdict.ShouldBe(TempSweepCodes.WouldRemove, removed.Reason);
        Directory.Exists(cardPath).ShouldBeTrue();

        scratch.Holders.Next = _ => new HolderScan(true, [new WorkspaceSlotHolder(7, "holder", "cwd")]);
        var held = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: Array.Empty<Guid>()), ct);
        KeptIntact(held, Card, TempSweepCodes.LiveProcess, cardPath);

        scratch.Holders.Next = _ => new HolderScan(true, []);
        var closed = await scratch.Sweep().SweepAsync(Request(execute: true, liveOwners: null), ct);
        KeptIntact(closed, Card, "owner_not_terminal", cardPath);
        KeptIntact(closed, Land, "owner_not_terminal", landPath);
    }

    private static PhoneHomeTempSweepRequest Request(bool execute, object? liveOwners, long maxBytes = 21_474_836_480) =>
        JsonSerializer.Deserialize<PhoneHomeTempSweepRequest>(JsonSerializer.Serialize(new
        {
            mode = execute ? TempSweepModes.Execute : TempSweepModes.DryRun,
            requestId = Guid.NewGuid(),
            minAgeHours = 24,
            maxEntries = 200,
            maxBytes,
            evidence = new
            {
                owners = Array.Empty<Guid>(),
                receiptAgeHours = 168,
                exemptions = Array.Empty<string>(),
                liveOwners,
            },
        }), PhoneHomeFraming.Json)!;
}
