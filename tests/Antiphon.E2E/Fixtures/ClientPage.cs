using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.E2E.Fixtures;

/// <summary>
/// The built web page an E2E run serves. A current <c>client/dist</c> is served as it is. When it is missing or older than
/// a build input, the run builds its own page with <c>npm run build</c> into a new folder under
/// <c>client/node_modules/.tmp/e2e-page/</c> and serves that; a later run with exactly the same inputs reuses it.
/// <para><c>client/dist</c> is never written: the AppHost may be serving it, a qualification run may have recorded it, and
/// Windows cannot replace a folder whose files are open. No folder is ever built into twice.</para>
/// <para>Beside a folder stand two files. <c>.built</c> lists the inputs it was built from and is written last, so a killed
/// build is never served. <c>.use</c> is held open by every run that serves the folder, and its time is the last use; the
/// clean-up removes only what nobody holds. The system closes it when a run is killed.</para>
/// <para>The order is always build slot, then the checkout's lock, so a run that holds a slot never waits for a run that
/// waits for one. A run that is already inside a build slot (<see cref="BuildSlotBroker.LeaseVariable"/>) takes no second.</para>
/// </summary>
internal sealed class ClientPage(string clientDirectory, Func<TextWriter, CancellationToken, BuildSlotHost> createHost) : IDisposable
{
    /// <summary><c>never</c>: serve only a current client/dist and fail otherwise. Nightly and rc runs set it, because they build and record that dist themselves.</summary>
    public const string BuildVariable = NightlyPolicy.E2EPageBuildVariable;

    /// <summary>
    /// All waiting and building together. TUnit ends a hook after five minutes and would lose the build's output; the runner,
    /// the database and the browser start in what is left.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(4);

    /// <summary>
    /// Kept free for the build when the run has to wait for a slot. Provisional: twice the slowest known build, rounded up
    /// (54.5 s on the Windows desktop, one sample, docs/investigations/2026-10-15-release-candidate.md).
    /// </summary>
    private static readonly TimeSpan BuildShare = TimeSpan.FromMinutes(2);

    private const string PagesDirectory = "node_modules/.tmp/e2e-page";
    private const string InputsExtension = ".built";
    private const string UseExtension = ".use";
    private const int OutputTailLines = 40;

    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan UnusedLifetime = TimeSpan.FromDays(1);

    /// <summary>What decides the build's output beside client/src and client/public: files and .env files, and variables.</summary>
    private static readonly string[] RootInputs =
        ["index.html", "package.json", "package-lock.json", "vite.config.ts", "postcss.config.cjs", "tsconfig.json", "tsconfig.app.json", "tsconfig.node.json"];

    private static readonly string[] VariableInputs = ["NODE_ENV", "VITE_REVIEW_API"];

    // Held in a static field, so the page stays in use until the process ends.
    private static readonly Lazy<ClientPage> Shared = new(() =>
        new ClientPage(Path.Combine(AntiphonAppFixture.FindRepositoryRoot(), "client"),
            (output, cancellation) => BuildSlotHost.Production(output, output, null, cancellation, output)));

    private static readonly Lazy<Task<string>> Run = new(() => Task.Run(() => Shared.Value.Resolve()));

    private FileStream? _use;

    /// <summary>The web root of this test process: resolved once, so one run serves one page and a failure is not repeated per test.</summary>
    public static Task<string> ForThisRunAsync() => Run.Value;

    // Split, so a page path has one separator on Windows: the tests and the stale-page sweep name the same folder.
    private string PagesRoot => Path.Combine([clientDirectory, .. PagesDirectory.Split('/')]);

    /// <summary>The folder to serve, built first when needed. Every refusal is an InvalidOperationException.</summary>
    public string Resolve()
    {
        // Lines arrive from the build's two output streams.
        var text = new StringWriter();
        var log = TextWriter.Synchronized(text);
        using var cancellation = new CancellationTokenSource();
        var host = createHost(log, cancellation.Token);
        var started = host.Clock.GetTimestamp();
        using var budget = new CancellationTokenSource(Budget, host.Clock);
        using var stop = budget.Token.Register(cancellation.Cancel);

        string? page;
        string why;
        using (TestTrace.ChunkSpan("client-page freshness"))
            page = Current(host, out why);
        if (page is not null) return page;

        if (BuildForbidden(host))
            throw new InvalidOperationException(
                $"{why}, and {BuildVariable}=never forbids building a page here; run `npm --prefix \"{clientDirectory}\" run build` first.");
        if (MissingTool(host) is { } missing)
            throw new InvalidOperationException($"{why}, and the E2E run cannot build its own page: {missing}.");

        var lease = EnterSlot(host, why);
        try
        {
            using var checkoutLock = TakeLock(host);
            // Another run may have built the page while this one waited.
            return Current(host, out why) ?? Build(host, why, host.Clock.GetElapsedTime(started), () => { lock (log) return text.ToString(); });
        }
        finally
        {
            BuildSlotBroker.Exit(lease, host);
        }
    }

    /// <summary>The page is no longer served; the clean-up may remove it once it is unused for a day.</summary>
    public void Dispose() => _use?.Dispose();

    private static bool BuildForbidden(BuildSlotHost host) =>
        string.Equals(host.Variables(BuildVariable)?.Trim(), "never", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The page to serve now, or null and why client/dist cannot be. Nobody recorded what client/dist was built from, so its
    /// time decides; a page of our own must have been built from exactly the present inputs.
    /// </summary>
    private string? Current(BuildSlotHost host, out string why)
    {
        var (newest, savedAt) = InputFiles().Select(file => (Name(file), File.GetLastWriteTimeUtc(file))).MaxBy(input => input.Item2);
        var dist = Path.Combine(clientDirectory, "dist");
        var index = Path.Combine(dist, "index.html");
        var exists = File.Exists(index);
        why = exists
            ? $"client/dist is stale (built {File.GetLastWriteTimeUtc(index):u}, but {newest} changed {savedAt:u})"
            : "client/dist is missing";
        if (exists && File.GetLastWriteTimeUtc(index) >= savedAt) return dist;
        if (BuildForbidden(host)) return null;
        var pages = Pages().OrderByDescending(page => page.StartedAt).ToList();
        if (pages.Count == 0) return null;
        var inputs = Inputs.Text(ReadInputs(host));
        return pages.FirstOrDefault(page => Serve(page.Path, inputs, host))?.Path;
    }

    private string Name(string file) => Path.GetRelativePath(clientDirectory, file).Replace('\\', '/');

    private IEnumerable<string> InputFiles() =>
        new[] { "src", "public" }.Select(name => Path.Combine(clientDirectory, name)).Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Where(file => !file.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".test.tsx", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".stories.tsx", StringComparison.OrdinalIgnoreCase))
            .Concat(RootInputs.Select(name => Path.Combine(clientDirectory, name)).Where(File.Exists))
            .Concat(Directory.EnumerateFiles(clientDirectory, ".env*"));

    /// <summary>One input: its content decides whether a page fits, its time only whether it was saved during a build.</summary>
    private sealed record Input(string Name, string Content, DateTime SavedAt);

    private static class Inputs
    {
        public static string Text(IEnumerable<Input> inputs) => string.Concat(inputs.Select(input => $"{input.Content} {input.Name}\n"));

        public static string? FirstChange(List<Input> before, List<Input> after) =>
            before.Except(after).Concat(after.Except(before)).FirstOrDefault()?.Name;
    }

    private List<Input> ReadInputs(BuildSlotHost host)
    {
        var inputs = VariableInputs.Select(name => new Input("$" + name, host.Variables(name) ?? "", default)).ToList();
        foreach (var file in InputFiles().OrderBy(file => file, StringComparer.Ordinal))
        {
            try
            {
                var savedAt = File.GetLastWriteTimeUtc(file);
                // An editor may be writing it.
                using var content = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                inputs.Add(new Input(Name(file), Convert.ToHexString(SHA256.HashData(content)), savedAt));
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Deleted since the listing: no input any more.
            }
        }
        return inputs;
    }

    /// <summary>One built or half-built folder; its name is the time its build started.</summary>
    private sealed record PageFolder(string Path, DateTime StartedAt);

    private IEnumerable<PageFolder> Pages()
    {
        if (LinkedDependencies is not null || !Directory.Exists(PagesRoot)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(PagesRoot))
            if (long.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTime.MaxValue.Ticks)
                yield return new PageFolder(directory, new DateTime(ticks, DateTimeKind.Utc));
    }

    /// <summary>Where client/node_modules leads when it is a link or a junction: the pages there belong to another checkout.</summary>
    private string? LinkedDependencies => new DirectoryInfo(Path.Combine(clientDirectory, "node_modules")).LinkTarget;

    /// <summary>
    /// Takes the page into use when it was built from these inputs. The marker is read once the page is held: the clean-up
    /// holds the page alone while it removes it, and a folder's name is never used again.
    /// </summary>
    private bool Serve(string page, string inputs, BuildSlotHost host)
    {
        FileStream? use = null;
        try
        {
            use = new FileStream(page + UseExtension, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (File.ReadAllText(page + InputsExtension) != inputs) return false;
            File.SetLastWriteTimeUtc(page + UseExtension, host.Clock.GetUtcNow().UtcDateTime);
            (_use, use) = (use, null);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // Half built, or being removed.
        }
        finally
        {
            use?.Dispose();
        }
    }

    private string? MissingTool(BuildSlotHost host)
    {
        var install = $"`npm --prefix \"{clientDirectory}\" ci`";
        if (LinkedDependencies is { } target)
            return $"client/node_modules is a link to {target}, whose pages belong to that checkout; run `npm --prefix \"{clientDirectory}\" run build`";
        if (Target(host, "node") is null || Target(host, Npm(host)) is null)
            return $"Node.js is not on PATH; install it, then run {install}";
        if (!Directory.Exists(Path.Combine(clientDirectory, "node_modules")))
            return $"client/node_modules is missing; run {install}";
        var difference = ClientInstallReuse.TreeDifferences(clientDirectory, 1).FirstOrDefault();
        return difference is null ? null : $"client/node_modules does not match package-lock.json ({difference}); run {install}";
    }

    // On Windows a bare npm finds npm.ps1 first, which rebuilds its arguments from text.
    private static string Npm(BuildSlotHost host) => host.Windows ? "npm.cmd" : "npm";

    private BuildSlotTarget? Target(BuildSlotHost host, params string[] command) =>
        BuildSlotTarget.Resolve(command, clientDirectory, host.Variables, host.Windows, host.Files);

    /// <summary>Only a test run started outside build-slot waits here.</summary>
    private static BuildSlotLease? EnterSlot(BuildSlotHost host, string why)
    {
        if (!string.IsNullOrWhiteSpace(host.Variables(BuildSlotBroker.LeaseVariable))) return null;
        using var phase = TestTrace.ChunkSpan("client-page slot");
        var lease = BuildSlotBroker.Enter("e2e-page", new BuildSlotOptions { WaitMinutes = (Budget - BuildShare).TotalMinutes }, host);
        if (lease.Outcome is BuildSlotOutcome.Timeout or BuildSlotOutcome.Cancelled)
            throw new InvalidOperationException(
                $"{why}, and no build slot came free within {lease.WaitedSeconds} s to build the page; "
                + "start the tests with `scripts/antiphon build-slot --label <what> -- <command>`, whose slot the page build then uses.");
        return lease;
    }

    /// <summary>One build at a time per checkout. The system gives the lock back when its holder dies.</summary>
    private FileStream TakeLock(BuildSlotHost host)
    {
        using var phase = TestTrace.ChunkSpan("client-page lock");
        Directory.CreateDirectory(PagesRoot);
        var path = Path.Combine(PagesRoot, "build.lock");
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (!host.Cancellation.IsCancellationRequested)
            {
                host.Sleep(LockPoll);
            }
            catch (IOException e)
            {
                throw new InvalidOperationException(
                    $"Another test run still builds the page of this checkout, and the {Budget.TotalSeconds:0} s for the page are over ({path}).", e);
            }
        }
    }

    /// <summary>Builds the page; once more when an input was saved meanwhile, because that page may hold the old and the new text.</summary>
    private string Build(BuildSlotHost host, string why, TimeSpan waited, Func<string> output)
    {
        RemoveUnusedPages(host);
        for (var attempt = 1; ; attempt++)
        {
            var inputs = ReadInputs(host);
            var page = BuildOnce(host, why, waited, output);
            var changed = Inputs.FirstChange(inputs, ReadInputs(host));
            if (changed is null)
            {
                File.WriteAllText(page + UseExtension, "");
                var text = Inputs.Text(inputs);
                File.WriteAllText(page + InputsExtension, text);
                return Serve(page, text, host) ? page : throw new InvalidOperationException($"The page just built cannot be opened: {page}.");
            }
            Remove(page);
            if (attempt == 2)
                throw new InvalidOperationException(
                    $"{why}, and {changed} changed during the build, as an input did in the build before it; run the tests again when the files of client/ stay as they are.");
        }
    }

    private string BuildOnce(BuildSlotHost host, string why, TimeSpan waited, Func<string> output)
    {
        var startedAt = host.Clock.GetUtcNow().UtcDateTime;
        while (Directory.Exists(PathOf(startedAt))) startedAt = startedAt.AddTicks(1);
        var page = PathOf(startedAt);
        // Relative to client/, so that no path with a space or an & passes through cmd.exe.
        string[] command = [Npm(host), "run", "build", "--", "--outDir", PagesDirectory + "/" + Path.GetFileName(page)];
        var target = Target(host, command)!;

        var watch = Stopwatch.StartNew();
        int exit;
        using (TestTrace.ChunkSpan("client-page build"))
            exit = host.Children.Run(new BuildSlotChild(target.FileName, target.Arguments, clientDirectory, new Dictionary<string, string>(), 0));

        var failure = host.Cancellation.IsCancellationRequested && exit == BuildSlot.Interrupted
                ? $"was stopped, because the {Budget.TotalSeconds:0} s for the page are over ({waited.TotalSeconds:0} s of them went into waiting)"
            : exit != 0 ? $"failed with exit {exit} after {watch.Elapsed.TotalSeconds:0.0} s"
            : !File.Exists(Path.Combine(page, "index.html")) ? "ended without an index.html"
            : null;
        if (failure is not null)
        {
            Remove(page);
            var lines = output().TrimEnd().Split('\n');
            throw new InvalidOperationException(
                $"{why}, and `npm run build` in {clientDirectory} {failure}. The end of its output:{Environment.NewLine}"
                + string.Join('\n', lines.TakeLast(OutputTailLines)));
        }

        Console.WriteLine($"[client-page] {why}; built {page} in {watch.Elapsed.TotalSeconds:0.0} s");
        return page;
    }

    private string PathOf(DateTime startedAt) => Path.Combine(PagesRoot, startedAt.Ticks.ToString("D19", CultureInfo.InvariantCulture));

    /// <summary>Removes the folders nobody has served for a day and nobody serves now.</summary>
    private void RemoveUnusedPages(BuildSlotHost host)
    {
        var oldest = host.Clock.GetUtcNow().UtcDateTime - UnusedLifetime;
        foreach (var page in Pages().ToList())
        {
            var use = page.Path + UseExtension;
            if ((File.Exists(use) ? File.GetLastWriteTimeUtc(use) : page.StartedAt) >= oldest) continue;
            try
            {
                using var alone = new FileStream(use, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                Remove(page.Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A run serves it.
            }
        }
    }

    // The marker goes first: a folder that is only partly removed is no page.
    private static void Remove(string page)
    {
        try
        {
            File.Delete(page + InputsExtension);
            if (Directory.Exists(page)) Directory.Delete(page, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still open on Windows; a later build removes it.
        }
    }
}
