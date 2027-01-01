using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// CARD-0665 D-1/D-2: the allowlist that classifies each git-ignored path in a source worktree
/// before guarded removal. A protected name refuses removal wherever it sits; otherwise evidence is
/// copied to the retained report root first, disposable content is deleted with the tree, and any
/// path matching neither list is protected and refuses removal. Patterns are worktree-relative globs with <c>/</c> separators (<c>**</c>, <c>*</c>,
/// <c>?</c>). A null list uses the code default; an empty list matches nothing.
/// </summary>
public sealed class WorktreeCleanupSettings
{
    public static IReadOnlyList<string> DefaultDisposableIgnored { get; } =
    [
        "**/bin/**", "**/obj/**", "**/bin-*/**", "**/node_modules/**", "**/dist/**",
        "**/storybook-static/**", "**/.tmp/**", "**/out/**", ".antiphon-cache/**",
        ".antiphon/inbox/*.md", ".antiphon/task-*-brief.md", ".antiphon/task-*-refinement-*.md",
    ];

    /// <summary>
    /// CARD-1446 D-4 (S4b): <c>**/.antiphon/**</c> makes every unlisted <c>.antiphon</c> spill evidence
    /// (retained by copy, then deleted with the tree) instead of protected (tree kept forever). Protected
    /// names still win first, and the explicit <c>.antiphon</c> disposable patterns win over this catch-all.
    /// </summary>
    public static IReadOnlyList<string> DefaultRetainedIgnored { get; } =
    [
        ".antiphon/task-????????.md", ".antiphon/**/*.trx", ".antiphon/*checkpoints*/**", "**/.antiphon/**",
    ];

    /// <summary>
    /// Secret or user-local names that refuse removal wherever they sit, including inside a
    /// disposable directory such as <c>server/bin-x/appsettings.Development.json</c>. They win over
    /// both other lists. Configuration can only add to these; it cannot remove one.
    /// CARD-1718 A-D3: a secret-shaped name is on this floor, never the disposable allowlist, at any
    /// depth. A match keeps the tree (<c>ignored_content_preserved</c>), the same hold as any other
    /// default-deny path. It is not evidence: evidence is copied and then deleted with the tree.
    /// The floor is <see cref="IgnoredSecretFloor.Patterns"/>: <c>.env</c> names and their descendants,
    /// <c>*.pem</c>, <c>*.key</c>, <c>*.pfx</c>, <c>*.p12</c>, <c>*.jks</c>, <c>*.kdbx</c>,
    /// <c>id_rsa*</c>, <c>id_ed25519*</c>, <c>credentials*</c>, <c>.npmrc</c>, <c>.netrc</c>,
    /// <c>.git-credentials</c>, <c>.pgpass</c>, <c>secrets.json</c>, <c>kubeconfig</c> and
    /// <c>.docker/config.json</c>, each with a <c>/**</c> companion so a secret-named directory
    /// keeps the files under it (<c>bin/credentials/token</c>, <c>bin/tls.pem/token</c>).
    /// <c>.aws/credentials</c> is the <c>credentials*</c> rule. <c>*.token</c> is intentionally
    /// absent. The existing <c>**/appsettings.*.json</c> rule is also shared with active retention.
    /// </summary>
    public static IReadOnlyList<string> DefaultProtectedIgnored { get; } =
    [
        "**/.claude/**", "**/*.user", "**/*.local.json",
        "**/.antiphon/report.md", "**/.antiphon/deliverables/**",
        ..IgnoredSecretFloor.Patterns,
        "logs/**", "backups/**", ".superpowers/**", ".memsearch/**", "tests/Antiphon.E2E/TestOutput/**",
    ];

    /// <summary>Operator additions to <see cref="DefaultProtectedIgnored"/>.</summary>
    public string[]? ProtectedIgnored { get; set; }

    /// <summary>Deleted with the tree by guarded removal's no-follow delete.</summary>
    public string[]? DisposableIgnored { get; set; }

    /// <summary>Evidence: byte-copied to the retained report root before the tree is removed.</summary>
    public string[]? RetainedIgnored { get; set; }

    /// <summary>
    /// CARD-1446 D-4 (S4a): where <c>FileSystemEvidenceRetention</c> copies evidence before removal, as
    /// <c>&lt;root&gt;/&lt;taskId:N&gt;/&lt;attemptId:N&gt;/&lt;relative&gt;</c>. Null or whitespace derives
    /// <c>Path.Combine(WorktreeRoots.Resolve(GitSettings), ".retained")</c> (CARD-2244).
    /// <see cref="WorktreeRoots"/> resolves <c>Git:WorktreeBasePath</c> once for creation and cleanup:
    /// an absolute value is only normalised by <c>Path.GetFullPath</c>; a relative value resolves under
    /// <c>AppContext.BaseDirectory</c>, never the process working directory. A configured
    /// <c>WorktreeCleanup:RetainedEvidenceRoot</c> is that root as given.
    /// <c>FileSystemEvidenceRetention</c> refuses a relative root, a root that is the worktree or
    /// inside it, and a blank root when <c>Git:WorktreeBasePath</c> is also blank (CARD-1468).
    /// Retained copies are never deleted by code.
    /// </summary>
    public string? RetainedEvidenceRoot { get; set; }

    /// <summary>Total evidence bytes one removal may retain. Default 64 MiB.</summary>
    public long MaxRetainedEvidenceBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Evidence files one removal may retain. Default 500.</summary>
    public int MaxRetainedEvidenceFiles { get; set; } = 500;

    public IReadOnlyList<string> EffectiveDisposableIgnored => DisposableIgnored ?? DefaultDisposableIgnored;

    public IReadOnlyList<string> EffectiveRetainedIgnored => RetainedIgnored ?? DefaultRetainedIgnored;

    /// <summary>The defaults plus any operator additions; an empty or null list keeps the defaults.</summary>
    public IReadOnlyList<string> EffectiveProtectedIgnored =>
        [.. DefaultProtectedIgnored, .. (ProtectedIgnored ?? []).Where(p => !DefaultProtectedIgnored.Contains(p, StringComparer.Ordinal))];
}
