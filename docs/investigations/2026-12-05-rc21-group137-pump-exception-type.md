# Why the transcript pump witness failed in Windows rc21 group 137

Windows qualification run `cd046dd0` at `d40e7ac19f98b238a42537e2fda3967c5cf26597` reported one failure in 361 tests in `antiphon-ordinary-all-group-137`. After 0.29 s, `Transcript_pump_propagates_permanent_io_errors` reported that it expected `PathTooLongException` and got `IOException`. The exception reached the test well before its one-second deadline.

## Introducing commit

Commit `59aa075da020d30d2e20657baf6b9768a27bbc76` introduced the witness for the rc20 group 70 child-written reads repair. Commit `f2c0fdbd8eef116fe724e4399bd770063063dae9` made the pump propagate permanent read errors. Batch 92 landed the witness with its original exception assertion. [Witness at the rc21 pin](https://github.com/michal-ciechan/Antiphon/blob/d40e7ac19f98b238a42537e2fda3967c5cf26597/tests/Antiphon.Tests/TestHelpers/LiveFixtureTextTests.cs#L20)

The fixture appends a 1,024-character filename component to the temporary directory. On Linux, .NET maps `ENAMETOOLONG` to `PathTooLongException`. Windows extended-length paths still have per-component limits. The Windows .NET file-open path maps `ERROR_FILENAME_EXCED_RANGE` to `PathTooLongException`, `ERROR_PATH_NOT_FOUND` to `DirectoryNotFoundException`, and otherwise unmapped Win32 errors to plain `IOException`. The supplied rc diagnostic gives the managed type without a native error code. Git's checkout setting `core.longpaths` governs Git operations. [Unix .NET mapping](https://github.com/dotnet/runtime/blob/v9.0.0/src/libraries/Common/src/Interop/Unix/Interop.IOErrors.cs#L102-L151) · [Windows .NET mapping](https://github.com/dotnet/runtime/blob/v9.0.0/src/libraries/Common/src/System/IO/Win32Marshal.cs#L22-L67) · [Windows path limits](https://learn.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation)

## Approving review

The approving subtractive review `998eacc8-606c-4e1b-ad5f-4d331df5dd4a` recorded Full scope on `d4fdb3fd5749d5e940fc3e0bfc2cd2ba9000dd4c`. Its fresh Linux filters were `/*/*/CheckCompactionCrashTests/*` (9 passed) and `/*/*/LiveFixtureFileSharingTests/*` (5 passed). It also inspected Code task `0b021e8b`'s Linux checkpoints, including CP-2, `LiveFixtureTextTests` (9 passed). The earlier Linux review `b080b77b` ran the portable queue receipt cases and the separate file-sharing class. Merge `0b593b64` ran its landing tools on Linux.

## Why the gate missed it

`LiveFixtureTextTests` is an ordinary `Unit` class in `Antiphon.Tests`. It was in the Code selection on Linux, where the file-open error satisfied the original subtype assertion. A native Windows execution was needed to observe the different error type for this input. The repaired witness accepts the `IOException` family, rejects expected file absence and the sharing and lock violation HRESULTs, and checks that the deadline is still live. It exercises the same real file-open path.

The slot-gated Linux rerun at the rc21 pin reproduced the original pass. The TRX recorded `Transcript_pump_propagates_permanent_io_errors` as `Passed` in 0.161 s, confirming that this runtime surfaced `PathTooLongException`.

## Batch 92 portability audit

I reviewed the 56 test paths in the child-written reads branch from `6ddce9b30c2c7546cb364a628bb5ff38ad66c735` through `d4fdb3fd5749d5e940fc3e0bfc2cd2ba9000dd4c`. I also checked the intermediate `LandingGitTests.cs` and `PtyHostFakeHost.cs` changes, which were withdrawn before landing. The long-name assertion was the sole confirmed Windows mismatch. The directory witnesses use the documented directory-open exception. Other changed assertions check JSON or protocol data, contention outcomes, or platform-specific behavior under Linux exclusions and platform branches. [File-open exception contract](https://learn.microsoft.com/en-us/dotnet/api/system.io.file.open?view=net-9.0) · [Withdrawn teardown changes](2026-12-05-child-written-reads-teardown-findings.md)

### Candidates for the next Windows rc

- The Git hook reads the native PID from MSYS `/proc/$$/winpid` and publishes it with `mv`. The shell PID fallback is correct on Linux. Under the Windows rc Git installation, confirm the hook uses the native PID branch and produces the marker before process cleanup. [CardFileGitFailureAcceptanceTests.cs:142](../../tests/Antiphon.Tests/Application/CardFileGitFailureAcceptanceTests.cs#L142)
- The Windows token-inheritance fixture uses an unquoted `cmd.exe` redirection target based on the host temp path. The changed polling helper depends on that marker. The risk depends on the Windows temp path, so carry it as a candidate if the marker times out under a profile with spaces. [RunnerChildClaudeTokenInheritanceTests.cs:58](../../tests/Antiphon.SessionRunner.Tests/RunnerChildClaudeTokenInheritanceTests.cs#L58) · [Windows cmd quoting](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/cmd#remarks)

## Cheapest pre-land check

Propose a native Windows impacted-class row for `tests/Antiphon.Tests/TestHelpers/LiveFixtureText*.cs` and `tests/Antiphon.Tests/TestHelpers/SessionQueueTranscriptPump.cs` → `/*/*/LiveFixtureTextTests/*`. The class covers both permanent read failure and sharing retries.

## Exemption

None.
