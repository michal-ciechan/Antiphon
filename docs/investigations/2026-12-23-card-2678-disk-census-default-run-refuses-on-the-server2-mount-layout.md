# CARD-2678 | Disk census default run refuses on the server2 mount layout

**Confirmed on server2, 2026-12-23.** The default census rejects the mounted `/tmp` before any walk. A second check rejects even a directory below it. Zero measured bytes therefore says nothing about disk usage.

Antiphon CARD-2678 revision 1 is the dispatch move, with no closure verdict. CARD-2269's closing verdict records the landing at `4e25b71ac1f71ab86e4dd52840ddc343e7c2bda8` and explicitly leaves this follow-up open. Fetched master `bea6d9125caaa53e53e1eae2f274ba345ad8acec` has no later change to either census source or its test class. All three match Review `ab32c152` at `ebe49b9606b4d56615078a51ce57fc485ddca2f6`.

## Native evidence

`docker-compose.server2-runner.yml:122-126` mounts two named volumes. In this runner, `/proc/self/mountinfo:22-23` fields 1–5 show distinct, non-nested filesystem roots on one ext4 device.

```text
3750 3727 253:0 /var/lib/docker/volumes/antiphon-runner_work/_data /work
3751 3727 253:0 /var/lib/docker/volumes/antiphon-runner_runner-tmp/_data /tmp
```

`stat -c '%n %Hd:%Ld %i'` returned device `253:0` for all rows. Inodes were 18743555 for `/tmp`, 18743562 for `/tmp/.dotnet` and 18743551 for `/work`. The seven directories in `scripts/lib/Antiphon.Scripts/DiskCensus.cs:109-112` had distinct inodes 22457863, 19152741, 19284034, 19283580, 22591409, 19128780 and 24141743 in source order. None was a mount point.

At 10:17:24–25 UTC, five read-only invocations of `scripts/antiphon disk-census` without proof each wrote zero stdout bytes. The first two stderr streams matched byte for byte.

| Arguments | Exit | Measured bytes | Report |
|---|---:|---:|---|
| None | 1 | 0 | `complete=false`, `incomplete population=/tmp cause=mount` |
| `--root /work --temp /tmp` | 1 | 0 | Same |
| `--root /work --temp /tmp/.dotnet` | 1 | 0 | `overlapping_populations` for each of the seven evidence directories |
| `--root /work --temp /work/debug-evidence` | 1 | 0 | `overlapping_populations` for `temp` |
| `--root "$D/work" --temp "$D/tmp"` | 0 | 10 | `complete=true`, 3 bytes too young, 7 report-only |

`D` was a private directory under this checkout's `.antiphon/` on `/work`. The two populations each contained one fresh payload, under `tmp/antiphon-0123abcd-master` and `work/debug-evidence/task-0123abcd` respectively.

## Two independent refusals

`scripts/lib/Antiphon.Scripts/DiskCensusCommand.cs:26-35,172-176,179-206` defaults to `/work` and `/tmp`. The Linux adapter retains drive names and supplies a mount flag plus device and inode. It lacks the filesystem root from mountinfo field 4.

1. `DiskCensus.cs:165-201` tracks the last mount along each path. Explicit Debug overlap fails the path check first. For the defaults, `tempMount == temp` ends admission before the work root is inspected.
2. With `/tmp/.dotnet`, the temp mount remains `/tmp`. At `DiskCensus.cs:204-227`, all seven identities are unique, but each shares the temp device while `workMount != tempMount`. Each fails the second half of the overlap condition. Neither refusal reaches enumeration. `DiskCensusCommand.cs:100-117` suppresses the list on incomplete runs.

## Coverage and scope

Review `ab32c152` recorded 14/14 passing in CP-5, run `20261223-060913-2159` (filter `/*/Antiphon.Tests.Scripts/Card2269DiskCensusCommandTests/*`). `tests/Antiphon.Tests.Scripts/Scripts/Card2269DiskCensusCommandTests.cs:311-325,435-469,517-530` covers refusals for aliases, nesting, mounted or invalid roots before traversal and a same-mount sibling success. Lines 602-609 and 659-665 use synthetic identities and mount flags. No positive case represents the two volume roots above.

No server restart or runner rollout is needed for this checkout-local CLI (`scripts/lib/Antiphon.Scripts/Program.cs:394-395`, `docs/testing-and-build.md:1606-1619`). Scheduled retention and disk-pressure protection run independently. Live skipped counts, unknowns, totals and eventual completeness remain undetermined because admission stopped the walk (`docs/docker-stack.md:1506-1524`).

## Not done, noted

Review suggested using Linux mount-root evidence to admit only proven disjoint populations at both checks, retaining alias, nesting and uncertainty refusals and covering the observed layout as a positive case.
