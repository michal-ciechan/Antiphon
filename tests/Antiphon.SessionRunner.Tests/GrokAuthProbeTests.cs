using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0647. The runner Grok probe reads only <c>expires_at</c> from <c>GROK_HOME/auth.json</c>.
/// A secret written into any other field cannot appear in the DTO or the log. A file with no
/// <c>expires_at</c> stays a presence check, which is what phone-home callers observe.
/// </summary>
[Category("Unit")]
public class GrokAuthProbeTests
{
    private const string Sentinel = "desktop-secret-sentinel-not-for-logs";

    [Test]
    public async Task Missing_auth_json_is_signed_out_and_a_present_file_is_signed_in_without_its_contents()
    {
        var root = Path.Combine(Path.GetTempPath(), "grok-auth-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var log = new List<string>();
        var probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = root.Replace('\\', '/') },
            new ListLogger<GrokAuthProbe>(log));
        try
        {
            var missing = await probe.ProbeAsync("grok", CancellationToken.None);
            missing.Provider.ShouldBe("grok");
            missing.LoggedIn.ShouldBe(false);
            missing.AuthMethod.ShouldBeNull();
            missing.Error.ShouldBeNull();

            var authPath = Path.Combine(root, "auth.json");
            await File.WriteAllTextAsync(authPath, "{\"token\":\"" + Sentinel + "\"}");
            var present = await probe.ProbeAsync("grok", CancellationToken.None);
            present.LoggedIn.ShouldBe(true);
            present.AuthMethod.ShouldBe("auth_file");
            present.Error.ShouldBeNull();
            JsonSerializer(present).ShouldNotContain(Sentinel);
            string.Join('\n', log).ShouldNotContain(Sentinel);
            (await File.ReadAllTextAsync(authPath)).ShouldContain(Sentinel);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Test]
    public async Task An_unreadable_store_cannot_tell()
    {
        var probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = "/state/grok" },
            fileExists: _ => throw new IOException("denied"));
        var dto = await probe.ProbeAsync("grok", CancellationToken.None);
        dto.LoggedIn.ShouldBeNull();
        dto.Error.ShouldBe("unreadable");
    }

    [Test]
    public async Task Another_provider_is_refused()
    {
        var probe = new GrokAuthProbe(new PhoneHomeSettings { GrokHome = "/state/grok" }, fileExists: _ => true);
        var ex = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => probe.ProbeAsync("claude", CancellationToken.None));
        ex.StatusCode.ShouldBe(400);
    }

    [Test]
    public async Task A_future_expires_at_is_signed_in_and_a_past_one_is_not_and_neither_leaks_the_file()
    {
        var now = DateTimeOffset.Parse("2026-12-09T12:00:00Z");
        var clock = new FakeTimeProvider(now);
        var root = Path.Combine(Path.GetTempPath(), "grok-auth-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var log = new List<string>();
        var probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = root.Replace('\\', '/') },
            new ListLogger<GrokAuthProbe>(log),
            clock: clock);
        var authPath = Path.Combine(root, "auth.json");
        try
        {
            await File.WriteAllTextAsync(authPath, Store("2026-12-09T11:00:00.107571100Z"));
            var expired = await probe.ProbeAsync("grok", CancellationToken.None);
            expired.LoggedIn.ShouldBe(false);
            expired.AuthMethod.ShouldBeNull();
            expired.Error.ShouldBe(GrokAuthProbe.ExpiredError);
            JsonSerializer(expired).ShouldNotContain(Sentinel);
            string.Join('\n', log).ShouldNotContain(Sentinel);

            await File.WriteAllTextAsync(authPath, Store("2026-12-09T13:00:00.107571100Z"));
            var live = await probe.ProbeAsync("grok", CancellationToken.None);
            live.LoggedIn.ShouldBe(true);
            live.AuthMethod.ShouldBe("auth_file");
            live.Error.ShouldBeNull();
            JsonSerializer(live).ShouldNotContain(Sentinel);
            string.Join('\n', log).ShouldNotContain(Sentinel);
            (await File.ReadAllTextAsync(authPath)).ShouldContain(Sentinel);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Test]
    public async Task One_live_credential_keeps_the_store_signed_in()
    {
        var now = DateTimeOffset.Parse("2026-12-09T12:00:00Z");
        var root = Path.Combine(Path.GetTempPath(), "grok-auth-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = root.Replace('\\', '/') },
            clock: new FakeTimeProvider(now));
        try
        {
            var json = "{\"old\":{\"key\":\"" + Sentinel + "\",\"expires_at\":\"2026-12-09T11:00:00Z\"},"
                + "\"current\":{\"key\":\"" + Sentinel + "\",\"expires_at\":\"2026-12-09T13:00:00Z\"}}";
            await File.WriteAllTextAsync(Path.Combine(root, "auth.json"), json);
            var dto = await probe.ProbeAsync("grok", CancellationToken.None);
            dto.LoggedIn.ShouldBe(true);
            JsonSerializer(dto).ShouldNotContain(Sentinel);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Test]
    public async Task A_signed_in_answer_is_cached_until_the_ttl_or_an_invalidation()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z"));
        var root = Path.Combine(Path.GetTempPath(), "grok-auth-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var authPath = Path.Combine(root, "auth.json");
        var probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = root.Replace('\\', '/') },
            clock: clock,
            signedInCacheFor: GrokAuthProbe.DefaultSignedInCacheFor);
        try
        {
            await File.WriteAllTextAsync(authPath, Store("2026-12-09T13:00:00Z"));
            (await probe.ProbeAsync("grok", CancellationToken.None)).LoggedIn.ShouldBe(true);

            await File.WriteAllTextAsync(authPath, Store("2026-12-09T11:00:00Z"));
            (await probe.ProbeAsync("grok", CancellationToken.None)).LoggedIn.ShouldBe(true);

            clock.Advance(GrokAuthProbe.DefaultSignedInCacheFor - TimeSpan.FromSeconds(1));
            (await probe.ProbeAsync("grok", CancellationToken.None)).LoggedIn.ShouldBe(true);

            clock.Advance(TimeSpan.FromSeconds(1));
            (await probe.ProbeAsync("grok", CancellationToken.None)).LoggedIn.ShouldBe(false);

            await File.WriteAllTextAsync(authPath, Store("2026-12-09T18:00:00Z"));
            (await probe.ProbeAsync("grok", CancellationToken.None)).LoggedIn.ShouldBe(true);
            await File.WriteAllTextAsync(authPath, Store("2026-12-09T11:00:00Z"));
            probe.Invalidate();
            (await probe.ProbeAsync("grok", CancellationToken.None)).LoggedIn.ShouldBe(false);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Test]
    public async Task A_file_that_cannot_be_read_cannot_tell()
    {
        var probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = "/state/grok" },
            fileExists: _ => true,
            readAllText: _ => throw new UnauthorizedAccessException("denied"));
        var dto = await probe.ProbeAsync("grok", CancellationToken.None);
        dto.LoggedIn.ShouldBeNull();
        dto.Error.ShouldBe("unreadable");
        dto.AuthMethod.ShouldBeNull();
    }

    private static string Store(string expiresText) =>
        "{\"https://auth.example/::00000000-0000-4000-8000-000000000001\":{"
        + "\"key\":\"" + Sentinel + "\",\"refresh_token\":\"" + Sentinel + "\",\"email\":\"" + Sentinel + "\","
        + "\"expires_at\":\"" + expiresText + "\"}}";

    private static string JsonSerializer(RunnerProviderAuthDto dto) =>
        System.Text.Json.JsonSerializer.Serialize(dto);
}
