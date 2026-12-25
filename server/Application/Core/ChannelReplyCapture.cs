using Antiphon.Messaging;

namespace Antiphon.Server.Application.Services;

/// <summary>Pure turn description. Paths are retained as descriptors, never opened here.</summary>
public sealed record ChannelReplyBodyDescriptor(string OriginalResponse, string Text,
    IReadOnlyList<string> AttachmentPaths)
{
    public IReadOnlyList<Guid> BundleTaskIds { get; init; } = [];
    public bool RequiresAttachment { get; init; }
    public int? MaxTextChars { get; init; }
}

public sealed record ChannelReplyTaskDescriptor(Guid TaskId, string? BundleDirectory);

public sealed record ChannelReplyProfileDescriptor(string Name, Guid ProjectId, Guid AgentId,
    string? PromptWorkspace, string PromptFile, string Trigger, int TimeoutSeconds, int MaxPending);

/// <summary>Versioned, bounded intent. Attachment bytes belong to the later file snapshot.</summary>
public sealed record ChannelReplyCapture(int Version, ChannelReply Route,
    ChannelReplyBodyDescriptor Body, IReadOnlyList<Guid> MemberIds,
    IReadOnlyList<ChannelReplyTaskDescriptor> Tasks, ChannelReplyProfileDescriptor? Profile,
    long MaxAttachmentBytes)
{
    public IReadOnlyList<string> AttachmentRoots { get; init; } = [];
}

public sealed record ChannelReplyPrepared(ChannelReply Reply, string PromptText,
    string PromptRevision, string? SourceManifestJson)
{
    public IReadOnlyList<ChannelReplyBundleSnapshot> Bundles { get; init; } = [];
}

public sealed record ChannelReplyBundleSnapshot(Guid TaskId, string Directory,
    SourceManifest Manifest);
