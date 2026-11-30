using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using LibGit2Sharp;
using Shouldly;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// Test-side scenario set-up and observation through LibGit2Sharp instead of git children (a git start costs about
/// half a second on Windows). Only fixtures use these: the code under test keeps its own git, in-process or child.
/// Each opens its own handle and closes it before returning. Config written for a linked worktree goes to the main
/// checkout (libgit2's local level of a linked worktree is not the shared config git reads).
/// </summary>
internal static class ScratchGit
{
    public static Signature Sig(string name = "c1065") => new(name, name + "@localhost", DateTimeOffset.Now);

    /// <summary>
    /// The c1065 park world: bare origin and a main checkout on <c>main</c> (one base commit of source.txt and a
    /// .gitignore of *.generated), both branches pushed, and <paramref name="mirror"/> added by git as a linked
    /// worktree on <paramref name="branch"/>. Returns the base commit.
    /// </summary>
    public static async Task<string> BuildParkWorldAsync(string root, string repo, string origin, string mirror,
        string branch, Func<string, string[], Task<string>> git)
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(Path.GetDirectoryName(mirror)!);
        await File.WriteAllTextAsync(Path.Combine(root, "empty.gitconfig"), "");
        Repository.Init(origin, isBare: true);
        await File.WriteAllTextAsync(Path.Combine(origin, "HEAD"), "ref: refs/heads/main\n");
        Repository.Init(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "source.txt"), "base");
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "*.generated\n");
        string baseSha;
        using (var r = new Repository(repo))
        {
            r.Config.Set("user.name", "c1065", ConfigurationLevel.Local);
            r.Config.Set("user.email", "c1065@localhost", ConfigurationLevel.Local);
            Commands.Stage(r, "*");
            baseSha = r.Commit("base\n", Sig(), Sig(), new CommitOptions()).Sha;
            r.Network.Remotes.Add("origin", origin);
        }
        Push(repo, "refs/heads/main:refs/heads/main");
        Push(repo, "refs/heads/main:refs/heads/" + branch);
        await git(repo, ["worktree", "add", "-b", branch, mirror, baseSha]);
        return baseSha;
    }

    /// <summary>An unforced push to origin over the local transport; a rejected ref throws as git push's nonzero exit.</summary>
    public static void Push(string checkout, string refspec)
    {
        using var repo = new Repository(checkout);
        repo.Network.Push(repo.Network.Remotes["origin"], refspec, new PushOptions
        {
            OnPushStatusError = e => throw new IOException("scratch push rejected " + e.Reference + ": " + e.Message)
        });
    }

    /// <summary><c>git add &lt;path&gt;</c> then <c>git commit -m</c> on the current branch, as <paramref name="author"/>; returns the commit.</summary>
    public static string CommitPath(string checkout, string path, string message, string author)
    {
        using var repo = new Repository(checkout);
        Commands.Stage(repo, path);
        return repo.Commit(message + "\n", Sig(author), Sig(author), new CommitOptions()).Sha;
    }

    /// <summary><c>git reset --hard &lt;sha&gt;</c>.</summary>
    public static void ResetHard(string checkout, string sha)
    {
        using var repo = new Repository(checkout);
        repo.Reset(ResetMode.Hard, (Commit)repo.Lookup(new ObjectId(sha)));
    }

    /// <summary><c>git checkout &lt;branch&gt;</c> of an existing local branch.</summary>
    public static void CheckoutBranch(string checkout, string branch)
    {
        using var repo = new Repository(checkout);
        Commands.Checkout(repo, repo.Branches[branch] ?? throw new IOException("no branch " + branch));
    }

    /// <summary><c>git checkout -- &lt;path&gt;</c> where the index equals HEAD: the committed bytes back in the worktree.</summary>
    public static void RestorePath(string checkout, string path)
    {
        using var repo = new Repository(checkout);
        repo.CheckoutPaths(repo.Head.Tip.Sha, [path], new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
    }

    /// <summary><c>git rev-parse --abbrev-ref HEAD</c> on a branch.</summary>
    public static string BranchName(string checkout)
    {
        using var repo = new Repository(checkout);
        return repo.Head.FriendlyName;
    }

    public static string RemoteUrl(string checkout, string remote = "origin")
    {
        using var repo = new Repository(checkout);
        return repo.Network.Remotes[remote]?.Url ?? throw new IOException("no remote " + remote);
    }

    /// <summary><c>git remote set-url &lt;remote&gt; &lt;url&gt;</c> in a main checkout (its config is the shared one).</summary>
    public static void SetRemoteUrl(string mainCheckout, string url, string remote = "origin")
    {
        using var repo = new Repository(mainCheckout);
        repo.Network.Remotes.Update(remote, r => r.Url = url);
    }

    public static void CreateBranch(string repository, string branch, string sha)
    {
        using var repo = new Repository(repository);
        repo.Branches.Add(branch, sha);
    }

    public static string[] RefNames(string repository, string glob)
    {
        using var repo = new Repository(repository);
        return repo.Refs.FromGlob(glob).Select(r => r.CanonicalName).ToArray();
    }

    /// <summary>
    /// <c>git clone --bare &lt;source&gt; &lt;destination&gt;</c>: a bare repository holding source's branches as its own
    /// refs/heads (and tags), HEAD on source's HEAD branch, and remote.origin.url naming source without a fetch
    /// refspec. LibGit2Sharp's bare clone would keep the branches under refs/remotes/origin instead.
    /// </summary>
    public static void BareClone(string source, string destination)
    {
        Repository.Init(destination, isBare: true);
        string head;
        using (var src = new Repository(source)) head = src.Refs.Head.TargetIdentifier;
        using var repo = new Repository(destination);
        repo.Network.Remotes.Add("origin", source, "+refs/heads/*:refs/heads/*");
        Commands.Fetch(repo, "origin", [], new FetchOptions { TagFetchMode = TagFetchMode.All }, null);
        repo.Config.Unset("remote.origin.fetch", ConfigurationLevel.Local);
        File.WriteAllText(Path.Combine(destination, "HEAD"), "ref: " + head + "\n");
    }

    /// <summary><c>git commit --allow-empty -m</c> on the checkout's current branch.</summary>
    public static string CommitEmpty(string checkout, string message)
    {
        using var repo = new Repository(checkout);
        return repo.Commit(message + "\n", Sig(), Sig(), new CommitOptions { AllowEmptyCommit = true }).Sha;
    }

    /// <summary><c>git commit-tree &lt;parent&gt;^{tree} -p &lt;parent&gt;</c> by <paramref name="author"/>: a commit only this repository has.</summary>
    public static string CommitOnTreeOf(string repository, string parentSha, string message, string author)
    {
        using var repo = new Repository(repository);
        var parent = (Commit)repo.Lookup(new ObjectId(parentSha));
        return repo.ObjectDatabase.CreateCommit(Sig(author), Sig(author), message + "\n", parent.Tree, [parent], false).Sha;
    }

    public static string RefSha(string repository, string fullRef)
    {
        using var repo = new Repository(repository);
        return repo.Refs[fullRef]?.ResolveToDirectReference()?.TargetIdentifier
            ?? throw new IOException("scratch Git failed: no " + fullRef + " in " + repository);
    }

    public static void DeleteRef(string repository, string fullRef)
    {
        using var repo = new Repository(repository);
        repo.Refs.Remove(fullRef);
    }

    public static void SetRef(string repository, string fullRef, string sha)
    {
        using var repo = new Repository(repository);
        repo.Refs.Add(fullRef, new ObjectId(sha), allowOverwrite: true);
    }

    /// <summary>
    /// A bare clone of <paramref name="origin"/> at <paramref name="replacement"/> (<see cref="BareClone"/>) made
    /// origin's push URL in <paramref name="mainCheckout"/>'s config, the one every linked worktree reads.
    /// </summary>
    public static void ReplacePushEndpoint(string origin, string mainCheckout, string replacement)
    {
        BareClone(origin, replacement);
        using var repo = new Repository(mainCheckout);
        repo.Network.Remotes.Update("origin", r => r.PushUrl = replacement);
    }

    /// <summary>
    /// What <c>git submodule add &lt;origin&gt; &lt;name&gt;</c> and a commit leave, plus submodule.&lt;name&gt;.ignore=all:
    /// a committed gitlink to a populated clone of origin (its .git embedded rather than absorbed).
    /// </summary>
    public static void AddCleanSubmodule(string origin, string mainCheckout, string checkout, string name)
    {
        Repository.Clone(origin, Path.Combine(checkout, name));
        var url = origin.Replace('\\', '/');
        File.WriteAllText(Path.Combine(checkout, ".gitmodules"), $"[submodule \"{name}\"]\n\tpath = {name}\n\turl = {url}\n");
        using (var repo = new Repository(checkout))
        {
            repo.Index.Add(".gitmodules");
            repo.Index.Add(name);
            repo.Index.Write();
            repo.Index[name].Mode.ShouldBe(Mode.GitLink);
            repo.Commit("add submodule\n", Sig(), Sig(), new CommitOptions());
            repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true }).IsDirty.ShouldBeFalse("submodule fixture starts clean");
        }
        using var common = new Repository(mainCheckout);
        common.Config.Set($"submodule.{name}.url", url, ConfigurationLevel.Local);
        common.Config.Set($"submodule.{name}.active", true, ConfigurationLevel.Local);
        common.Config.Set($"submodule.{name}.ignore", "all", ConfigurationLevel.Local);
    }

    public enum IndexFlag { AssumeUnchanged, NoAssumeUnchanged, SkipWorktree, NoSkipWorktree }

    /// <summary><c>git update-index &lt;option&gt; &lt;path&gt;</c> for the four flag options, given as git spells them.</summary>
    public static void UpdateIndex(string checkout, string option, string path) => SetIndexFlag(checkout, path, option switch
    {
        "--assume-unchanged" => IndexFlag.AssumeUnchanged,
        "--no-assume-unchanged" => IndexFlag.NoAssumeUnchanged,
        "--skip-worktree" => IndexFlag.SkipWorktree,
        "--no-skip-worktree" => IndexFlag.NoSkipWorktree,
        _ => throw new ArgumentException("not an index flag option: " + option)
    });

    /// <summary>
    /// What <c>git update-index --[no-]assume-unchanged|--skip-worktree &lt;path&gt;</c> writes, made on the index file
    /// itself (the LibGit2Sharp API cannot set entry flags): assume-unchanged is bit 0x8000 of the entry flags;
    /// skip-worktree is bit 0x4000 of the extended flags word (entry flag 0x4000), which needs index version 3.
    /// Entries are re-padded, extensions copied unchanged and the SHA-1 trailer recomputed. Stat data is kept.
    /// </summary>
    public static void SetIndexFlag(string checkout, string path, IndexFlag flag)
    {
        string indexPath;
        using (var repo = new Repository(checkout)) indexPath = Path.Combine(repo.Info.Path, "index");
        var data = File.ReadAllBytes(indexPath);
        static int U32(byte[] b, int o) => BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(o));
        static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o));
        if (data.Length < 32 || data[0] != 'D' || data[1] != 'I' || data[2] != 'R' || data[3] != 'C')
            throw new IOException("not a git index: " + indexPath);
        var version = U32(data, 4);
        if (version is not (2 or 3)) throw new IOException("index version " + version + " is not rewritten here");
        var count = U32(data, 8);
        var output = new MemoryStream();
        output.Write(data, 0, 12);
        var offset = 12;
        var found = false;
        var anyExtended = false;
        for (var i = 0; i < count; i++)
        {
            var start = offset;
            var flags = U16(data, start + 60);
            var hadExtended = version == 3 && (flags & 0x4000) != 0;
            var extended = hadExtended ? U16(data, start + 62) : (ushort)0;
            var pathStart = start + 62 + (hadExtended ? 2 : 0);
            var pathEnd = Array.IndexOf(data, (byte)0, pathStart);
            var consumed = pathEnd - start;
            offset = start + consumed + (8 - consumed % 8);
            if (System.Text.Encoding.UTF8.GetString(data, pathStart, pathEnd - pathStart) == path)
            {
                found = true;
                switch (flag)
                {
                    case IndexFlag.AssumeUnchanged: flags |= 0x8000; break;
                    case IndexFlag.NoAssumeUnchanged: flags &= 0x7FFF; break;
                    case IndexFlag.SkipWorktree: flags |= 0x4000; extended |= 0x4000; break;
                    case IndexFlag.NoSkipWorktree:
                        extended &= unchecked((ushort)~0x4000);
                        if (extended == 0) flags &= unchecked((ushort)~0x4000);
                        break;
                }
            }
            var hasExtended = (flags & 0x4000) != 0;
            anyExtended |= hasExtended;
            var entry = new MemoryStream();
            entry.Write(data, start, 60);
            entry.WriteByte((byte)(flags >> 8));
            entry.WriteByte((byte)flags);
            if (hasExtended) { entry.WriteByte((byte)(extended >> 8)); entry.WriteByte((byte)extended); }
            entry.Write(data, pathStart, pathEnd - pathStart);
            entry.Write(new byte[8 - (int)entry.Length % 8]);
            output.Write(entry.ToArray());
        }
        if (!found) throw new IOException("no index entry " + path);
        output.Write(data, offset, data.Length - 20 - offset);
        var body = output.ToArray();
        // Version 3 only while some entry carries extended flags, as git writes it.
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(4), anyExtended ? 3 : 2);
        File.WriteAllBytes(indexPath, [.. body, .. SHA1.HashData(body)]);
    }

    /// <summary><c>git update-index --chmod=±x &lt;path&gt;</c>: the same blob staged as an executable or regular file.</summary>
    public static void SetExecutable(string checkout, string path, bool executable)
    {
        using var repo = new Repository(checkout);
        var entry = repo.Index[path] ?? throw new IOException("no index entry " + path);
        repo.Index.Add(repo.Lookup<Blob>(entry.Id), path, executable ? Mode.ExecutableFile : Mode.NonExecutableFile);
        repo.Index.Write();
    }

    public static void Stage(string checkout, string path)
    {
        using var repo = new Repository(checkout);
        Commands.Stage(repo, path);
    }

    public static void RenameBranch(string checkout, string from, string to)
    {
        using var repo = new Repository(checkout);
        repo.Branches.Rename(from, to);
    }

    public static void Detach(string checkout)
    {
        using var repo = new Repository(checkout);
        Commands.Checkout(repo, repo.Head.Tip);
    }

    /// <summary><c>git checkout -b &lt;name&gt;</c> at the current commit.</summary>
    public static void CheckoutNewBranch(string checkout, string name)
    {
        using var repo = new Repository(checkout);
        Commands.Checkout(repo, repo.Branches.Add(name, repo.Head.Tip));
    }

    /// <summary><c>git rev-parse --absolute-git-dir</c>.</summary>
    public static string GitDir(string checkout)
    {
        using var repo = new Repository(checkout);
        return Path.GetFullPath(repo.Info.Path).TrimEnd('/', '\\');
    }

    public static string Head(string checkout)
    {
        using var repo = new Repository(checkout);
        return repo.Head.Tip.Sha;
    }

    /// <summary>
    /// A source witness: HEAD, every index entry (blob, mode, stage, assume-unchanged) and every worktree file's
    /// bytes; nested repositories (submodules) by their own HEAD and index, git metadata excluded from the bytes
    /// (a child git status may refresh a nested index's stat data). Equal before and after: nothing moved.
    /// </summary>
    public static string SourceSnapshot(string checkout)
    {
        static string RepoState(string at)
        {
            using var repo = new Repository(at);
            return repo.Head.CanonicalName + "@" + repo.Head.Tip?.Sha + "\n" + string.Join("\n", repo.Index.Select(e =>
                e.Path + ":" + e.Id + ":" + e.Mode + ":" + e.StageLevel + ":" + e.AssumeUnchanged));
        }
        var all = Directory.EnumerateFileSystemEntries(checkout, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(checkout, p)).ToList();
        static bool InGit(string relative) => relative.Split('/', '\\').Contains(".git");
        var nested = all.Where(r => Path.GetFileName(r) == ".git" && r != ".git")
            .Select(r => Path.GetDirectoryName(r)!).OrderBy(r => r, StringComparer.Ordinal)
            .Select(r => r + "=" + RepoState(Path.Combine(checkout, r)));
        var files = all.Where(r => !InGit(r) && File.Exists(Path.Combine(checkout, r))).OrderBy(r => r, StringComparer.Ordinal)
            .Select(r => r + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(checkout, r)))));
        return RepoState(checkout) + "\n" + string.Join("\n", nested) + "\n" + string.Join("|", files);
    }

    /// <summary>
    /// Rewrites a code-under-test git start into a shell child that prints <paramref name="stdout"/> (one word, hex or
    /// alphanumeric) and exits <paramref name="exitCode"/>: a fault child for callers that read only the exit code and
    /// stdout. A shell starts in tens of milliseconds where a git child costs about half a second on Windows.
    /// </summary>
    public static void ShellChild(ProcessStartInfo psi, int exitCode, string? stdout = null)
    {
        psi.ArgumentList.Clear();
        var windows = OperatingSystem.IsWindows();
        psi.FileName = windows ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe" : "/bin/sh";
        var script = (stdout is null ? "" : "echo " + stdout + (windows ? "& " : "; ")) + "exit " + exitCode;
        foreach (var arg in windows ? new[] { "/d", "/c", script } : ["-c", script]) psi.ArgumentList.Add(arg);
    }

    /// <summary>A failing child with git's fatal exit code (128, as on a bad revision) and no output.</summary>
    public static void FailChild(ProcessStartInfo psi) => ShellChild(psi, 128);
}
