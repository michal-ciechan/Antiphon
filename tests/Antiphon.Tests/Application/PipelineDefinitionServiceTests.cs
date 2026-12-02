using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.ValueObjects;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class PipelineDefinitionServiceTests
{
    [Test]
    [Arguments("Docs", "pipeline_stage_role_not_stage")]
    [Arguments("Custom", "pipeline_stage_role_not_stage")]
    [Arguments("Check", "pipeline_stage_role_not_stage")]
    [Arguments("Code twice", "pipeline_stage_role_duplicate")]
    [Arguments("empty", "pipeline_stages_empty")]
    [Arguments("board-api", "pipeline_stage_bundle_not_stage")]
    [Arguments("stage-nope", "pipeline_stage_bundle_unknown")]
    [Arguments("ship", "pipeline_stage_next_unknown")]
    [Arguments("mutation without Mutation", "pipeline_stage_next_not_in_revision")]
    public async Task Create_refuses_invalid_stages(string shape, string expected)
    {
        var store = new InMemoryPipelineDefinitionStore();
        var service = store.CreateService();
        IReadOnlyList<PipelineStageSpec> stages = shape switch
        {
            "Docs" => [new(AgentTaskRole.Docs, "stage-code", ["none"])],
            "Custom" => [new(AgentTaskRole.Custom, "stage-code", ["none"])],
            "Check" => [new(AgentTaskRole.Check, "stage-code", ["none"])],
            "Code twice" => [Code(), Code()],
            "empty" => [],
            "board-api" => [new(AgentTaskRole.Code, "board-api", ["none"])],
            "stage-nope" => [new(AgentTaskRole.Code, "stage-nope", ["none"])],
            "ship" => [new(AgentTaskRole.Code, "stage-code", ["ship"])],
            _ => [new(AgentTaskRole.Code, "stage-code", ["mutation"])]
        };
        var ex = await Should.ThrowAsync<ValidationException>(() => service.CreateAsync(
            new CreatePipelineDefinitionRequest("Bad " + shape, "", stages), CancellationToken.None));
        ex.Code.ShouldBe(expected);
        (await store.ListAsync(true, default)).ShouldBeEmpty();
    }

    [Test]
    [Arguments("code")]
    [Arguments("review-loop")]
    [Arguments("review-terminal")]
    [Arguments("standard")]
    public async Task Create_accepts_valid_shapes_and_rejects_bad_or_taken_names(string shape)
    {
        var store = new InMemoryPipelineDefinitionStore();
        var service = store.CreateService();
        IReadOnlyList<PipelineStageSpec> stages = shape switch
        {
            "review-loop" => [new(AgentTaskRole.Review, "stage-review", ["review"])],
            "review-terminal" => [new(AgentTaskRole.Review, "stage-review", ["land", "decide", "none"])],
            "standard" => PipelineDefinitions.StandardPipeline,
            _ => [Code()]
        };
        var created = await service.CreateAsync(new("Mine", "description", stages), CancellationToken.None);
        created.Source.ShouldBe(PipelineDefinitionSource.Custom);
        created.ActiveRevision!.RevisionNumber.ShouldBe(1);
        created.ActiveRevisionId.ShouldBe(created.ActiveRevision.Id);
        created.ActiveRevision.Stages.Select(s => s.Role).ShouldBe(stages.Select(s => s.Role));
        (await Should.ThrowAsync<ConflictException>(() => service.CreateAsync(
            new("Mine", "", [Code()]), CancellationToken.None))).Code.ShouldBe("pipeline_definition_name_taken");
        foreach (var name in new[] { "", new string('x', 201) })
            (await Should.ThrowAsync<ValidationException>(() => service.CreateAsync(
                new(name, "", [Code()]), CancellationToken.None))).Code.ShouldBe("pipeline_definition_name_invalid");
    }

    internal static PipelineStageSpec Code() => new(AgentTaskRole.Code, "stage-code", ["code", "decide"]);
}
