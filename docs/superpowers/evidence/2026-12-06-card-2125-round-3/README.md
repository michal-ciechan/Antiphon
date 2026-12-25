# CARD-2125 round three OS witness inventory

The [witness declaration](os-witnesses.json) inventories the repair from `bf63f6b984499359be40f9b9b9b22ee495cdfc5f` to `1ce3d8c856e5297e0eec11fdd67339dccd5625c7`. It records 37 lexical OS candidates across 10 inspected paths. See each path's base and head line numbers, disposition and witness IDs in the declaration.

| Behavior | Production entry | Evidence |
| --- | --- | --- |
| Windows preflight | `RunnerHttpCredentials.IsLocalAbsolutePath` checks a drive's native type before opening it. | `Windows_credential_reader_requires_a_fixed_local_volume` is required on Windows and excluded on Linux. It selects a real nonfixed drive letter and uses a real owner-private fixed-volume file as the acceptance case. Native execution is pending. |
| Windows opened file | `RunnerHttpCredentials.Read` verifies disk type and the actual handle's fixed local volume GUID before reading. | CP-5 tests the resolved-volume decision with local, remote and unqualified paths. The Windows witness uses native file and volume handles. A real mapped SMB share was outside the fixture and remains unverified. |
| Linux owner-private read | `RunnerHttpCredentials.Read` checks statx metadata on the file descriptor. | CP-5 runs on Linux, including a preexisting mode-0600 credential and startup reuse. |
| macOS owner-private read | `RunnerHttpCredentials.Read` uses Darwin descriptor metadata to verify owner, mode, link count and ACL absence. | The CP-5 startup reuse, first-use and concurrent-publication methods require a macOS run. The Darwin descriptor ABI is pending. |
| macOS first publication | `OperatorTokenFile.ReadOrCreate` uses an exclusive native rename when publishing on macOS. | The same three CP-5 methods cover first publication, reuse and racing first callers. Native execution is pending. |
| Windows DPAPI | The native capability CLI protects accepted issuer-format bearers and stores them as CurrentUser DPAPI blobs. | `CapabilityScriptTests.issue_does_not_print_the_token_and_dpapi_round_trips` stays required in Windows rc. Native execution is pending. |

Windows mapped input has no acceptable fixed-drive classification. Windows handle admission uses a volume GUID, which network shares lack. [Microsoft GetFinalPathNameByHandleW reference](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfinalpathnamebyhandlew)

Darwin selects the 64-bit inode ABI for descriptor metadata and uses the exclusive rename flag for publication. [Apple XNU stat declarations](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/stat.h) [Apple libc extended stat](https://github.com/apple-oss-distributions/Libc/blob/main/sys/statx_np.c) [Apple XNU rename flags](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/stdio.h)

The changed CLI and live-lane library paths match the startup census. The operator token reader and provisioning are startup dependencies. The exact-candidate Windows probe, restore rehearsal and server activation remain with the release owner. Use the updated CLI with the current owner-private credential file for activation. [Startup-path rc picks](../../../release-gates.md#startup-path-rc-picks)

The initial six checkpoints tested the implementation at 174a0800121323d75725f2219d845299e8c7db4b. The subsequent policy correction resealed the execution policy and its live-lane digest. CP-5 was rerun on the corrected source for this declaration.

The checker returned `OS-WITNESS complete syntax/inventory; execution and runtime identity require Review`. The task evidence root retains the validator's console transcript, checkpoint receipts and fresh TRX under `.antiphon/c2125-checkpoints/round3/`.
