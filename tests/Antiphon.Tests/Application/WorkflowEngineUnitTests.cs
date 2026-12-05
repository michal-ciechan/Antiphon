using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1729 Phase 9: the workflow engine's create, execute, gate and resume logic over the in-memory workflow
/// engine store and unit of work. The PostgreSQL end-to-end cycle (the two-save insert that breaks the
/// Workflow.CurrentStageId / Stage.WorkflowId cycle) stays in <see cref="WorkflowEngineTests"/>.
/// </summary>
[Category("Unit")]
public sealed class WorkflowEngineUnitTests
{
    private readonly MockEventBus _eventBus = new();
    private readonly MockExecutor _mockExecutor = new();
    private readonly MockGitService _gitService = new();
    private readonly InMemoryWorkflowEngineTables _tables = new();
    private WorkflowEngine? _engine;

    private WorkflowEngine Engine => _engine ??= CreateEngine();

    private WorkflowEngine CreateEngine()
    {
        var unitOfWork = _tables.Database.OpenUnitOfWork();
        var store = new InMemoryWorkflowEngineStore(_tables, unitOfWork);
        var audit = new AuditService(
            new InMemoryWorkflowAuditStore(_tables, unitOfWork),
            unitOfWork,
            new InMemorySetBasedWriter(_tables.Database),
            Options.Create(new AuditSettings()));
        return new WorkflowEngine(
            store,
            unitOfWork,
            _mockExecutor,
            _eventBus,
            _gitService,
            Options.Create(new GitSettings()),
            NullLogger<WorkflowEngine>.Instance,
            audit);
    }

    private const string TwoStageYaml = """
        name: Test Workflow
        description: A test workflow with two stages
        stages:
          - name: Stage One
            executorType: mock
            gateRequired: false
            systemPrompt: Do stage one work
          - name: Stage Two
            executorType: mock
            gateRequired: false
            systemPrompt: Do stage two work
        """;

    private const string GatedWorkflowYaml = """
        name: Gated Workflow
        description: Workflow with a gate after stage one
        stages:
          - name: Stage One
            executorType: mock
            gateRequired: true
            systemPrompt: Produce first artifact
          - name: Stage Two
            executorType: mock
            gateRequired: false
            systemPrompt: Produce second artifact
        """;

    private (Guid TemplateId, Guid ProjectId) SeedTemplateAndProject(string yaml)
    {
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(),
            Name = "Test Template",
            Description = "For tests",
            YamlDefinition = yaml,
            IsBuiltIn = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _tables.Templates.Insert(template);

        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "Test Project",
            GitRepositoryUrl = "https://example.com/repo.git",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _tables.Projects.Insert(project);

        return (template.Id, project.Id);
    }

    private Workflow StoredWorkflow(Guid workflowId) =>
        _tables.Workflows.FirstOrDefault(w => w.Id == workflowId).ShouldNotBeNull();

    private List<Stage> StoredStages(Guid workflowId) =>
        _tables.Stages.Snapshot().Where(s => s.WorkflowId == workflowId).OrderBy(s => s.StageOrder).ToList();

    #region CreateWorkflowAsync

    [Test]
    public async Task CreateWorkflowAsync_ValidInputs_CreatesWorkflowAndStages()
    {
        var (templateId, projectId) = SeedTemplateAndProject(TwoStageYaml);

        var workflow = await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "initial context", null, null, null), CancellationToken.None);

        workflow.Name.ShouldBe("Test Workflow");
        workflow.TemplateId.ShouldBe(templateId);
        workflow.ProjectId.ShouldBe(projectId);
        workflow.InitialContext.ShouldBe("initial context");

        // Verify stages were created
        var stages = StoredStages(workflow.Id);

        stages.Count().ShouldBe(2);
        stages[0].Name.ShouldBe("Stage One");
        stages[0].StageOrder.ShouldBe(0);
        stages[1].Name.ShouldBe("Stage Two");
        stages[1].StageOrder.ShouldBe(1);
    }

    [Test]
    public async Task CreateWorkflowAsync_NoGates_CompletesFullExecution()
    {
        var (templateId, projectId) = SeedTemplateAndProject(TwoStageYaml);

        var workflow = await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "context", null, null, null), CancellationToken.None);

        // Reload to get latest state
        var refreshed = StoredWorkflow(workflow.Id);
        refreshed.Status.ShouldBe(WorkflowStatus.Completed);
        refreshed.CompletedAt.ShouldNotBeNull();

        // All stages should be completed
        foreach (var s in StoredStages(workflow.Id))
        {
            s.Status.ShouldBe(StageStatus.Completed);
        }
    }

    [Test]
    public async Task CreateWorkflowAsync_InvalidTemplate_ThrowsNotFoundException()
    {
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "P",
            GitRepositoryUrl = "https://example.com/repo.git",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _tables.Projects.Insert(project);

        var act = () => Engine.CreateWorkflowAsync(new CreateWorkflowRequest(Guid.NewGuid(), project.Id, null, "ctx", null, null, null), CancellationToken.None);

        await Should.ThrowAsync<NotFoundException>(act);
    }

    #endregion

    #region ExecuteNextStageAsync & MockExecutor

    [Test]
    public async Task ExecuteNextStageAsync_MockExecutor_ProducesPlaceholderArtifact()
    {
        var (templateId, projectId) = SeedTemplateAndProject(TwoStageYaml);

        await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "context", null, null, null), CancellationToken.None);

        // Verify stage executions were created
        var executions = _tables.Executions.Snapshot()
            .Where(se => se.Status == StageStatus.Completed)
            .ToList();

        executions.Count().ShouldBe(2);
        foreach (var e in executions)
        {
            e.GitTagName.ShouldNotBeNullOrEmpty();
            e.CompletedAt.ShouldNotBeNull();
        }
    }

    [Test]
    public async Task ExecuteNextStageAsync_PushesStageStartedAndCompletedEvents()
    {
        var (templateId, projectId) = SeedTemplateAndProject(TwoStageYaml);

        await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "context", null, null, null), CancellationToken.None);

        var stageStartedEvents = _eventBus.PublishedEvents
            .Where(e => e.EventName == "StageStarted")
            .ToList();

        var stageCompletedEvents = _eventBus.PublishedEvents
            .Where(e => e.EventName == "StageCompleted")
            .ToList();

        stageStartedEvents.Count().ShouldBe(2);
        stageCompletedEvents.Count().ShouldBe(2);
    }

    #endregion

    #region Gate Pausing

    [Test]
    public async Task CreateWorkflowAsync_GateRequired_PausesAtGateWaiting()
    {
        var (templateId, projectId) = SeedTemplateAndProject(GatedWorkflowYaml);

        var workflow = await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "context", null, null, null), CancellationToken.None);

        var refreshed = StoredWorkflow(workflow.Id);
        refreshed.Status.ShouldBe(WorkflowStatus.GateWaiting);

        // Only the first stage should be completed
        var stages = StoredStages(workflow.Id);

        stages[0].Status.ShouldBe(StageStatus.Completed);
        stages[1].Status.ShouldBe(StageStatus.Pending);
    }

    [Test]
    public async Task CreateWorkflowAsync_GateRequired_PushesGateReadyEvent()
    {
        var (templateId, projectId) = SeedTemplateAndProject(GatedWorkflowYaml);

        await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "context", null, null, null), CancellationToken.None);

        var gateReadyEvents = _eventBus.PublishedEvents
            .Where(e => e.EventName == "GateReady")
            .ToList();

        gateReadyEvents.Count().ShouldBe(1);
    }

    #endregion

    #region ResumeAfterGateAsync

    [Test]
    public async Task ResumeAfterGateAsync_CompletesRemainingStages()
    {
        var (templateId, projectId) = SeedTemplateAndProject(GatedWorkflowYaml);

        var workflow = await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "context", null, null, null), CancellationToken.None);

        // Should be paused at gate
        StoredWorkflow(workflow.Id).Status.ShouldBe(WorkflowStatus.GateWaiting);

        // Resume after gate approval
        await Engine.ResumeAfterGateAsync(workflow.Id, CancellationToken.None);

        StoredWorkflow(workflow.Id).Status.ShouldBe(WorkflowStatus.Completed);

        // All stages should be completed now
        foreach (var s in StoredStages(workflow.Id))
        {
            s.Status.ShouldBe(StageStatus.Completed);
        }
    }

    [Test]
    public async Task ResumeAfterGateAsync_NotGateWaiting_ThrowsConflict()
    {
        var (templateId, projectId) = SeedTemplateAndProject(TwoStageYaml);

        // This workflow has no gates, so it will complete immediately
        var workflow = await Engine.CreateWorkflowAsync(new CreateWorkflowRequest(templateId, projectId, null, "context", null, null, null), CancellationToken.None);

        var act = () => Engine.ResumeAfterGateAsync(workflow.Id, CancellationToken.None);

        await Should.ThrowAsync<ConflictException>(act);
    }

    #endregion
}
