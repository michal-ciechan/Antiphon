using System.Net;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

internal sealed class DirectWorkspaceSlotSettings
{
    public bool Enabled { get; set; }
    public string Root { get; set; } = "";
    public int TaskCapacity { get; set; } = 2;
    public PhoneHomeWorkspaceSlotSettings Pool { get; set; } =
        // CARD-2140 D-5 (revised 2026-12-24): exactly TaskCapacity slots, no spare and no overflow.
        new() { Headroom = 0, MaxOverflowSlots = 0, PoolDiskBudgetGiB = 32 };
}

internal sealed class DirectWorkspaceSlotHost : IDisposable
{
    private readonly string _root = "";
    private readonly Guid _storeId;
    private readonly RunnerWorkspaceSlotPool? _pool;
    internal RunnerWorkspaceSlotExecutor? Executor { get; }

    internal DirectWorkspaceSlotHost(DirectWorkspaceSlotSettings settings, bool phoneHome, string phoneHomeRoot,
        string? phoneHomeRepository, RunnerRepositoryActivity? activity, IWorkspaceSlotProcessProbe? processes = null)
    {
        if (!settings.Enabled || phoneHome || settings.TaskCapacity < 1 || string.IsNullOrWhiteSpace(settings.Root))
            return;

        try
        {
            if (!Path.IsPathFullyQualified(settings.Root))
                return;
            _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Root));
            var drive = Path.GetPathRoot(_root)!;
            if (_root.Length == drive.Length || OperatingSystem.IsWindows() && new DriveInfo(drive).DriveType != DriveType.Fixed)
                return;
            if (RunnerWorkspaceSlotLedger.Overlaps(_root, phoneHomeRoot)
                || RunnerWorkspaceSlotLedger.Overlaps(_root, phoneHomeRepository))
                return;
            _storeId = ReadStore();
            if (_storeId == Guid.Empty)
                return;

            var repository = Path.Combine(_root, "repos", "antiphon");
            var workspace = new RunnerWorkspaceService(repository, _root, timeout: TimeSpan.FromSeconds(60)) { Activity = activity };
            var pool = new RunnerWorkspaceSlotPool(workspace, settings.Pool, settings.TaskCapacity, processes: processes, activity: activity);
            pool.OpenDirect(ReadStore);
            _pool = workspace.SlotPool = pool;
            Executor = new RunnerWorkspaceSlotExecutor(() => workspace, RunnerPlatformWire.DesktopId, ReadStore, TimeProvider.System);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        {
            // An unavailable slot root must not affect the ordinary session runner.
        }
    }

    internal Guid StoreId => _pool?.HasValidStore() == true ? _storeId : Guid.Empty;

    /// <summary>GitHub #395: the slot of this pool that holds <paramref name="path"/>; null for none, or while the slot root is unavailable.</summary>
    internal WorkspaceSlotRecord? SlotContaining(string? path) =>
        _pool is { } pool && !string.IsNullOrWhiteSpace(path) ? pool.SlotContaining(path) : null;

    /// <summary>CARD-2140 S3b-2. The operator read of the ledger; null while the slot root is unavailable.</summary>
    internal WorkspaceSlotLedgerView? Ledger() =>
        _pool is { } pool && StoreId is var store && store != Guid.Empty ? DirectWorkspaceSlotRoutes.View(store, pool.Ledger()) : null;

    private Guid ReadStore()
    {
        try
        {
            for (DirectoryInfo? directory = new(_root); directory is not null; directory = directory.Parent)
            {
                if (!SafeEntry(directory.FullName) || Path.Exists(Path.Combine(directory.FullName, ".git")))
                    return Guid.Empty;
            }
            var repo = Path.Combine(_root, "repos", "antiphon");
            var git = Path.Combine(repo, ".git");
            if (!Directory.Exists(Path.Combine(git, "objects")) || !File.Exists(Path.Combine(git, "HEAD"))
                || Path.Exists(Path.Combine(git, "commondir"))
                || !new[] { Path.GetDirectoryName(repo)!, repo, git, Path.Combine(git, "objects"), Path.Combine(git, "HEAD") }
                    .All(path => SafeEntry(path)))
                return Guid.Empty;
            foreach (var child in new[] { "worktrees", "workspace-slots", "retained" })
                if (!SafeEntry(Path.Combine(_root, child), optional: true, directory: true))
                    return Guid.Empty;
            if (!SafeEntry(Path.Combine(_root, "workspace-slots", "ledger.json"), optional: true, directory: false))
                return Guid.Empty;
            var store = RunnerWorkspaceNoFollowDelete.ReadStoreGuid(Path.Combine(_root, "workspace-store-id"), directStore: true);
            return _storeId == Guid.Empty || _storeId == store ? store : Guid.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Guid.Empty;
        }
    }

    private static bool SafeEntry(string path, bool optional = false, bool? directory = null)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0
                && (directory is null || directory == attributes.HasFlag(FileAttributes.Directory));
        }
        catch (FileNotFoundException) when (optional) { return true; }
        catch (DirectoryNotFoundException) when (optional) { return true; }
    }

    public void Dispose() => _pool?.Dispose();
}

internal static class DirectWorkspaceSlotRoutes
{
    private sealed class Credentials(bool enabled, string? secretPath, string? operatorPath, ILogger logger)
    {
        private int _secretRefused;
        private int _operatorRefused;

        internal bool Enabled => enabled;
        internal string? ReadSecret() => enabled ? Read(secretPath, "transport secret", ref _secretRefused) : null;
        internal string? ReadOperator() => Read(operatorPath ?? RunnerHttpCredentials.DefaultOperatorPath(),
            "operator token", ref _operatorRefused);

        internal bool CanAdvertise() => ReadSecret() is { } secret && (operatorPath is null
            || ReadOperator() is { } token && !RunnerHttpCredentials.Matches(secret, token));

        private string? Read(string? path, string kind, ref int refused)
        {
            var value = RunnerHttpCredentials.Read(path);
            if (Interlocked.Exchange(ref refused, value is null ? 1 : 0) == 0 && value is null)
                logger.LogWarning("Direct workspace slot {Credential} refused. Configure a readable owner-private file.", kind);
            return value;
        }
    }

    internal static void AddDirectWorkspaceSlots(this WebApplicationBuilder builder)
    {
        var settings = builder.Configuration.GetSection("DirectWorkspaceSlots").Get<DirectWorkspaceSlotSettings>() ?? new();
        var phoneHome = builder.Configuration.GetValue<bool>("PhoneHome:Enabled");
        var phoneHomeRoot = builder.Configuration["PhoneHome:AllowedCwd"] ?? new PhoneHomeSettings().AllowedCwd;
        var phoneHomeRepository = builder.Configuration["PhoneHome:RunnerRepository"];
        var operatorPath = builder.Configuration[RunnerHttpCredentials.OperatorPathKey];
        if (string.IsNullOrWhiteSpace(operatorPath))
            operatorPath = builder.Configuration[RunnerHttpCredentials.LegacyOperatorPathKey];
        var secretPath = builder.Configuration[RunnerHttpCredentials.WorkspaceSecretPathKey];
        builder.Services.AddSingleton(sp => new Credentials(settings.Enabled && !phoneHome, secretPath,
            string.IsNullOrWhiteSpace(operatorPath) ? null : operatorPath,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DirectWorkspaceSlotRoutes).FullName!)));
        builder.Services.AddSingleton(sp => new DirectWorkspaceSlotHost(settings, phoneHome, phoneHomeRoot,
            phoneHomeRepository, sp.GetService<RunnerRepositoryActivity>(),
            // CARD-2140 test seam: production registers no probe, so the pool keeps its platform probe.
            sp.GetService<IWorkspaceSlotProcessProbe>()));
    }

    internal static RunnerCapabilitiesDto WithDirectWorkspaceSlots(HttpContext context, RunnerCapabilitiesDto capabilities) =>
        IsDirectListener(context) && context.RequestServices.GetService<Credentials>()?.CanAdvertise() == true
            && context.RequestServices.GetService<DirectWorkspaceSlotHost>()?.StoreId is { } store && store != Guid.Empty
            ? capabilities with
            {
                Features = [.. capabilities.Features ?? [], RunnerCapabilityFeatures.WorkspaceSlotV1],
                WorkspaceStoreId = store,
            }
            : capabilities;

    internal static void MapDirectWorkspaceSlots(this WebApplication app)
    {
        var group = app.MapGroup("/" + DirectWorkspaceSlotWire.Route);
        group.AddEndpointFilter((invocation, next) =>
        {
            var context = invocation.HttpContext;
            var credentials = context.RequestServices.GetRequiredService<Credentials>();
            if (!IsDirectListener(context) || !credentials.Enabled)
                return ValueTask.FromResult<object?>(Results.NotFound());

            var secret = credentials.ReadSecret();
            if (!RunnerHttpCredentials.Matches(secret, context.Request.Headers[PhoneHomeProtocol.SecretHeader].ToString()))
                return ValueTask.FromResult<object?>(Results.Problem(statusCode: 401, type: "workspace_slot_unauthorized"));

            if (invocation.Arguments.Any(argument => argument is
                DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest> or
                DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest>))
            {
                var operatorToken = credentials.ReadOperator();
                if (RunnerHttpCredentials.Matches(secret, operatorToken)
                    || !RunnerHttpCredentials.Matches(operatorToken, context.Request.Headers[RunnerHttpCredentials.OperatorHeader].ToString()))
                    return ValueTask.FromResult<object?>(Results.Problem(statusCode: 403, type: "workspace_slot_operator_required"));
            }
            return next(invocation);
        });
        // CARD-2140 S3b-2. A read of the atomically replaced ledger file: no mutation gate, nothing written.
        group.MapGet("/ledger", (HttpContext context) =>
        {
            try
            {
                return context.RequestServices.GetRequiredService<DirectWorkspaceSlotHost>().Ledger() is { } view
                    ? Results.Ok(view) : Results.NotFound();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return Results.Problem(statusCode: 503, type: "workspace_slot_unavailable");
            }
        });
        group.MapPost("/lease", (HttpContext context, PhoneHomeWorkspaceMirrorRequest body) =>
            RunAsync(context, (executor, ct) => executor.LeaseAsync(body, ct)));
        group.MapPost("/publish", (HttpContext context, DirectWorkspaceSlotPublish body) =>
            RunAsync(context, (executor, ct) => executor.PublishBoundAsync(body, ct)));
        MapBound<PhoneHomeWorkspaceSlotReleaseRequest, PhoneHomeWorkspaceSlotReleaseResponse>(
            group, "/release", (executor, body, store, ct) => executor.ReleaseAsync(body, ct, store));
        MapBound<PhoneHomeWorkspaceSlotColdResetRequest, PhoneHomeWorkspaceSlotColdResetResponse>(
            group, "/cold-reset", (executor, body, store, ct) => executor.ColdResetAsync(body, ct, store));
        MapBound<PhoneHomeWorkspaceSlotQuarantineReleaseRequest, PhoneHomeWorkspaceSlotQuarantineReleaseResponse>(
            group, "/quarantine-release", (executor, body, store, ct) => executor.ReleaseQuarantineAsync(body, ct, store));
    }

    internal static WorkspaceSlotLedgerView View(Guid store, WorkspaceSlotLedgerState state) => new(store,
        [.. state.Slots.Select(slot => new WorkspaceSlotLedgerSlot(slot.Id, slot.State, slot.LeaseGeneration,
            slot.PreparationId ?? slot.LastPreparationId, slot.TaskId, slot.Branch, slot.Sha, slot.Path, slot.LeasedAt,
            slot.ReleaseRequested, slot.Detail))],
        [.. state.QuarantinedDirectories.Where(entry => entry.IsOpen).Select(entry => new WorkspaceSlotLedgerQuarantine(entry.DirId,
            entry.SlotId, entry.DirectoryGeneration, entry.Path, entry.TaskId, entry.Branch, entry.Head, entry.Reason, entry.Bytes,
            entry.At))]);

    private static void MapBound<TRequest, TReply>(RouteGroupBuilder group, string path,
        Func<RunnerWorkspaceSlotExecutor, TRequest, Guid, CancellationToken, Task<TReply>> run) where TRequest : class =>
        group.MapPost(path, (HttpContext context, DirectWorkspaceSlotRequest<TRequest> body) =>
            body.Request is null ? Task.FromResult(Results.BadRequest()) :
                RunAsync(context, (executor, ct) => run(executor, body.Request, body.StoreId, ct)));

    private static async Task<IResult> RunAsync<T>(HttpContext context, Func<RunnerWorkspaceSlotExecutor, CancellationToken, Task<T>> run)
    {
        if (context.RequestServices.GetRequiredService<DirectWorkspaceSlotHost>().Executor is not { } executor)
            return Results.NotFound();
        try
        {
            var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            return Results.Ok(await executor.RunDirectAsync(ct => run(executor, ct), context.RequestAborted, stopping));
        }
        catch (PhoneHomeAdmissionException ex)
        {
            // A Git refusal can include stderr. Return typed details without relaying that content.
            var capacity = WorkspaceSlotCodes.UnavailableDetail(WorkspaceSlotCodes.TaskCapacity);
            var detail = ex.Message == capacity ? capacity
                : WorkspaceSlotCodes.TryParseUnavailable(ex.Message, out var bound) ? WorkspaceSlotCodes.UnavailableDetail(bound)
                : ex.Message.Split(':', 2)[0] is { } code && code.All(ch => char.IsAsciiLetterLower(ch) || ch == '_')
                    ? code : ex.Code;
            return Results.Problem(detail, statusCode: ex.StatusCode, type: detail);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            return Results.Problem(statusCode: 503, type: "workspace_slot_unavailable");
        }
    }

    /// <summary>Loopback on both ends, no forwarding headers, a loopback Host: the server's direct connection. Also used by GitHub #256's repo-command routes.</summary>
    internal static bool IsDirectListener(HttpContext context) =>
        context.Connection.LocalIpAddress is { } local && IPAddress.IsLoopback(local)
        && context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
        && !context.Request.Headers.ContainsKey("Forwarded")
        && !context.Request.Headers.Keys.Any(key => key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))
        && (string.Equals(context.Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(context.Request.Host.Host.Trim('[', ']'), out var host) && IPAddress.IsLoopback(host));
}
