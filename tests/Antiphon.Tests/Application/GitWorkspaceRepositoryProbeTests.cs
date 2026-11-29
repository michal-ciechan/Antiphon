using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class GitWorkspaceRepositoryProbeTests
{
    [Test]
    public async Task Plain_directory_is_probed_once_across_repository_queries()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-c2137-");
        try
        {
            var git = new NegativeGit();
            for (var i = 0; i < 10; i++)
            {
                (await git.IsRepositoryAsync(directory.FullName, CancellationToken.None)).ShouldBeFalse();
                (await git.GetRepoToplevelAsync(directory.FullName, CancellationToken.None)).ShouldBeNull();
            }

            git.Calls.ShouldBe(1);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class NegativeGit() : GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance)
    {
        public int Calls { get; private set; }

        protected internal override Task<(int Code, string Stdout, string Stderr)> RunAsync(
            string workingDirectory, CancellationToken ct, params string[] args)
        {
            Calls++;
            return Task.FromResult((128, "", "fatal: not a git repository (or any of the parent directories): .git\n"));
        }
    }
}
