namespace Antiphon.Server.Application.Services;

public enum PipelineScopeKind
{
    Fleet,
    Project,
    NullBucket,
}

public readonly record struct PipelineScope(PipelineScopeKind Kind, Guid? ProjectId)
{
    public static PipelineScope Fleet => new(PipelineScopeKind.Fleet, null);

    public static PipelineScope NullBucket => new(PipelineScopeKind.NullBucket, null);
}
