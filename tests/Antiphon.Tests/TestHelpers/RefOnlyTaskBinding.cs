using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Turns one checkout task of a landing fixture into a ref-only task with a published binding and its land pin.
/// The ref-only cleanup tests and the desktop legacy release tests use it.
/// </summary>
internal static class RefOnlyTaskBinding
{
    internal sealed record Binding(Guid Id, Guid TaskId, string Identity, string FullRef, string Common, string Sentinel, string SentinelBytes, string Pin);

    internal static async Task<Binding> BindAsync(LandingSafetyHarness h, Guid taskId, bool removeAuthoring,
        string? identity = null)
    {
        await using var db = h.CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        var fullRef = WorkspaceReservationKey.NormalizeRef(task.WorktreeBranch);
        var sha = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", fullRef)).Trim();
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "push", "origin", fullRef);
        var originalPath = task.WorktreePath!;
        if (removeAuthoring) await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "remove", originalPath);
        var common = await h.Fixture.Git.CommonDirectoryAsync(h.Fixture.Repository, default);
        // For stale-action cases keep the old path to isolate a mode-only change after an eligible snapshot.
        identity ??= removeAuthoring ? Path.Combine(h.Fixture.Root, "trees", ".ref-only", taskId.ToString("N")) : originalPath;
        if (!Directory.Exists(identity))
        {
            await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", identity, sha);
            await File.WriteAllTextAsync(Path.Combine(identity, "foreign.txt"), "foreign decoy bytes");
        }
        var sentinel = removeAuthoring ? Path.Combine(identity, "foreign.txt") : Path.Combine(identity, "keep.txt");
        var sentinelBytes = await File.ReadAllTextAsync(sentinel);
        var pin = "refs/antiphon/land/" + taskId.ToString("N") + "/source";
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", pin, sha);
        var binding = new TaskRefWorkspaceBinding { Id = Guid.NewGuid(), TaskId = task.Id,
            RepositoryPath = h.Fixture.Repository, CommonDirectory = common, IdentityPath = identity,
            Branch = fullRef[11..], FullRef = fullRef, SelectedBaseSha = h.Fixture.SeedSha,
            SelectedBaseRef = "refs/heads/master", SelectedBaseSource = WorktreeBaseSource.Explicit,
            PreparationState = TaskRefWorkspacePreparationState.Published, Revision = 1 };
        task.DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly; task.TaskRefWorkspaceBindingId = binding.Id;
        task.WorktreePath = identity; task.WorktreeBaseSha = binding.SelectedBaseSha;
        task.WorktreeBaseRef = binding.SelectedBaseRef; task.WorktreeBaseSource = binding.SelectedBaseSource;
        db.TaskRefWorkspaceBindings.Add(binding); await db.SaveChangesAsync();
        return new(binding.Id, task.Id, identity, fullRef, common, sentinel, sentinelBytes, pin);
    }
}
