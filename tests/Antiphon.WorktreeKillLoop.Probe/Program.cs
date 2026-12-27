// Kills the creation of a task worktree at random moments, then lets it run again and checks what it made.
//
//   scripts/antiphon build-slot --label kill-loop -- dotnet run --project tests/Antiphon.WorktreeKillLoop.Probe -- [options]
//
//   --cases <n>       cases to run (default 280, about one minute on an 18-core Mac)
//   --seed <n>        picks each case's start state, number of kills and kill moments (default 1). The moment is counted in
//                     file changes seen from outside, so two runs with one seed are alike but not identical.
//   --parallel <n>    cases at a time (default 6)
//   --keep-journals   do not delete the dead child-process journals; see below
//
// Each case has its own small repository and worktree root. A worker process (this program again) calls the real
// DelegationWorktreeService.CreateForTaskAsync and is killed with SIGKILL one to three times, mostly together with its git
// child. The table shows what the kills left behind and how the next, undisturbed attempts ended. "BAD" marks a prepared
// worktree with the wrong branch, commit, base or files, or advice from a refusal that did not work.
//
// The journal: before each git command that changes a repository the server writes a file to <git dir>/antiphon/children
// (RepositoryChildJournal) and deletes it when the command has ended. A kill in between leaves the file, and while it is
// there every later attempt is refused as repository_busy. Without --keep-journals the loop deletes those files after each
// kill, as an operator would with recover-repository-children, so that the worktree states behind them are tested. With
// --keep-journals it leaves them and counts the next attempts that are refused because of them: before CARD-0648 all of
// them, afterwards none that can be recovered. By then no process of the killed worker is alive; the loop waits for that.
// Recovery that lives outside CreateForTaskAsync, such as a background service, must be called in Worker.RunAsync to count.
//
// Exit code: 0 every case was prepared and correct and no attempt was refused as busy; 1 otherwise; 2 wrong options.
// Everything is created in one new folder under the temp directory, which is deleted at the end, also after Ctrl+C.
using Antiphon.WorktreeKillLoop.Probe;

if (args is [Worker.Argument, var repository, var root, var task]) return await Worker.RunAsync(repository, root, Guid.Parse(task));

int cases = 280, seed = 1, parallel = 6;
var keepJournals = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--keep-journals") { keepJournals = true; continue; }
    if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out var number) || number < (args[i] == "--seed" ? 0 : 1)) return Usage(args[i]);
    switch (args[i++])
    {
        case "--cases": cases = number; break;
        case "--seed": seed = number; break;
        case "--parallel": parallel = number; break;
        default: return Usage(args[i - 1]);
    }
}

return KillLoop.Run(cases, seed, parallel, keepJournals);

static int Usage(string option)
{
    Console.Error.WriteLine($"Unknown or incomplete option {option}. Options: --cases <n> --seed <n> --parallel <n> --keep-journals");
    return 2;
}
