using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>GitHub #289: the avatar's default alias (initials of the display name or login) and which aliases a person may choose.</summary>
[Category("Unit")]
public sealed class PersonAvatarsTests
{
    [Test]
    [Arguments("Michal Ciechan", "mciechan", "MC")]
    [Arguments("Jean Paul Lemaire", "jpl", "JPL")]
    [Arguments("Ann Marie Van Der Berg", "amvdb", "AMV")]
    [Arguments(null, "svc-bot-reviewer", "SBR")]
    [Arguments(null, "renovate[bot]", "RE")]
    [Arguments(null, "@alice", "AL")]
    [Arguments("  ", "bob", "BO")]
    [Arguments(null, "x", "X")]
    [Arguments(null, "first.last", "FL")]
    public async Task GH289_the_default_alias_is_initials_of_the_display_name_or_login(string? displayName, string login, string alias)
    {
        PersonAvatars.DefaultAlias(displayName, login).ShouldBe(alias);
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("MC", true)]
    [Arguments("JPL", true)]
    [Arguments("🤖", true)]
    [Arguments("ABCD", false)]
    [Arguments("A B", false)]
    [Arguments("", false)]
    public async Task GH289_an_alias_is_one_to_three_characters_without_spaces(string alias, bool valid)
    {
        PersonAvatars.ValidAlias(alias).ShouldBe(valid);
        await Task.CompletedTask;
    }

    /// <summary>
    /// CARD-2517 D-4: the service-account rule's cases live in one table the client's <c>isServiceLogin</c> test reads too
    /// (<c>client/src/shared/people/serviceLoginCases.json</c>), so the server and the client cannot drift apart.
    /// </summary>
    public static IEnumerable<Func<(string Login, bool Expected)>> ServiceLoginCases()
    {
        using var document = JsonDocument.Parse(DockerStackDocuments.Read("client/src/shared/people/serviceLoginCases.json"));
        var cases = document.RootElement.GetProperty("cases").EnumerateArray()
            .Select(row => (row.GetProperty("login").GetString()!, row.GetProperty("service").GetBoolean())).ToList();
        cases.Count.ShouldBeGreaterThan(10);
        foreach (var row in cases)
            yield return () => row;
    }

    [Test]
    [MethodDataSource(nameof(ServiceLoginCases))]
    public async Task C2517_service_accounts_are_bots_svc_logins_delegates_and_the_release_train(string login, bool expected)
    {
        PersonAvatars.IsServiceLogin(login).ShouldBe(expected);
        await Task.CompletedTask;
    }

    /// <summary>
    /// CARD-2517 D-4: a service login whose icon was assigned automatically before the rule counted it (an `svc-` login first seen while
    /// #290 gave it a random cartoon icon) shows the service icon; an icon the person or an operator chose, an ordinary login's automatic
    /// icon, and a service icon outside the set keep what is stored. No row is rewritten.
    /// </summary>
    [Test]
    [Arguments("svc-deployer", AvatarSources.Auto, "alien", "robot", "robot")]
    [Arguments(" SVC-Deployer ", AvatarSources.Auto, "alien", "robot", "robot")]
    [Arguments("renovate[bot]", AvatarSources.Auto, "alien", "tool", "tool")]
    [Arguments("svc-deployer", AvatarSources.Chosen, "alien", "robot", "alien")]
    [Arguments("svc-deployer", AvatarSources.Admin, "alien", "robot", "alien")]
    [Arguments("abbott", AvatarSources.Auto, "alien", "robot", "alien")]
    [Arguments("svc-deployer", AvatarSources.Auto, "alien", "not-an-icon", "alien")]
    public async Task C2517_an_automatic_icon_stored_for_a_service_login_shows_the_service_icon(string login, string source, string stored,
        string serviceIcon, string shown)
    {
        var row = new User { UserName = login, AvatarSource = source, AvatarIcon = stored };
        var avatar = PersonProfileService.AvatarOf(row, login, serviceIcon);
        avatar.Kind.ShouldBe("icon");
        avatar.Icon.ShouldBe(shown);
        avatar.Source.ShouldBe(source);
        row.AvatarIcon.ShouldBe(stored);
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("renovate[bot]", true)]
    [Arguments("svc-bot-reviewer", true)]
    [Arguments("release-train", true)]
    [Arguments("ci-delegate", true)]
    [Arguments("abbott", false)]
    [Arguments("robotics-fan", false)]
    public async Task GH290_service_logins_match_the_client_rule(string login, bool service)
    {
        PersonAvatars.IsServiceLogin(login).ShouldBe(service);
        await Task.CompletedTask;
    }
}

/// <summary>GitHub #290: the shipped icon set, the hash fallback (as the client computes it), the random pick, and the PNG header check.</summary>
[Category("Unit")]
public sealed class AvatarIconSetTests
{
    private static readonly string IconFolder = Path.Combine(Antiphon.Tests.Infrastructure.DockerStackDocuments.RepoRoot, "client", "public", "avatars", "icons");

    [Test]
    public async Task GH290_the_set_has_about_500_named_tagged_icons_each_with_its_picture_and_the_licence_ships_beside_them()
    {
        AvatarIconSet.All.Count.ShouldBeInRange(450, 650);
        AvatarIconSet.All.Select(i => i.Key).Distinct().Count().ShouldBe(AvatarIconSet.All.Count);
        AvatarIconSet.All.ShouldAllBe(i => System.Text.RegularExpressions.Regex.IsMatch(i.Key, "^[a-z0-9]+(-[a-z0-9]+)*$") && i.Key.Length <= 40
            && i.Name.Length > 0 && i.Tags.Count > 0);
        var files = Directory.GetFiles(IconFolder, "*.svg").Select(Path.GetFileNameWithoutExtension).Order().ToList();
        files.ShouldBe(AvatarIconSet.All.Select(i => i.Key).Order().ToList());
        var licence = await File.ReadAllTextAsync(Path.Combine(IconFolder, "LICENSE.txt"));
        licence.ShouldContain("MIT License");
        licence.ShouldContain("Copyright (c) Microsoft Corporation.");
        // The GitHub #289 keys still name icons, and the service icon is in the set.
        foreach (var key in new[] { "robot", "tool", "rocket", "cat", "dog", "coffee", "heart", "ghost", "alien", "paw", "mountain" })
            AvatarIconSet.Contains(key).ShouldBeTrue(key);
        // Pictures only: no script or external reference in any icon.
        foreach (var file in Directory.GetFiles(IconFolder, "*.svg"))
        {
            var svg = await File.ReadAllTextAsync(file);
            svg.ShouldStartWith("<svg xmlns=\"http://www.w3.org/2000/svg\"");
            svg.ShouldNotContain("<script", Case.Insensitive);
            svg.ShouldNotContain("href=\"http", Case.Insensitive);
        }
    }

    [Test]
    [Arguments("mchan", 3933361616u)]
    [Arguments("gina", 2237633880u)]
    [Arguments("Alice", 2267157479u)]
    [Arguments("renovate[bot]", 2380014134u)]
    public async Task GH290_the_fallback_hashes_the_lower_cased_login_as_the_client_does(string login, uint hash)
    {
        AvatarIconSet.LoginHash(login).ShouldBe(hash);
        AvatarIconSet.FallbackFor(login).ShouldBe(AvatarIconSet.All[(int)(hash % (uint)AvatarIconSet.All.Count)].Key);
        await Task.CompletedTask;
    }

    [Test]
    public async Task GH290_the_pick_keeps_the_free_fallback_else_avoids_reserved_and_teammates_icons_while_any_is_left()
    {
        string[] keys = ["a", "b", "c", "d"];
        var none = new HashSet<string>();
        AvatarAssigner.Pick(keys, none, none, "b", new Random(1)).ShouldBe("b");
        // The fallback is a teammate's: another free icon.
        for (var seed = 0; seed < 20; seed++)
            AvatarAssigner.Pick(keys, new HashSet<string> { "a" }, new HashSet<string> { "b", "c" }, "b", new Random(seed)).ShouldBe("d");
        // Every unreserved icon is a teammate's: an unreserved one all the same.
        AvatarAssigner.Pick(keys, new HashSet<string> { "a", "b", "c" }, new HashSet<string> { "d" }, "a", new Random(3)).ShouldBe("d");
        // Everything reserved: the fallback.
        AvatarAssigner.Pick(keys, keys.ToHashSet(), none, "c", new Random(3)).ShouldBe("c");
        await Task.CompletedTask;
    }

    [Test]
    public async Task GH290_a_png_header_gives_its_size_and_anything_else_is_refused()
    {
        PngHeader.TryRead(Png(64, 64), out var w, out var h).ShouldBeTrue();
        (w, h).ShouldBe((64, 64));
        PngHeader.TryRead(Png(300, 200), out w, out h).ShouldBeTrue();
        (w, h).ShouldBe((300, 200));
        PngHeader.TryRead("GIF89a-not-a-png-at-all-padding-padding"u8, out _, out _).ShouldBeFalse();
        PngHeader.TryRead(Png(64, 64)[..20], out _, out _).ShouldBeFalse();
        await Task.CompletedTask;
    }

    /// <summary>A PNG signature, an IHDR of the given size and an IEND: enough for the header check (the server never decodes).</summary>
    public static byte[] Png(int width, int height)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        bytes.AddRange(BigEndian(width));
        bytes.AddRange(BigEndian(height));
        bytes.AddRange(new byte[] { 8, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82 });
        return bytes.ToArray();
    }

    private static byte[] BigEndian(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}
