using System.Diagnostics;
using System.Globalization;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.E2E.Fixtures;

/// <summary>
/// The built web page an E2E run serves. A current <c>client/dist</c> is served as it is. When it is missing or older than
/// a build input, the run builds its own page with <c>npm run build</c> into a new folder under
/// <c>client/node_modules/.tmp/e2e-page/</c> and serves that; a later run reuses it while it is current.
/// <para><c>client/dist</c> is never written: the AppHost may be serving it, a qualification run may have recorded it, and
/// Windows cannot replace a folder whose files are open. No folder is ever built into twice, and a folder counts as a page
/// only once its <c>.built</c> marker exists, which is written after the build succeeded. So a killed build is never served.</para>
/// <para>The order is always build slot, then the checkout's lock, so a run that holds a slot never waits for a run that
/// waits for one. A run that is already inside a build slot (<see cref="BuildSlotBroker.LeaseVariable"/>) takes no second.</para>
/// </summary>
internal sealed class ClientPage(string clientDirectory, Func<TextWriter, CancellationToken, BuildSlotHost> createHost)
{
    /// <summary><c>never</c>: serve only a current client/dist and fail otherwise. Nightly and rc runs set it, because they build and record that dist themselves.</summary>
    public const string BuildVariable = NightlyPolicy.E2EPageBuildVariable;

    private const string PagesDirectory = "node_modules/.tmp/e2e-page";
    private const string MarkerExtension = ".built";
    private const int OutputTailLines = 40;

    /// <summary>
    /// Provisional: twice the slowest known build, rounded up (54.5 s on the Windows desktop, one sample,
    /// docs/investigations/2026-10-15-release-candidate.md; 16 s cold and 1 s warm on a Mac).
    /// </summary>
    public TimeSpan BuildBudget { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Only a test run started outside build-slot waits here. With the build it stays within TUnit's five minutes for a hook.
    /// </summary>
    private static readonly TimeSpan SlotWait = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PageLifetime = TimeSpan.FromDays(1);

    /// <summary>The files beside client/src and client/public that decide what the build writes.</summary>
    private static readonly string[] RootInputs =
        ["index.html", "package.json", "package-lock.json", "vite.config.ts", "postcss.config.cjs", "tsconfig.json", "tsconfig.app.json", "tsconfig.node.json"];

    private static readonly Lazy<Task<string>> Run = new(() => Task.Run(() =>
        new ClientPage(Path.Combine(AntiphonAppFixture.FindRepositoryRoot(), "client"),
            (output, cancellation) => BuildSlotHost.Production(output, output, null, cancellation, output)).Resolve()));

    /// <summary>The web root of this test process: resolved once, so one run serves one page and a failure is not repeated per test.</summary>
    public static Task<string> ForThisRunAsync() => Run.Value;

    private string PagesRoot => Path.Combine(clientDirectory, PagesDirectory);

    /// <summary>The folder to serve, built first when needed. Every refusal is an InvalidOperationException.</summary>
    public string Resolve()
    {
        // Lines arrive from the build's two output streams.
        var text = new StringWriter();
        var log = TextWriter.Synchronized(text);
        using var cancellation = new CancellationTokenSource();
        var host = createHost(log, cancellation.Token);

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
            return Current(host, out why) ?? Build(host, why, () => { lock (log) return text.ToString(); }, cancellation);
        }
        finally
        {
            BuildSlotBroker.Exit(lease, host);
        }
    }

    private static bool BuildForbidden(BuildSlotHost host) =>
        string.Equals(host.Variables(BuildVariable)?.Trim(), "never", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The page to serve now, or null and why client/dist cannot be. Freshness compares times: git gives every file it writes
    /// the current time, so a checkout or branch switch can only make a page look too old, which costs one build.
    /// </summary>
    private string? Current(BuildSlotHost host, out string why)
    {
        var (newest, savedAt) = NewestInput();
        var dist = Path.Combine(clientDirectory, "dist");
        var index = Path.Combine(dist, "index.html");
        var exists = File.Exists(index);
        why = exists
            ? $"client/dist is stale (built {File.GetLastWriteTimeUtc(index):u}, but {newest} changed {savedAt:u})"
            : "client/dist is missing";
        if (exists && File.GetLastWriteTimeUtc(index) >= savedAt) return dist;
        if (BuildForbidden(host)) return null;
        return Pages().Where(page => page.Built && page.StartedAt >= savedAt)
            .OrderByDescending(page => page.StartedAt).FirstOrDefault()?.Path;
    }

    private (string Name, DateTime SavedAt) NewestInput() =>
        new[] { "src", "public" }.Select(name => Path.Combine(clientDirectory, name)).Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Where(file => !file.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".test.tsx", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".stories.tsx", StringComparison.OrdinalIgnoreCase))
            .Concat(RootInputs.Select(name => Path.Combine(clientDirectory, name)).Where(File.Exists))
            .Select(file => (Path.GetRelativePath(clientDirectory, file), File.GetLastWriteTimeUtc(file)))
            .MaxBy(input => input.Item2);

    /// <summary>One built or half-built folder; its name is the time its build started, so a source saved during the build is newer.</summary>
    private sealed record PageFolder(string Path, DateTime StartedAt, bool Built);

    private IEnumerable<PageFolder> Pages()
    {
        if (!Directory.Exists(PagesRoot)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(PagesRoot))
            if (long.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTime.MaxValue.Ticks)
                yield return new PageFolder(directory, new DateTime(ticks, DateTimeKind.Utc), File.Exists(directory + MarkerExtension));
    }

    private string? MissingTool(BuildSlotHost host)
    {
        var install = $"`npm --prefix \"{clientDirectory}\" ci`";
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

    private static BuildSlotLease? EnterSlot(BuildSlotHost host, string why)
    {
        if (!string.IsNullOrWhiteSpace(host.Variables(BuildSlotBroker.LeaseVariable))) return null;
        using var phase = TestTrace.ChunkSpan("client-page slot");
        var lease = BuildSlotBroker.Enter("e2e-page", new BuildSlotOptions { WaitMinutes = SlotWait.TotalMinutes }, host);
        if (lease.Outcome == BuildSlotOutcome.Timeout)
            throw new InvalidOperationException(
                $"{why}, and no build slot came free within {SlotWait.TotalMinutes:0} minutes to build the page; "
                + "start the tests with `scripts/antiphon build-slot --label <what> -- <command>`, whose slot the page build then uses.");
        return lease;
    }

    /// <summary>One build at a time per checkout. The system gives the lock back when its holder dies.</summary>
    private FileStream TakeLock(BuildSlotHost host)
    {
        using var phase = TestTrace.ChunkSpan("client-page lock");
        Directory.CreateDirectory(PagesRoot);
        var path = Path.Combine(PagesRoot, "build.lock");
        var wait = BuildBudget + TimeSpan.FromSeconds(30);
        var started = host.Clock.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (host.Clock.GetElapsedTime(started) < wait)
            {
                host.Sleep(LockPoll);
            }
            catch (IOException e)
            {
                throw new InvalidOperationException($"Another test run still builds the page of this checkout after {wait.TotalSeconds:0} s ({path}).", e);
            }
        }
    }

    private string Build(BuildSlotHost host, string why, Func<string> output, CancellationTokenSource cancellation)
    {
        RemoveOldPages(host);
        var startedAt = host.Clock.GetUtcNow().UtcDateTime;
        while (Directory.Exists(PathOf(startedAt))) startedAt = startedAt.AddTicks(1);
        var page = PathOf(startedAt);
        // Relative to client/, so that no path with a space or an & passes through cmd.exe.
        string[] command = [Npm(host), "run", "build", "--", "--outDir", PagesDirectory + "/" + Path.GetFileName(page)];
        var target = Target(host, command)!;

        var watch = Stopwatch.StartNew();
        int exit;
        using (TestTrace.ChunkSpan("client-page build"))
        {
            cancellation.CancelAfter(BuildBudget);
            exit = host.Children.Run(new BuildSlotChild(target.FileName, target.Arguments, clientDirectory, new Dictionary<string, string>(), 0));
        }

        var failure = cancellation.IsCancellationRequested && exit == BuildSlot.Interrupted ? $"did not finish within {BuildBudget.TotalSeconds:0} s and was stopped"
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

        File.WriteAllText(page + MarkerExtension, "");
        Console.WriteLine($"[client-page] {why}; built {page} in {watch.Elapsed.TotalSeconds:0.0} s");
        return page;
    }

    private string PathOf(DateTime startedAt) => Path.Combine(PagesRoot, startedAt.Ticks.ToString("D19", CultureInfo.InvariantCulture));

    /// <summary>Removes folders older than a day. A younger one may still be served by a running test host.</summary>
    private void RemoveOldPages(BuildSlotHost host)
    {
        var oldest = host.Clock.GetUtcNow().UtcDateTime - PageLifetime;
        foreach (var page in Pages().Where(page => page.StartedAt < oldest).ToList())
            Remove(page.Path);
    }

    // The marker goes first: a folder that is only partly removed is no page.
    private static void Remove(string page)
    {
        try
        {
            File.Delete(page + MarkerExtension);
            if (Directory.Exists(page)) Directory.Delete(page, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still open on Windows; a later build removes it.
        }
    }
}
