using Antiphon.Resilience;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Resilience;
using System.Net.Http.Headers;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public class ProjectService
{
    private readonly IProjectStore _store;
    private readonly IProjectRuntimeStore _runtime;
    private readonly IUnitOfWork _unitOfWork;
    private readonly CardTaskFileService? _cardFiles;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GithubSettings _githubSettings;
    private readonly ILogger<ProjectService> _logger;
    private readonly ProjectReadinessCache? _readinessCache;
    private readonly IEventBus? _eventBus;
    private readonly DelegationSettings _delegation;
    private readonly TimeProvider _time;
    private readonly IOptionsMonitor<ResilienceSettings>? _resilience;
    private readonly ProjectCardFileWarningCache? _cardFileWarnings;

    public ProjectService(
        IProjectStore store,
        IProjectRuntimeStore runtime,
        IUnitOfWork unitOfWork,
        IHttpClientFactory httpClientFactory,
        IOptions<GithubSettings> githubSettings,
        ILogger<ProjectService> logger,
        ProjectReadinessCache? readinessCache = null,
        IEventBus? eventBus = null,
        CardTaskFileService? cardFiles = null,
        IOptions<DelegationSettings>? delegation = null,
        TimeProvider? time = null,
        IOptionsMonitor<ResilienceSettings>? resilience = null,
        ProjectCardFileWarningCache? cardFileWarnings = null)
    {
        _store = store;
        _runtime = runtime;
        _unitOfWork = unitOfWork;
        _cardFiles = cardFiles;
        _httpClientFactory = httpClientFactory;
        _githubSettings = githubSettings.Value;
        _logger = logger;
        _readinessCache = readinessCache;
        _eventBus = eventBus;
        _delegation = delegation?.Value ?? new DelegationSettings();
        _time = time ?? TimeProvider.System;
        _resilience = resilience;
        _cardFileWarnings = cardFileWarnings;
    }

    public async Task<List<ProjectDto>> GetAllAsync(CancellationToken cancellationToken) =>
        await GetAllAsync(includeArchived: false, cancellationToken);

    public async Task<List<ProjectDto>> GetAllAsync(bool includeArchived, CancellationToken cancellationToken)
    {
        var projects = await _store.ListAsync(includeArchived, cancellationToken);

        var results = new List<ProjectDto>();
        foreach (var project in projects)
            results.Add(_cardFileWarnings is null || _cardFiles is null
                ? await WithWarningsAsync(project, false, cancellationToken)
                : await WithRememberedWarningsAsync(project, _cardFiles, _cardFileWarnings, cancellationToken));
        return results;
    }

    // CARD-2928: the list serves each project's remembered card-file warnings (ProjectCardFileWarningCache) instead of running the
    // Git checks for every project on every call. A single project, a create and an update still work them out at once.
    private async Task<ProjectDto> WithRememberedWarningsAsync(
        Project project, CardTaskFileService cardFiles, ProjectCardFileWarningCache remembered, CancellationToken ct)
    {
        var dto = ToDto(project) with { Pipeline = await _runtime.ResolvePipelineAsync(project, ct) };
        try
        {
            var inputs = await cardFiles.ProjectWarningInputsAsync(project, ct);
            var warnings = await remembered.GetAsync(project.Id, inputs, token => cardFiles.ProjectWarningsAsync(project.Id, false, token), ct);
            return dto with { CardFileWarnings = warnings };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return dto with { CardFileWarnings = ["status_unavailable"] }; }
    }

    public async Task<ProjectDto> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var project = await _store.FindAsync(id, cancellationToken)
            ?? throw new NotFoundException(nameof(Project), id);

        return await WithWarningsAsync(project, false, cancellationToken);
    }

    public async Task<ProjectDto> SetPipelineAsync(Guid id, Guid? definitionId, CancellationToken ct)
    {
        var project = await _store.FindAsync(id, ct)
            ?? throw new NotFoundException(nameof(Project), id);
        if (definitionId is { } selected)
        {
            var definition = await _store.FindPipelineAsync(selected, ct)
                ?? throw new NotFoundException(nameof(PipelineDefinition), selected);
            if (definition.ArchivedAt is not null)
                throw new ConflictException($"Pipeline definition '{definition.Name}' is archived.", "pipeline_definition_archived");
        }
        project.DefaultPipelineDefinitionId = definitionId;
        project.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        await _unitOfWork.SaveAsync(ct);
        return await WithWarningsAsync(project, false, ct);
    }

    public async Task<ProjectDto> CreateAsync(
        CreateProjectRequest request, CancellationToken cancellationToken)
    {
        ValidateRequest(request.Name, request.GitRepositoryUrl, request.LocalRepositoryPath);
        ValidateVisibility(request.RepositoryVisibility);
        var defaultWorkerWorkspace = ParseWorkerWorkspace(request.DefaultWorkerWorkspace);
        _cardFiles?.ValidateProjectTarget(request.LocalRepositoryPath);

        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            RepositoryVisibility = request.RepositoryVisibility ?? RepositoryVisibility.Unknown,
            GitRepositoryUrl = request.GitRepositoryUrl,
            LocalRepositoryPath = string.IsNullOrWhiteSpace(request.LocalRepositoryPath)
                ? null
                : request.LocalRepositoryPath,
            BaseBranch = string.IsNullOrWhiteSpace(request.BaseBranch) ? "master" : request.BaseBranch,
            ConstitutionPath = request.ConstitutionPath ?? "AGENTS.md;CLAUDE.md;README.md",
            GitHubIntegrationEnabled = request.GitHubIntegrationEnabled,
            NotificationsEnabled = request.NotificationsEnabled,
            DefaultWorkerWorkspace = defaultWorkerWorkspace,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            DefaultLaunchEnvJson = request.DefaultLaunchEnv is null
                ? "{}"
                : AgentLaunchEnv.Serialize(
                    AgentLaunchEnv.ValidateOverride(request.DefaultLaunchEnv, "defaultLaunchEnv")),
            ProviderEndpointsJson = request.ProviderEndpoints is null
                ? "{}"
                : ProviderEndpointSettings.SerializeMap(
                    ProviderEndpointSettings.ValidateMap(request.ProviderEndpoints, "providerEndpoints")),
        };

        _store.Add(project);
        await _unitOfWork.SaveAsync(cancellationToken);
        _readinessCache?.Remove(project.Id);
        _cardFiles?.InvalidateBoardLookups();
        _cardFileWarnings?.Remove(project.Id);

        if (_eventBus is not null) await _eventBus.PublishToAllAsync("BoardChanged", new { projectId = project.Id }, cancellationToken);

        _logger.LogInformation("Created project {ProjectName} ({ProjectId})", project.Name, project.Id);

        return await WithProviderEndpointWarningsAsync(
            await WithWarningsAsync(project, true, cancellationToken), project, cancellationToken);
    }

    public async Task<ProjectDto> UpdateAsync(
        Guid id, UpdateProjectRequest request, CancellationToken cancellationToken)
    {
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterProjectAsync(id, true, request.LocalRepositoryPath, cancellationToken);
        var project = await _store.FindAsync(id, cancellationToken)
            ?? throw new NotFoundException(nameof(Project), id);

        ValidateRequest(request.Name, request.GitRepositoryUrl, request.LocalRepositoryPath);
        ValidateVisibility(request.RepositoryVisibility);
        var defaultWorkerWorkspace = ParseWorkerWorkspace(request.DefaultWorkerWorkspace);

        await _store.ReloadAsync(project, cancellationToken);
        _cardFiles?.ValidateProjectTarget(request.LocalRepositoryPath);
        var pathChanged = !SamePath(project.LocalRepositoryPath, request.LocalRepositoryPath);
        var targetChanged = pathChanged || !string.Equals(project.GitRepositoryUrl, request.GitRepositoryUrl, StringComparison.Ordinal);
        if (pathChanged && _cardFiles is not null)
            await _cardFiles.ValidateProjectTargetChangeAsync(id, request.LocalRepositoryPath, cancellationToken);
        if (pathChanged && _cardFiles is not null) await _cardFiles.EnsureDrainedAsync(id, null, cancellationToken);
        if (pathChanged)
        {
            // Old ownership has been drained; the next reconciliation may pin the new target.
            foreach (var board in await _store.ListBoardsAsync(id, cancellationToken))
            {
                board.CardFilesRepositoryPath = null;
                board.CardFilesDirectorySlug = null;
            }
        }
        if (request.RepositoryVisibility is { } visibility) project.RepositoryVisibility = visibility;
        else if (targetChanged) project.RepositoryVisibility = RepositoryVisibility.Unknown;
        project.Name = request.Name;
        project.GitRepositoryUrl = request.GitRepositoryUrl;
        project.LocalRepositoryPath = string.IsNullOrWhiteSpace(request.LocalRepositoryPath)
            ? null
            : request.LocalRepositoryPath;
        project.BaseBranch = string.IsNullOrWhiteSpace(request.BaseBranch) ? "master" : request.BaseBranch;
        project.ConstitutionPath = request.ConstitutionPath ?? "AGENTS.md;CLAUDE.md;README.md";
        project.GitHubIntegrationEnabled = request.GitHubIntegrationEnabled;
        project.NotificationsEnabled = request.NotificationsEnabled;
        if (request.DefaultLaunchEnv is not null)
        {
            project.DefaultLaunchEnvJson = AgentLaunchEnv.Serialize(
                AgentLaunchEnv.ValidateOverride(request.DefaultLaunchEnv, "defaultLaunchEnv"));
        }
        // CARD-0167 S2. Null leaves the map alone; an empty map is the explicit clear. A refused
        // entry throws before SaveChanges, so nothing half-validated is stored.
        if (request.ProviderEndpoints is not null)
        {
            project.ProviderEndpointsJson = ProviderEndpointSettings.SerializeMap(
                ProviderEndpointSettings.ValidateMap(request.ProviderEndpoints, "providerEndpoints"));
        }

        var parsedProjectCommit = CommitOnSettlePolicyResolver.ParseProjectValue(
            request.CommitOnSettle, leaveUnchangedWhenNull: true, out var leaveCommitOnSettle);
        if (!leaveCommitOnSettle)
            project.CommitOnSettle = parsedProjectCommit;
        if (request.DefaultWorkerWorkspace is not null)
            project.DefaultWorkerWorkspace = defaultWorkerWorkspace;

        project.UpdatedAt = DateTime.UtcNow;

        await _unitOfWork.SaveAsync(cancellationToken);
        _readinessCache?.Remove(project.Id);
        _cardFiles?.InvalidateBoardLookups();
        _cardFileWarnings?.Remove(project.Id);

        _logger.LogInformation("Updated project {ProjectName} ({ProjectId})", project.Name, project.Id);

        if (_eventBus is not null) await _eventBus.PublishToAllAsync("BoardChanged", new { projectId = id }, cancellationToken);
        fileLease?.Dispose();
        return await WithProviderEndpointWarningsAsync(
            await WithWarningsAsync(project, pathChanged, cancellationToken), project, cancellationToken);
    }

    /// <summary>
    /// Reports what deleting this project would destroy or detach, without touching anything.
    /// </summary>
    public async Task<ProjectDeletionImpactDto> GetDeletionImpactAsync(
        Guid id, CancellationToken cancellationToken)
    {
        var project = await _store.FindSnapshotAsync(id, cancellationToken)
            ?? throw new NotFoundException(nameof(Project), id);

        var counts = await _runtime.MeasureAsync(id, cancellationToken);
        return ToImpactDto(project, counts);
    }

    /// <summary>
    /// Deletes a project. A project that owns boards or cards refuses unless
    /// <paramref name="force"/> is set, and then takes the whole board subtree with it; agents are
    /// detached rather than deleted. Orchestrator workflows block the delete outright — see
    /// <see cref="BlockersFor"/>.
    /// </summary>
    public async Task DeleteAsync(Guid id, bool force, CancellationToken cancellationToken)
    {
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterProjectAsync(id, true, null, cancellationToken);
        var project = await _store.FindAsync(id, cancellationToken)
            ?? throw new NotFoundException(nameof(Project), id);

        if (_cardFiles is not null) await _cardFiles.EnsureDrainedAsync(id, null, cancellationToken);
        var counts = await _runtime.MeasureAsync(id, cancellationToken);
        var impact = ToImpactDto(project, counts);

        if (!impact.CanDelete)
            throw new ConflictException($"'{project.Name}' cannot be deleted: {string.Join(" ", impact.Blockers)}");

        if (impact.RequiresConfirmation && !force)
        {
            throw new ConflictException(
                $"'{project.Name}' still has {Describe(counts)}. "
                + "Deleting it removes all of that. Re-send with force=true to confirm.");
        }

        await _runtime.DeleteCascadeAsync(id, _time.GetUtcNow().UtcDateTime, cancellationToken);
        _readinessCache?.Remove(id);
        _cardFiles?.InvalidateBoardLookups();
        _cardFileWarnings?.Remove(id);
        if (_eventBus is not null) await _eventBus.PublishToAllAsync("BoardChanged", new { projectId = id, deleted = true }, cancellationToken);

        _logger.LogInformation(
            "Deleted project {ProjectName} ({ProjectId}) with {BoardCount} board(s) and {CardCount} card(s)",
            project.Name, project.Id, counts.BoardCount, counts.CardCount);
    }

    public async Task<ProjectDto> ArchiveAsync(
        Guid id, ArchiveProjectRequest request, CancellationToken cancellationToken)
    {
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterProjectAsync(id, true, null, cancellationToken);
        EntityArchive.Validate(request.Reason, request.ArchivedBy);

        var project = await _store.FindAsync(id, cancellationToken)
            ?? throw new NotFoundException(nameof(Project), id);
        await _store.ReloadAsync(project, cancellationToken);
        if (project.ArchivedAt is not null)
            throw new ConflictException($"Project '{project.Name}' is already archived.");

        await _runtime.EnsureArchiveableAsync(project, cancellationToken);

        var now = DateTime.UtcNow;
        project.ArchivedAt = now;
        project.ArchivedReason = request.Reason.Trim();
        project.ArchivedBy = string.IsNullOrWhiteSpace(request.ArchivedBy) ? null : request.ArchivedBy.Trim();
        project.UpdatedAt = now;
        await _unitOfWork.SaveAsync(cancellationToken);
        _readinessCache?.Remove(project.Id);
        _cardFiles?.InvalidateBoardLookups();
        _cardFileWarnings?.Remove(project.Id);
        if (_eventBus is not null)
            await _eventBus.PublishToAllAsync("BoardChanged", new { projectId = project.Id, archived = true }, cancellationToken);

        _logger.LogInformation("Archived project {ProjectName} ({ProjectId})", project.Name, project.Id);
        fileLease?.Dispose();
        return await WithWarningsAsync(project, false, cancellationToken);
    }

    public async Task<ProjectDto> UnarchiveAsync(
        Guid id, UnarchiveProjectRequest request, CancellationToken cancellationToken)
    {
        using var fileLease = _cardFiles is null ? null : await _cardFiles.EnterProjectAsync(id, true, null, cancellationToken);
        EntityArchive.Validate(request.Reason, request.UnarchivedBy);

        var project = await _store.FindAsync(id, cancellationToken)
            ?? throw new NotFoundException(nameof(Project), id);
        await _store.ReloadAsync(project, cancellationToken);
        if (project.ArchivedAt is null)
            throw new ConflictException($"Project '{project.Name}' is not archived.");

        project.ArchivedAt = null;
        project.ArchivedReason = null;
        project.ArchivedBy = null;
        project.UpdatedAt = DateTime.UtcNow;
        await _unitOfWork.SaveAsync(cancellationToken);
        _readinessCache?.Remove(project.Id);
        _cardFiles?.InvalidateBoardLookups();
        _cardFileWarnings?.Remove(project.Id);
        if (_eventBus is not null)
            await _eventBus.PublishToAllAsync("BoardChanged", new { projectId = project.Id, archived = false }, cancellationToken);

        _logger.LogInformation("Unarchived project {ProjectName} ({ProjectId})", project.Name, project.Id);
        fileLease?.Dispose();
        return await WithWarningsAsync(project, false, cancellationToken);
    }

    private static ProjectDeletionImpactDto ToImpactDto(Project project, ProjectImpactCounts counts) =>
        new(
            project.Id,
            project.Name,
            counts.BoardCount,
            counts.CardCount,
            counts.OpenCardCount,
            counts.RunningSessionCount,
            counts.AgentCount,
            counts.WorkflowCount,
            BlockersFor(counts));

    /// <summary>
    /// Orchestrator workflows anchor cost-ledger entries through a Restrict FK — financial records
    /// that must not disappear behind a confirmation checkbox. They have their own delete screen,
    /// which knows how to unwind them; until they are gone the project stays.
    /// </summary>
    private static IReadOnlyList<string> BlockersFor(ProjectImpactCounts counts)
    {
        var blockers = new List<string>();
        if (counts.WorkflowCount > 0)
        {
            blockers.Add(
                $"{Plural(counts.WorkflowCount, "workflow")} still reference it — delete those first.");
        }

        return blockers;
    }

    private static string Describe(ProjectImpactCounts counts)
    {
        var parts = new List<string>();
        if (counts.BoardCount > 0)
            parts.Add(Plural(counts.BoardCount, "board"));
        if (counts.CardCount > 0)
        {
            parts.Add(counts.OpenCardCount > 0
                ? $"{Plural(counts.CardCount, "card")} ({counts.OpenCardCount} still open)"
                : Plural(counts.CardCount, "card"));
        }
        if (counts.RunningSessionCount > 0)
            parts.Add($"{Plural(counts.RunningSessionCount, "running session")}");
        if (counts.AgentCount > 0)
            parts.Add($"{Plural(counts.AgentCount, "agent")} attached (they will be detached, not deleted)");

        return parts.Count == 0 ? "attached work" : string.Join(", ", parts);
    }

    private static string Plural(int count, string noun) =>
        count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>
    /// Validates git repository connectivity by attempting an HTTP HEAD request to the URL.
    /// For git:// or SSH URLs, falls back to checking URL format validity.
    /// </summary>
    public async Task<TestGitConnectivityResult> TestGitConnectivityAsync(
        string gitRepositoryUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gitRepositoryUrl))
        {
            return new TestGitConnectivityResult(false, "Git repository URL is required.");
        }

        try
        {
            // For HTTPS URLs, try an HTTP HEAD request to validate reachability
            if (gitRepositoryUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                gitRepositoryUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                var unnamed = _httpClientFactory.CreateClient();
                var client = ResilienceReadClients.Select(
                    _httpClientFactory, unnamed, ResilienceClientNames.GitConnectivityRead);
                if (!ReferenceEquals(client, unnamed))
                    unnamed.Dispose();
                var budget = ResilienceBudget.Start(
                    _time, _resilience?.CurrentValue ?? new ResilienceSettings(), ResilienceProfiles.GitConnectivity);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(budget.Duration);

                var url = gitRepositoryUrl.TrimEnd('/');
                if (!url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                {
                    url += ".git";
                }
                url += "/info/refs?service=git-upload-pack";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                ResilienceRequest.Stamp(request, ResilienceOperations.GitConnectivity, budget);

                // Add PAT auth directly on the request if the URL is on the configured GitHub host
                if (_githubSettings.Enabled && !string.IsNullOrEmpty(_githubSettings.PersonalAccessToken))
                {
                    var repoHost = new Uri(gitRepositoryUrl).Host;
                    var githubHost = new Uri(_githubSettings.BaseUrl).Host;
                    if (string.Equals(repoHost, githubHost, StringComparison.OrdinalIgnoreCase))
                    {
                        var credentials = Convert.ToBase64String(
                            System.Text.Encoding.ASCII.GetBytes($"x:{_githubSettings.PersonalAccessToken}"));
                        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                        _logger.LogDebug("Added Basic auth for git connectivity test to {Host}", repoHost);
                    }
                }

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);

                if (response.IsSuccessStatusCode)
                {
                    return new TestGitConnectivityResult(true, "Repository is reachable.");
                }

                return new TestGitConnectivityResult(false,
                    $"Repository returned HTTP {(int)response.StatusCode}. Verify the URL and access permissions.");
            }

            // For SSH or git:// URLs, validate format only
            if (gitRepositoryUrl.StartsWith("git@", StringComparison.OrdinalIgnoreCase) ||
                gitRepositoryUrl.StartsWith("git://", StringComparison.OrdinalIgnoreCase) ||
                gitRepositoryUrl.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
            {
                return new TestGitConnectivityResult(true,
                    "SSH/git URL format is valid. Connectivity will be verified when the repository is cloned.");
            }

            return new TestGitConnectivityResult(false,
                "Unrecognized URL scheme. Use HTTPS, SSH, or git:// URLs.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Git connectivity test failed for {Url}", gitRepositoryUrl);
            return new TestGitConnectivityResult(false, $"Connection failed: {ex.Message}");
        }
        catch (TaskCanceledException)
        {
            return new TestGitConnectivityResult(false, "Connection timed out.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected error testing git connectivity for {Url}", gitRepositoryUrl);
            return new TestGitConnectivityResult(false, $"Unexpected error: {ex.Message}");
        }
    }

    private static void ValidateVisibility(RepositoryVisibility? visibility)
    {
        if (visibility is { } value && !Enum.IsDefined(value))
            throw new ValidationException("repositoryVisibility", "repositoryVisibility must be Unknown, Private or Public.");
    }

    private static bool SamePath(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right)
        || !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
            && string.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static void ValidateRequest(string name, string gitRepositoryUrl, string? localRepositoryPath)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(name))
        {
            errors["name"] = ["Name is required."];
        }

        var hasLocalPath = !string.IsNullOrWhiteSpace(localRepositoryPath);
        if (string.IsNullOrWhiteSpace(gitRepositoryUrl))
        {
            if (!hasLocalPath)
            {
                errors["gitRepositoryUrl"] = ["Git repository URL is required when no local path is set."];
            }
        }
        else if (!Uri.TryCreate(gitRepositoryUrl, UriKind.Absolute, out _) &&
                 !gitRepositoryUrl.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            errors["gitRepositoryUrl"] = ["Git repository URL must be a valid URL."];
        }

        if (errors.Count > 0)
        {
            throw new ValidationException(errors);
        }
    }

    /// <summary>
    /// CARD-0167 D-8: after a save, name (never resolve) any endpoint key that exists at neither
    /// project nor global scope. Save responses only; the launch is the loud gate.
    /// </summary>
    private async Task<ProjectDto> WithProviderEndpointWarningsAsync(ProjectDto dto, Project project, CancellationToken ct)
    {
        var endpoints = ProviderEndpointSettings.ParseMap(project.ProviderEndpointsJson);
        if (endpoints.Count == 0)
            return dto;
        var warnings = await _runtime.MissingKeyWarningsAsync(project.Id, endpoints, ct);
        return warnings.Count == 0 ? dto : dto with { Warnings = [.. dto.Warnings, .. warnings] };
    }

    private async Task<ProjectDto> WithWarningsAsync(Project project, bool install, CancellationToken ct)
    {
        var dto = ToDto(project) with
        {
            Pipeline = await _runtime.ResolvePipelineAsync(project, ct)
        };
        if (_cardFiles is null) return dto;
        try { return dto with { CardFileWarnings = await _cardFiles.ProjectWarningsAsync(project.Id, install, ct) }; }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return dto with { CardFileWarnings = [install ? "card_files_ignore_missing" : "status_unavailable"] }; }
    }

    private ProjectDto ToDto(Project entity) =>
        new(
            entity.Id,
            entity.Name,
            entity.GitRepositoryUrl,
            entity.LocalRepositoryPath,
            entity.BaseBranch,
            entity.ConstitutionPath,
            entity.GitHubIntegrationEnabled,
            entity.NotificationsEnabled,
            entity.CreatedAt,
            entity.UpdatedAt,
            AgentLaunchEnv.Parse(entity.DefaultLaunchEnvJson),
            entity.ArchivedAt,
            entity.ArchivedReason,
            entity.ArchivedBy)
        {
            RepositoryVisibility = entity.RepositoryVisibility,
            CommitOnSettle = CommitOnSettlePolicyResolver.FormatProjectValue(entity.CommitOnSettle),
            EffectiveCommitOnSettle = entity.CommitOnSettle ?? _delegation.CommitOnSettle,
            DefaultWorkerWorkspace = entity.DefaultWorkerWorkspace?.ToString(),
            GlobalDefaultWorkerWorkspace = _delegation.DefaultWorkerWorkspace.ToString(),
            EffectiveWorkerWorkspace = (entity.DefaultWorkerWorkspace ?? _delegation.DefaultWorkerWorkspace).ToString(),
            DispatchHonorsWorkspaceDefault = false, // S3 will connect this preference to task admission.
            DefaultPipelineDefinitionId = entity.DefaultPipelineDefinitionId,
            ProviderEndpoints = ProviderEndpointSettings.ParseMap(entity.ProviderEndpointsJson),
        };

    private static WorkspaceMode? ParseWorkerWorkspace(string? value)
    {
        if (value is null || string.Equals(value, "Inherit", StringComparison.OrdinalIgnoreCase))
            return null;
        if (Enum.TryParse<WorkspaceMode>(value, true, out var parsed)
            && parsed is WorkspaceMode.Shared or WorkspaceMode.Worktree
            && !int.TryParse(value, out _))
            return parsed;
        throw new ValidationException("DefaultWorkerWorkspace",
            $"'{value}' is not a project defaultWorkerWorkspace value. Use Shared, Worktree, or Inherit.");
    }
}

public record TestGitConnectivityResult(bool Success, string Message);
