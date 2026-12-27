using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Antiphon.WorktreeKillLoop.Probe;

/// <summary>One repository, one task: bring it to a start state, kill its creation, then let it run and check the result.</summary>
internal sealed class KillCase
{
    private const int Files = 200;
    private const string Busy = "repository_busy";
    public const string RefusedByJournal = "refused as " + Busy + " by a dead journal";
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromMinutes(2);
    private static readonly bool HasPwsh = OnPath("pwsh"), HasBash = OnPath("bash");

    private readonly string _repository, _root, _temporary, _worktree, _branch, _admin, _children;
    private readonly Guid _task;
    private readonly Random _random;
    private readonly int _number;
    private readonly bool _keepJournals;
    private readonly CancellationToken _stop;
    private readonly List<string> _log = [], _journalsLeft = [], _faults = [];
    private int _kills, _answersWithJournal, _refusedByJournal;

    public KillCase(string folder, int number, int seed, bool keepJournals, CancellationToken stop)
    {
        (_number, _keepJournals, _stop, _random) = (number, keepJournals, stop, new Random(seed));
        var id = new byte[16];
        _random.NextBytes(id);
        _task = new Guid(id);
        var name = "card-task-" + _task.ToString("N")[..8];
        _repository = Path.Combine(folder, "r" + number);
        _root = Path.Combine(folder, "w" + number);
        _temporary = Path.Combine(folder, "t" + number);
        _worktree = Path.Combine(_root, name);
        _branch = "feat/" + name;
        _admin = Path.Combine(_repository, ".git", "worktrees", name);
        _children = Path.Combine(_repository, ".git", "antiphon", "children");
    }

    private sealed record Attempt(bool Killed, string? Answer);

    public CaseResult Run()
    {
        Directory.CreateDirectory(_repository);
        Directory.CreateDirectory(_temporary);
        Git(_repository, "init", "-q", "-b", "master");
        for (var i = 0; i < Files; i++) File.WriteAllText(Path.Combine(_repository, "f" + i), new string('x', 2000));
        Git(_repository, "add", ".");
        Git(_repository, "commit", "-qm", "b");
        var start = Git(_repository, "rev-parse", "HEAD");

        var variant = Pick("fresh", "fresh", "fresh", "fresh", "reattach", "reattach", "rebuild", "rebuild", "recover", "recover", "recover");
        var tip = Prepare(variant, start);
        for (var round = Pick(1, 1, 1, 2, 3); round > 0; round--)
        {
            // A refusal for a journal is the answer looked for: more kills could not reach the creation.
            if (Next(kill: true) is { Killed: false, Answer: { } answer } && answer.Contains(Busy, StringComparison.Ordinal)) break;
        }

        var state = State();
        var outcome = Finish(variant, start, tip);
        if (_faults.Count > 0) outcome += ", BAD " + string.Join(", ", _faults);
        KillLoop.DeleteTree(_repository);
        if (Directory.Exists(_root)) KillLoop.DeleteTree(_root);
        KillLoop.DeleteTree(_temporary);
        var good = _faults.Count == 0 && outcome.StartsWith("prepared", StringComparison.Ordinal);
        return new CaseResult(variant, state, outcome, good, _kills, _journalsLeft, _answersWithJournal, _refusedByJournal, _log);
    }

    /// <summary>Brings the task to its start state and returns the commit its worktree must end on.</summary>
    private string Prepare(string variant, string start)
    {
        if (variant == "fresh") return start;
        if (Start(kill: false).Answer is not { } made || !made.StartsWith(Worker.Prepared, StringComparison.Ordinal))
            throw new InvalidOperationException($"case {_number}: the undisturbed first creation failed");
        if (variant == "recover")
        {
            // Stopped after git registered the worktree and before the final save.
            MarkIncomplete();
            File.WriteAllText(Path.Combine(_admin, "locked"), "initializing");
            return start;
        }

        File.WriteAllText(Path.Combine(_worktree, "work"), "w");
        Git(_worktree, "add", ".");
        Git(_worktree, "commit", "-qm", "work");
        var tip = Git(_worktree, "rev-parse", "HEAD");
        if (variant == "reattach") KillLoop.DeleteTree(_admin); // branch and record only
        else
        {
            // rebuild: the folder is gone, its registration holds a staged file
            File.WriteAllText(Path.Combine(_worktree, "staged"), "s");
            Git(_worktree, "add", ".");
            if (_random.Next(2) == 0) MarkIncomplete();
        }

        KillLoop.DeleteTree(_worktree);
        return tip;
    }

    /// <summary>Undisturbed attempts; after a refusal the first way out its message names is carried out, at most three times.</summary>
    private string Finish(string variant, string start, string tip)
    {
        for (var ways = 0; ; ways++)
        {
            var answer = Next(kill: false).Answer!;
            _log.Add(answer);
            if (answer.StartsWith(Worker.Prepared, StringComparison.Ordinal))
            {
                Check(answer, variant, start, tip);
                return ways == 0 ? "prepared" : $"prepared after {ways} advised way(s) out";
            }

            if (_keepJournals && Journals().Length > 0 && answer.Contains(Busy, StringComparison.Ordinal)) return RefusedByJournal;
            if (!answer.StartsWith(Worker.Refused, StringComparison.Ordinal)) return "NOT PREPARED: " + FirstLine(answer);
            var advice = answer.Split("then retry the task")
                .Select(part => part.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("git ", StringComparison.Ordinal) || line.StartsWith("mv ", StringComparison.Ordinal)).ToArray())
                .FirstOrDefault(commands => commands.Length > 0);
            if (advice is null || ways == 3) return "NOT PREPARED: " + FirstLine(answer);
            foreach (var command in advice) Follow(command);
        }
    }

    private void Check(string answer, string variant, string start, string tip)
    {
        var parts = answer.Split('|');
        var (path, branch, known) = (parts[1], parts[2], parts[3]);
        if (branch != _branch || Git(path, "symbolic-ref", "HEAD") != "refs/heads/" + branch) _faults.Add("branch");
        if (Git(path, "rev-parse", "HEAD") != tip) _faults.Add("commit");
        if (known.Length > 0 && known != start) _faults.Add("base");
        var status = Git(path, "status", "--porcelain");
        if (status != (variant == "rebuild" ? "A  staged" : "")) _faults.Add("files " + FirstLine(status));
        if (Asides()) _faults.Add("staging folder left");
    }

    /// <summary>One attempt after a kill, with the journals treated as the options say.</summary>
    private Attempt Next(bool kill)
    {
        if (!_keepJournals)
            foreach (var journal in Journals()) File.Delete(journal);
        var before = Journals();
        var attempt = Start(kill);
        if (attempt.Killed)
        {
            _kills++;
            _journalsLeft.AddRange(Journals().Except(before).Select(Kind));
        }

        if (before.Length > 0 && attempt.Answer is { } answer)
        {
            _answersWithJournal++;
            if (answer.Contains(Busy, StringComparison.Ordinal))
            {
                // The final attempt after a refused kill round meets the same journal; count the refusal once.
                if (_refusedByJournal > 0) _answersWithJournal--;
                else _refusedByJournal++;
            }
        }

        return attempt;
    }

    private Attempt Start(bool kill)
    {
        _stop.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _repository };
        foreach (var argument in (string[])[typeof(KillCase).Assembly.Location, Worker.Argument, _repository, _root, _task.ToString()]) start.ArgumentList.Add(argument);
        // Every tests/ program makes a cache folder at start, which a killed one cannot delete: keep it in the case's folder.
        foreach (var variable in (string[])["TMPDIR", "TMP", "TEMP", "ANTIPHON_PWSH_CACHE_ROOT"]) start.Environment[variable] = _temporary;
        // The moment is drawn before the start, so that the seed alone decides it.
        var changes = _random.Next(1, 7);
        var extra = TimeSpan.FromMilliseconds(Pick(0, 0, 10, 40) * _random.NextDouble());
        var wholeGroup = _random.Next(4) != 0;

        using var worker = Process.Start(start)!;
        var errors = worker.StandardError.ReadToEndAsync();
        var first = worker.StandardOutput.ReadLine();
        var output = worker.StandardOutput.ReadToEndAsync();
        if (first != Worker.Started) throw new InvalidOperationException($"case {_number}: the worker did not start: {first} {errors.Result}");
        var killed = false;
        var watch = Stopwatch.StartNew();
        if (kill)
        {
            for (var seen = Signature(); changes > 0 && !worker.HasExited && watch.Elapsed < AttemptLimit; Pause())
            {
                var now = Signature();
                if (now == seen) continue;
                (seen, changes) = (now, changes - 1);
            }

            for (var wait = Stopwatch.StartNew(); wait.Elapsed < extra; ) Pause();
            killed = !worker.HasExited && Kill(worker, wholeGroup);
        }

        while (!worker.WaitForExit(200))
            if (_stop.IsCancellationRequested || watch.Elapsed > AttemptLimit)
            {
                Kill(worker, wholeGroup: true);
                worker.WaitForExit();
                WaitForGroup(worker.Id);
                _stop.ThrowIfCancellationRequested();
                return new Attempt(false, "ERROR|no answer within " + AttemptLimit);
            }

        // A git child that outlives its worker finishes first; only then is a journal it left dead.
        if (killed) WaitForGroup(worker.Id);
        var answer = output.Result.Trim();
        if (answer.Length > 0) return new Attempt(false, answer); // it had answered before the signal arrived
        return killed ? new Attempt(true, null) : new Attempt(false, "ERROR|no answer: " + errors.Result.Trim());
    }

    /// <summary>What an outside watcher sees of the creation; the kill moment is the n-th change of it.</summary>
    private string Signature()
    {
        var parts = new List<string>();
        if (Directory.Exists(Records)) parts.AddRange(Directory.EnumerateFiles(Records).Select(file => file + File.GetLastWriteTimeUtc(file).Ticks).Order(StringComparer.Ordinal));
        foreach (var path in (string[])[_admin, Path.Combine(_admin, "HEAD"), Path.Combine(_admin, "index"), Path.Combine(_admin, "locked"), _worktree,
                     Path.Combine(_repository, ".git", "refs", "heads", "feat", Path.GetFileName(_worktree))])
            parts.Add(Path.Exists(path) ? "1" : "0");
        parts.Add(Asides() ? "1" : "0");
        return string.Join('|', parts);
    }

    private string State()
    {
        var branch = Execute(_repository, "git", ["rev-parse", "-q", "--verify", "refs/heads/" + _branch]).Code == 0 ? "branch" : "no branch";
        var registration = "no registration";
        if (Directory.Exists(_admin))
        {
            registration = "registration" + (File.Exists(Path.Combine(_admin, "locked")) ? " locked" : "");
            foreach (var part in (string[])["gitdir", "commondir", "HEAD", "index"])
                if (!File.Exists(Path.Combine(_admin, part))) registration += " no-" + part;
        }

        var directory = "no folder";
        if (Directory.Exists(_worktree))
        {
            var names = Directory.EnumerateFileSystemEntries(_worktree).Select(Path.GetFileName).ToArray();
            directory = names switch { [] => "folder empty", [".git"] => "folder only .git", _ => names.Contains(".git") ? "folder+files" : "folder+files no .git" };
        }

        if (Asides()) directory += " +staging";
        var record = "none";
        if (RecordFile() is { } file)
        {
            var node = JsonNode.Parse(File.ReadAllText(file))!;
            record = (node["creationComplete"]?.GetValue<bool>() == true ? "complete" : "incomplete") + (node["attachedSha"] is null ? "" : " attached");
        }

        return $"{branch}; {registration}; {directory}; record {record}" + (Journals().Length > 0 ? "; journal" : "");
    }

    private string Records => Path.Combine(_root, ".antiphon", "worktrees");

    private string? RecordFile() => Directory.Exists(Records) ? Directory.EnumerateFiles(Records, "*.json").SingleOrDefault() : null;

    private bool Asides() => Directory.Exists(_root) && Directory.EnumerateDirectories(_root, ".r-*").Any();

    private string[] Journals() => Directory.Exists(_children) ? Directory.GetFiles(_children) : [];

    private static string Kind(string journal)
    {
        var node = JsonNode.Parse(File.ReadAllText(journal))!;
        return node["Completed"]?.GetValue<bool>() == true ? "with an ended process"
            : node["ProcessId"] is null ? "without a process id" : "with the id of a dead process";
    }

    private void MarkIncomplete()
    {
        var file = RecordFile()!;
        var node = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        node["creationComplete"] = false;
        node.Remove("gitDirectory");
        File.WriteAllText(file, node.ToJsonString());
    }

    private void Follow(string command)
    {
        // The advice must work in both shells people use.
        var pwsh = HasPwsh && (_number % 2 == 1 || !HasBash);
        var result = pwsh ? Execute(_repository, "pwsh", ["-NoProfile", "-Command", command]) : Execute(_repository, "bash", ["-c", command]);
        _log.Add($"$ {command} -> {result.Code} {result.Error}");
        if (result.Code != 0 && !command.Contains(" diff ", StringComparison.Ordinal)) _faults.Add("advised command failed");
    }

    private static bool Kill(Process worker, bool wholeGroup)
    {
        if (!OperatingSystem.IsWindows()) return Signal(wholeGroup ? -worker.Id : worker.Id, 9) == 0;
        try { worker.Kill(entireProcessTree: wholeGroup); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private void WaitForGroup(int group)
    {
        if (OperatingSystem.IsWindows()) { Thread.Sleep(1000); return; }
        for (var watch = Stopwatch.StartNew(); Signal(-group, 0) == 0 || Marshal.GetLastPInvokeError() != 3 /* ESRCH */; Thread.Sleep(5))
            if (watch.Elapsed > AttemptLimit) throw new InvalidOperationException($"case {_number}: a child of the killed worker {group} is still running");
    }

    private static void Pause()
    {
        if (OperatingSystem.IsWindows()) Thread.Sleep(1);
        else _ = SleepMicroseconds(300);
    }

    private T Pick<T>(params T[] values) => values[_random.Next(values.Length)];

    private static string FirstLine(string text) => text.Split('\n')[0] is { Length: > 120 } line ? line[..120] : text.Split('\n')[0];

    private static bool OnPath(string program) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Any(folder => folder.Length > 0 && File.Exists(Path.Combine(folder, OperatingSystem.IsWindows() ? program + ".exe" : program)));

    private static string Git(string directory, params string[] arguments)
    {
        var result = Execute(directory, "git", ["-c", "user.name=a", "-c", "user.email=a@a", "-c", "commit.gpgsign=false", .. arguments]);
        return result.Code == 0 ? result.Output : throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {result.Error}");
    }

    private static (int Code, string Output, string Error) Execute(string directory, string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output.Trim(), error.Result.Trim());
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Signal(int pid, int signal);

    [DllImport("libc", EntryPoint = "usleep")]
    private static extern int SleepMicroseconds(uint microseconds);
}
