using Antiphon.Server.Application.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Answers <see cref="DelegationWorkspaceResolver"/>'s one git question, which checkout a directory is in, from the shared
/// <see cref="InMemoryGitRepository"/> model instead of a <c>git rev-parse --show-toplevel</c> child. A new fake knows no
/// checkout, so every directory answers null, as git does for a plain temp folder; a test declares the checkouts it needs.
/// RepoToplevelFidelityTests holds these answers to the production resolver.
/// <para>
/// Use it when the answer is only setup. A test about how git spells a path, links, real worktrees or repository
/// contents keeps the production resolver: this fake returns a root as it was declared and follows no link.
/// </para>
/// </summary>
internal sealed class FakeRepoToplevel
{
    private readonly Lock _gate = new();

    public FakeRepoToplevel() : this(new InMemoryGitRepository()) { }

    /// <param name="repository">A model to share with another adapter.</param>
    public FakeRepoToplevel(InMemoryGitRepository repository) => Repository = repository;

    /// <summary>The shared repository model this adapter answers from.</summary>
    public InMemoryGitRepository Repository { get; }

    /// <summary>The production resolver with its git question answered here.</summary>
    public DelegationWorkspaceResolver CreateResolver() =>
        new(NullLogger<DelegationWorkspaceResolver>.Instance, GetToplevelAsync);

    /// <summary>Declares <paramref name="root"/> a checkout on an unborn master.</summary>
    public void AddCheckout(string root)
    {
        lock (_gate) Repository.Attach(root, "master");
    }

    /// <summary>A new temp directory declared as a checkout. Disposing it deletes the directory and the declaration.</summary>
    public Checkout CreateCheckout(string prefix)
    {
        var path = Directory.CreateTempSubdirectory(prefix).FullName;
        AddCheckout(path);
        return new Checkout(this, path);
    }

    public Task<string?> GetToplevelAsync(string directory, CancellationToken ct)
    {
        // The child cannot start in a missing directory, and the resolver reports that as "no repository" before it
        // looks at the token.
        if (!Directory.Exists(directory)) return Task.FromResult<string?>(null);
        if (ct.IsCancellationRequested) return Task.FromCanceled<string?>(ct);
        lock (_gate) return Task.FromResult(Repository.Toplevel(directory));
    }

    internal sealed class Checkout(FakeRepoToplevel owner, string path) : IDisposable
    {
        public string Path { get; } = path;

        /// <summary>A resolver that knows every checkout of the fake this one belongs to.</summary>
        public DelegationWorkspaceResolver CreateResolver() => owner.CreateResolver();

        public void Dispose()
        {
            lock (owner._gate) owner.Repository.RemoveWorktree(Path);
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* a stray file lock must not fail the test */ }
            catch (UnauthorizedAccessException) { }
        }
    }
}
