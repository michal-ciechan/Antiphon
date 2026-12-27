# Native platform projects

OS-specific code lives in one project per operating system, behind a base class that names every OS-dependent
member. Reading a platform project tells you everything that OS does differently; nothing OS-specific hides behind an
`if (OperatingSystem.IsLinux())` in shared code.

The first area on this pattern is checkpoint cleanup IO (`CheckpointNativeIo`). Other areas with native code
(SessionRunner, Pty, git process launch, credentials, HostCleanup diagnostics) still branch inline and move over one at a
time.

## Layout

| Project | Holds |
|---|---|
| `src/Antiphon.HostCleanup.Native` | The contract (`ICheckpointCleanupIo`, its records) and `CheckpointNativePlatform`, the abstract base. Virtual members carry the portable (BCL-only) answer; abstract members have none. `UnsupportedCheckpointNativePlatform` is the fallback. No OS-specific code except `X64OpenFlags`, which turns the x64 Linux `open(2)` values used in the contract into those of the machine. |
| `src/Antiphon.HostCleanup.Native.Windows` | `WindowsCheckpointNativePlatform`: CreateFile/NtCreateFile handles, NTFS file ids, owner-only DACLs, overlapped reads. |
| `src/Antiphon.HostCleanup.Native.Linux` | `LinuxCheckpointNativePlatform`: statx, openat/unlinkat nofollow walks, `/proc` for process, boot, holder and descriptor paths. |
| `src/Antiphon.HostCleanup.Native.MacOS` | `MacOSCheckpointNativePlatform`: fstatat/fstat, fdopendir/readdir, `fcntl(F_GETPATH)`, `kern.bootsessionuuid`. arm64 and x86_64. |
| `src/Antiphon.HostCleanup` | `CheckpointNativeIo`, the facade callers use (its public API is unchanged), and `CheckpointNativePlatforms`, which picks the implementation once per process. |

Every platform project references only `Antiphon.HostCleanup.Native`. Only `Antiphon.HostCleanup` references the platform
projects, so a platform project cannot reach back into shared code.

## Choosing platforms at build time

All platform projects compile on any OS (P/Invoke declarations bind only when called), so by default a build includes
all of them and the right one is chosen at runtime. A build that only ever runs on one OS can leave the others out:

```sh
dotnet build -p:AntiphonNativePlatforms=linux        # or windows, macos; default all
AntiphonNativePlatforms=linux dotnet build           # the same, from the environment
```

`AntiphonNativePlatforms` is set in `Directory.Build.props`. For each included OS, `Directory.Build.targets` defines
`ANTIPHON_NATIVE_WINDOWS`, `ANTIPHON_NATIVE_LINUX` or `ANTIPHON_NATIVE_MACOS` in every project, and
`Antiphon.HostCleanup.csproj` adds that OS's `ProjectReference`. Code that names a platform type (the factory, and tests of
Windows internals) sits inside the matching `#if`. If the build leaves out the OS it runs on, the process gets
`UnsupportedCheckpointNativePlatform`, which refuses every native operation exactly as the combined class refused an
unknown OS. Only single values are supported, because the land-graph audit admits plain string conditions and no list
functions.

`AntiphonNativePlatforms`, `DefineConstants` and the seven elements that read them are on the land-graph audit's reviewed
lists (`LandGraphPrecheck.AllowedProperties`, `EvaluationExpressionPolicy.ReviewedEnvironmentProperties`, and the pins in
`server/Application/Services/LandVerificationBuildGraph.pins.txt`). Changing one of those elements changes its pin.

## macOS notes

- `CheckpointReadOpen.UnixFlags` carry the `open(2)` values of x64 Linux. The macOS platform translates each known bit and refuses
  any other, so a flag added on the Linux side fails closed on macOS.
- The nofollow walk resolves only the root-owned system links `/var`, `/tmp` and `/etc` (to `/private/...`). They live on
  the sealed system volume, and every temporary path on macOS is under `/var`. Any other symlink component is refused,
  as on Linux.
- `fcntl(F_GETPATH)` answers canonical paths (`/private/var/...`). When that is exactly the requested path with only the
  system links resolved, the handle reports the requested spelling, so a root named the same way compares as on Linux.
  Any other difference, including letter case on a case-insensitive volume, is reported as the kernel gave it and the
  read is refused.
- `ICheckpointCleanupIo.IsTrustedSystemLink` (default false; fakes keep it) lets the ancestor walks in `SafeWrite` and
  `SafeDelete` pass over exactly those three links, and only while each is still a root-owned, `SF_RESTRICTED` (System
  Integrity Protection) symlink to `private/<name>`. Tree walks inside a root are unchanged.
- Darwin `ENOTEMPTY` is 66 (Linux 39). Anchored-delete errors carry the number and the words "directory not empty",
  which the ledger already matches, so no caller tests a Darwin number.
- Test hosts: `tests/Shared/MacCanonicalTempDirectory.cs` (compiled into every test project with
  `PwshPrivateCache.cs`) rewrites a `TMPDIR` under `/var/` to `/private/var/` at module load, so temporary roots and
  their git work trees use the real path. It does nothing on other OSes.
- macOS behaviours some tests branch on: APFS refuses file names that are not UTF-8, and .NET's `File.Copy(overwrite)`
  replaces (clones) the destination instead of writing through a hard link.
- Truncation is made durable with `fcntl(F_FULLFSYNC)`; plain Darwin `fsync` stops at the drive cache.
- There is no `/proc`: `Holder` is unknown (null), and the process start token is `Process.StartTime`.
- `DeleteOwnedTree` (Linux and Windows) has no caller today and is not implemented on macOS; it refuses.
- The x86_64 entry points (`fstatat$INODE64`, `readdir$INODE64` and the others) are declared but have only been exercised
  on arm64.

## Adding an area

1. Put the contract and an abstract `<Area>NativePlatform` base in a `.Native` project with no OS code.
2. Move each OS branch into `<Area>.Native.<OS>` as an override, unchanged. A move is easier to review than a rewrite.
3. Keep the existing facade's public API, and have it delegate to a platform chosen once with the `ANTIPHON_NATIVE_<OS>`
   constants.
4. Add the conditional `ProjectReference`s, then pin the new elements for the land-graph audit.
