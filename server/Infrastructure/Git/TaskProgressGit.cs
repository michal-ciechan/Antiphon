using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>CARD-0499. Bounded progress observation; fetch/pin run only under the repository lease.</summary>
public class TaskProgressGit : LandingGit, ITaskProgressGit
{
    public const string ProgressRefPrefix = "refs/antiphon/progress/";
    private readonly IRepositoryMutationLease? _leases;

    public TaskProgressGit(IRepositoryMutationLease? leases = null, IOptions<GitSettings>? git = null)
        : base(null, git) => _leases = leases;

    public async Task<ProgressRevParse> RevParseCommitAsync(string repository, string revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var reference = revision.EndsWith("^{commit}", StringComparison.Ordinal) ? revision[..^"^{commit}".Length] : revision;
        string? sha;
        try
        {
            sha = await Open(repository).ResolveCommitAsync(reference, ct);
        }
        catch (GitCommandException failed)
        {
            if (failed.Result.Succeeded) return new(false, null, "invalid_commit");
            return new(false, null, failed.Result.ExitCode == 128 ? "repair_source_identity_unavailable" : "rev_parse_failed");
        }
        return sha is null ? new(false, null, "repair_source_identity_unavailable") : new(true, sha, null);
    }

    public async Task<ProgressSymbolicHead> SymbolicHeadAsync(string repository, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await RunAsync(repository, ["symbolic-ref", "-q", "HEAD"], ct);
        if (result.ExitCode == 1) return new(true, null, "detached_head");
        if (!result.Succeeded) return new(false, null, "symbolic_head_error");
        return new(true, result.Output.Trim(), null);
    }

    public async Task<bool> HasOriginAsync(string repository, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await RunAsync(repository, ["remote", "get-url", "origin"], ct);
        return result.Succeeded && result.Output.Trim().Length > 0;
    }

    public async Task<string?> EndpointFingerprintAsync(string repository, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var endpoint = await ReadEndpointAsync(repository, ct);
            return Fingerprint(endpoint);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public Task<ProgressRemoteObservation> ObserveExactRefAsync(
        string repository, string fullRef, string? expectedFingerprint, Guid taskId, CancellationToken ct) =>
        ObserveExactRefCoreAsync(repository, fullRef, expectedFingerprint, taskId, null, ct);

    public Task<ProgressRemoteObservation> ObserveExactRefUnderLeaseAsync(
        string repository, string fullRef, string? expectedFingerprint, Guid taskId,
        RepositoryLease lease, CancellationToken ct) =>
        ObserveExactRefCoreAsync(repository, fullRef, expectedFingerprint, taskId, lease, ct);

    private async Task<ProgressRemoteObservation> ObserveExactRefCoreAsync(
        string repository, string fullRef, string? expectedFingerprint, Guid taskId,
        RepositoryLease? heldLease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!fullRef.StartsWith("refs/heads/", StringComparison.Ordinal))
            return new(ProgressRemoteState.Unavailable, Reason: "invalid_observation_identity");

        if (!await HasOriginAsync(repository, ct))
            return new(ProgressRemoteState.NotConfigured);

        string endpoint;
        string fingerprint;
        try
        {
            endpoint = await ReadEndpointAsync(repository, ct);
            fingerprint = Fingerprint(endpoint);
        }
        catch (IOException)
        {
            return new(ProgressRemoteState.Unavailable, Reason: "source_remote_endpoint_ambiguous");
        }

        if (expectedFingerprint is { Length: > 0 }
            && !string.Equals(expectedFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "source_remote_endpoint_changed");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                endpoint = await ReadEndpointAsync(repository, ct);
                fingerprint = Fingerprint(endpoint);
            }
            catch (IOException)
            {
                return new(ProgressRemoteState.Unavailable, Reason: "source_remote_endpoint_ambiguous");
            }

            if (expectedFingerprint is { Length: > 0 }
                && !string.Equals(expectedFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
                return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "source_remote_endpoint_changed");

            var read = await RunAsync(repository, ["ls-remote", "--refs", "--exit-code", endpoint, fullRef], ct);
            if (read.ExitCode == 2)
                return new(ProgressRemoteState.Missing, EndpointFingerprint: fingerprint);
            if (!read.Succeeded)
                return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "source_remote_unreadable");

            var lines = read.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var fields = lines.Length == 1 ? lines[0].TrimEnd('\r').Split('\t') : [];
            if (fields.Length != 2 || fields[1] != fullRef || !GitObjectId.IsFull(fields[0]))
                return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "source_remote_response_invalid");

            var advertised = fields[0];
            var local = await RunAsync(repository, ["cat-file", "-e", advertised + "^{commit}"], ct);
            if (local.Succeeded)
                return new(ProgressRemoteState.Present, advertised, fingerprint);

            // CARD-1082 D-3. ls-remote already read the full tip. A busy lease still refuses the
            // fetch; the answer keeps that tip so settlement can name what the server observed.
            ProgressRemoteObservation LeaseBusy() =>
                new(ProgressRemoteState.Unavailable, advertised, fingerprint, "repository_lease_busy");

            if (_leases is null)
                return LeaseBusy();

            await using var acquiredLease = heldLease is null
                ? await _leases.TryAcquireAsync(repository,
                    new RepositoryLeaseOwnerTag(taskId, RepositoryLeasePurposes.ProgressFetch), ct) : null;
            if (heldLease is not null
                && !_leases.Owns(heldLease, await CommonDirectoryAsync(repository, ct)))
                return LeaseBusy();
            if (heldLease is null && acquiredLease is null)
                return LeaseBusy();

            var pin = $"{ProgressRefPrefix}{taskId:N}/observe-{ShaSuffix(fullRef)}";
            var check = await RunAsync(repository, ["check-ref-format", pin], ct);
            if (!check.Succeeded)
                return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "invalid_observation_ref");

            var fetch = await RunAsync(repository,
                ["fetch", "--no-tags", "--no-write-fetch-head", endpoint, $"{fullRef}:{pin}"], ct);
            if (!fetch.Succeeded)
                return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "source_remote_fetch_failed");

            var observed = await RevParseCommitAsync(repository, pin, ct);
            if (!observed.Succeeded || observed.Sha != advertised)
                continue;

            try
            {
                var after = Fingerprint(await ReadEndpointAsync(repository, ct));
                if (!string.Equals(after, fingerprint, StringComparison.OrdinalIgnoreCase))
                    return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "source_remote_endpoint_changed");
            }
            catch (IOException)
            {
                return new(ProgressRemoteState.Unavailable, EndpointFingerprint: fingerprint, Reason: "source_remote_endpoint_ambiguous");
            }

            return new(ProgressRemoteState.Present, advertised, fingerprint, ObservationRef: pin);
        }

        return new(ProgressRemoteState.Unavailable, Reason: "changed_during_confirmation");
    }

    public async Task<bool?> IsAncestorAsync(string repository, string ancestorSha, string descendantSha, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!GitObjectId.IsFull(ancestorSha) || !GitObjectId.IsFull(descendantSha))
            return null;
        try
        {
            return await Open(repository).IsAncestorAsync(ancestorSha, descendantSha, ct);
        }
        catch (GitCommandException)
        {
            return null;
        }
    }

    /// <summary>
    /// CARD-0613 D-6. <c>git show -s --format=%ct &lt;sha&gt; --</c> through an argument list, on the
    /// exact object id. The trailing <c>--</c> stops a ref/path ambiguity; the full-object-id check
    /// stops a prefix or a name from resolving to something else. Exactly one parseable
    /// Unix-seconds value in range is an answer; everything else is unavailable, because an
    /// unreadable clock must never read as 'this commit is old'.
    /// </summary>
    public async Task<ProgressCommitTime> CommitTimeAsync(string repository, string sha, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!GitObjectId.IsFull(sha))
            return new(false, null, "commit_time_invalid_object");

        var result = await RunAsync(repository, ["show", "-s", "--format=%ct", sha, "--"], ct);
        if (!result.Succeeded)
            return new(false, null, "commit_time_unavailable");

        var lines = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 1)
            return new(false, null, "commit_time_unavailable");
        if (!long.TryParse(lines[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds))
            return new(false, null, "commit_time_unavailable");
        if (seconds < UnixSecondsFloor || seconds > UnixSecondsCeiling)
            return new(false, null, "commit_time_unavailable");

        return new(true, DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime, null);
    }

    /// <summary>1970-01-01 .. 9999-12-31, the range <see cref="DateTimeOffset"/> can carry.</summary>
    private const long UnixSecondsFloor = 0;
    private const long UnixSecondsCeiling = 253_402_300_799;

    public async Task<ProgressPinResult> PinBaselineAsync(string repository, Guid taskId, string name, string sha, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!GitObjectId.IsFull(sha))
            return new(false, Reason: "invalid_commit");
        var pin = $"{ProgressRefPrefix}{taskId:N}/baseline-{name}";
        var valid = await RunAsync(repository, ["check-ref-format", pin], ct);
        if (!valid.Succeeded) return new(false, Reason: "invalid_observation_ref");

        // Nested acquire is not reentrant. Dispatch already holds the common-directory lease
        // when capturing the baseline; pinning must still proceed.
        RepositoryLease? lease = null;
        if (_leases is not null)
            lease = await _leases.TryAcquireAsync(repository,
                new RepositoryLeaseOwnerTag(taskId, RepositoryLeasePurposes.ProgressPin), ct);
        await using var owned = lease;

        // CARD-1432 G2: create-if-absent first (expected old value all zeros); only git's refusal reads the ref
        // back, so a repeat of the same id still succeeds and another id is still recovery_ref_collision.
        var update = await RunAsync(repository, ["update-ref", pin, sha, new string('0', sha.Length)], ct);
        if (update.Succeeded) return new(true, pin);
        var existing = await RunAsync(repository, ["show-ref", "--verify", "--hash", pin], ct);
        if (existing.Succeeded)
            return existing.Output.Trim() == sha ? new(true, pin) : new(false, pin, "recovery_ref_collision");
        return new(false, pin, "pin_failed");
    }

    public async Task<IReadOnlyList<string>> ListProgressPinsAsync(string repository, Guid taskId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = $"{ProgressRefPrefix}{taskId:N}/";
        var result = await RunAsync(repository, ["for-each-ref", "--format=%(refname)", prefix], ct);
        if (!result.Succeeded) return [];
        return result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task<string> ReadEndpointAsync(string repository, CancellationToken ct)
    {
        var result = await RunAsync(repository, ["remote", "get-url", "--push", "--all", "origin"], ct);
        if (!result.Succeeded) throw new IOException("source_remote_endpoint_ambiguous");
        var endpoints = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (endpoints.Length != 1 || endpoints[0].StartsWith('-')) throw new IOException("source_remote_endpoint_ambiguous");
        return endpoints[0];
    }

    private static string Fingerprint(string endpoint) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));

    private static string ShaSuffix(string fullRef)
    {
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullRef)));
        return hex[..12].ToLowerInvariant();
    }
}
