# Server2 housekeeping census on 2026-12-07

Cleanup was blocked by incomplete process-holder visibility. The census recorded zero deletions and zero bytes reclaimed. Five paths with terminal owners and newest entries older than 48 hours reached the holder gate, totaling 3,019,284,480 allocated bytes (2.81 GiB).

Measurements are from the server2 runner mount and PID namespaces, as uid 1654. Credential mount labels are redacted. The /state directory measurement excludes provider credential homes and credential-related names. The top-directory census uses allocated bytes and stays on each requested filesystem. The overlay measurement is a lower bound because it reported nine access diagnostics.

| Visible filesystem | Before | After |
|---|---:|---:|
| Shared backing disk for overlay, /work, /tmp and /state | 902G total, 423G used, 443G available, 49% used | 902G total, 429G used, 437G available, 50% used |
| /dev/shm | 64M total, 39M available, 40% used | 64M total, 39M available, 40% used |
| /run/antiphon | 63G total, 59G available, 7% used | 63G total, 59G available, 7% used |

Every visible filesystem with reported capacity had more than 25% available at both samples. The shared backing disk showed 475,451,891,712 bytes available before and 468,987,478,016 after, a net change of -6,464,413,696 bytes during the census. Cleanup accounted for zero bytes of that change.

## Largest remaining consumers

| Path or Docker category | Size | Disposition |
|---|---:|---|
| /work/worktrees | 134.23 GiB | Registered checkouts, runner slots and standalone scratch checkouts. Largest slots were ws-03-d6 (19.34 GiB), ws-06-d4 (16.36 GiB) and ws-03-d5 (16.09 GiB). |
| /tmp | 68.39 GiB | Includes 14.25 GiB under /tmp/antiphon-5f1dc6da.QnJQ6hHc, which contains registered checkouts, and 10.18 GiB of Claude scratch, mostly slot or shared paths. |
| /work/code-evidence | 12.58 GiB | Evidence |
| /work/debug-evidence | 10.07 GiB | Evidence |
| /work/review-evidence | 7.76 GiB | Evidence |
| /work/retained | 6.89 GiB | Retained evidence |
| /state, measured subset | 5.12 GiB | Protected runner state. The session runner accounts for 5.04 GiB. |
| Nested Docker images | 7.441 GB | 16 images, 6 active, 6.61 GB reported reclaimable |
| Nested Docker containers | 230.8 MB | 8 containers, 0 active |
| Nested Docker volumes | 1.608 GB | 25 volumes, 4 active, 1.151 GB reported reclaimable |
| Nested Docker build cache | 0 B | 0 entries |

On November 19 the earlier census showed a 705G backing disk at 65% used, with 243G available. It showed /work at 53G including 49G in worktrees, and /tmp at 135G. Today the backing disk is larger, /work is 176.95 GiB, and /tmp is about half its earlier size. Claude scratch fell from about 29.64 GiB to 10.18 GiB, and the 175 earlier c487-probe directories were absent. The prior /state figure of 41G included provider homes, so it has a wider scope. Nested Docker build cache was 0 B in both censuses. [November 19 census](2026-11-19-server2-housekeeping-census.md), [November 19 temp growth investigation](2026-11-19-server2-tmp-growth.md).

## Fresh candidate inventory

Inventory ran from 2026-12-07T07:13:09.117Z to 2026-12-07T07:13:20.175Z. It enumerated native and alternate build outputs below /work/worktrees, top-level temp directories and logs, and Claude scratch children. It counted 69 worktree registrations in the shared Antiphon repository. Registration and .git checks identified both linked worktrees and standalone Git checkouts. Age uses the newest file or directory mtime in each path. Allocated bytes are a measurement per path, with no estimate of future reclaim. The walk pruned 56 Git, dependency, evidence or credential-name build subtrees and skipped 2 credential-name temp entries. 4 ENOENT diagnostics came from entries that vanished during enumeration. Unknown age includes incomplete inventories.

| Category | Paths | Allocated bytes | <24h | 24–48h | 48h–7d | >7d | Unknown age | Earliest tree mtime | Latest tree mtime | Removals / bytes freed |
|---|---:|---:|---:|---:|---:|---:|---:|---|---|---:|
| alternate bin/obj | 45 | 49,102,282,752 | 11 | 0 | 10 | 24 | 0 | 2026-11-18T21:40:47Z | 2026-12-07T07:13:12Z | 0 / 0 |
| native bin/obj | 1,515 | 86,147,317,760 | 584 | 182 | 213 | 536 | 0 | 2026-11-14T21:58:40Z | 2026-12-07T04:01:35Z | 0 / 0 |
| temp evidence/review | 37 | 11,041,546,240 | 13 | 11 | 11 | 2 | 0 | 2026-11-14T21:50:33Z | 2026-12-07T03:43:22Z | 0 / 0 |
| other temp | 258 | 49,793,802,240 | 13 | 25 | 45 | 173 | 2 | 2026-11-07T11:18:42Z | 2026-12-07T07:02:18Z | 0 / 0 |
| SDK-shaped temp | 1,380 | 5,652,480 | 558 | 448 | 374 | 0 | 0 | 2026-12-04T06:09:58Z | 2026-12-07T07:07:37Z | 0 / 0 |
| temp loose log | 65 | 23,638,016 | 0 | 0 | 0 | 65 | 0 | 2026-11-26T10:23:18Z | 2026-11-28T10:33:27Z | 0 / 0 |
| shared temp cache or runtime | 12 | 237,871,104 | 11 | 0 | 0 | 1 | 0 | 2026-11-07T11:33:46Z | 2026-12-07T07:13:09Z | 0 / 0 |
| build-slot temp | 18 | 36,646,912 | 1 | 6 | 7 | 0 | 4 | 2026-12-05T01:35:41Z | 2026-12-07T07:13:12Z | 0 / 0 |
| temp symlink | 1 | 0 | 0 | 0 | 0 | 1 | 0 | 2026-11-27T10:40:03Z | 2026-11-27T10:40:03Z | 0 / 0 |
| Claude scratch child | 182 | 10,926,370,816 | 0 | 0 | 34 | 144 | 4 | 2026-10-31T00:19:42Z | 2026-12-02T04:32:20Z | 0 / 0 |
| c487 probe | 0 | 0 | 0 | 0 | 0 | 0 | 0 | — | — | 0 / 0 |

The table counts inventory paths. In particular, its age buckets and allocated bytes include protected paths and paths with unknown ownership.

### Exact paths withheld at the holder gate

| Path | Allocated bytes | Newest mtime (UTC) | Owner |
|---|---:|---|---|
| `/tmp/claude-1654/-work-worktrees-task-5b164f58` | 2,248,704 | 2026-11-29T01:38:53Z | `5b164f58-bb42-47e2-99b5-d3f9fd603f14` (Succeeded, session Stopped) |
| `/work/worktrees/card-task-acace01a-linux/bin-launcher` | 157,212,672 | 2026-11-28T02:44:28Z | `acace01a-dc17-428f-a38c-11b488fcb355` (Succeeded, session Stopped) |
| `/work/worktrees/card-task-acace01a-linux/tests/Antiphon.Tests/bin-c2103-observe` | 1,351,286,784 | 2026-11-28T03:00:08Z | `acace01a-dc17-428f-a38c-11b488fcb355` (Succeeded, session Stopped) |
| `/work/worktrees/card-task-acace01a-verify/bin-launcher` | 157,212,672 | 2026-11-28T03:08:56Z | `acace01a-dc17-428f-a38c-11b488fcb355` (Succeeded, session Stopped) |
| `/work/worktrees/card-task-acace01a-verify/tests/Antiphon.Tests/bin-c2103-observe` | 1,351,323,648 | 2026-11-28T03:34:05Z | `acace01a-dc17-428f-a38c-11b488fcb355` (Succeeded, session Stopped) |

The five paths comprise four alternate build outputs and one Claude scratch directory. The task detail API confirmed terminal task and stopped session status. Git confirmed the four alternate outputs are ignored and absent from the tracked tree. Owner `1c23b333-0e6c-4d38-93ee-3a999e96a260` was also Succeeded with a stopped session. Its scratch still contains a registered worktree and evidence.

The PID-level /proc scan attempted 160 non-zombie processes and could not inspect 6 live process entries (PIDs 1, 7, 54, 92, 9992, 31395). It observed no holder for the five exact paths. The documented /usr/local/lib/antiphon-workspace-holder-probe was absent in this runner image. Noninteractive sudo required a password. A server2 execution context with complete cwd and descriptor visibility is required to recheck the literal paths. [Runner holder probe](../docker-stack.md#runner-workspace-slots-on-the-volume-card-0824-s1).

### Skip reasons

Counts overlap when a path had several reasons.

| Observed reason | Paths |
|---|---:|
| holder scan incomplete | 3,513 |
| unknown producing task | 3,507 |
| newest entry younger than 48h or age unknown | 1,865 |
| registered checkout native outputs | 1,515 |
| name does not bind to a task | 1,380 |
| live holder in path or enclosing checkout | 421 |
| shared Claude scratch or slot path | 180 |
| unbound loose log | 65 |
| contains evidence directory | 51 |
| contains Git checkout or registration | 40 |
| review or evidence | 37 |
| credential-related name omitted | 28 |
| shared lease name has no task ID | 18 |
| shared cache or runtime | 12 |
| inventory incomplete | 10 |
| link in candidate | 5 |
| review or evidence worktree | 3 |
| uid, mount or device mismatch | 2 |
| temp entry is a symlink | 1 |

The live-holder count includes holders in the enclosing checkout. All four API-confirmed build outputs had a stopped owner session. Other build outputs in reusable slots need producing-task evidence because a slot name identifies the checkout layout and can span many owners. The SDK-shaped directories, lease names and loose logs supplied no confirmed task owner. The holder gate prevented all removals.

## Before and after mount census

```text
2026-12-07T07:09:24Z
Filesystem                         Size  Used Avail Use% Mounted on
overlay                            902G  423G  443G  49% /
proc                                  0     0     0    - /proc
tmpfs                               64M     0   64M   0% /dev
devpts                                0     0     0    - /dev/pts
sysfs                                 0     0     0    - /sys
tmpfs                               63G     0   63G   0% /sys/fs/cgroup
cgroup                                0     0     0    - /sys/fs/cgroup/systemd
cgroup                                0     0     0    - /sys/fs/cgroup/cpuset
cgroup                                0     0     0    - /sys/fs/cgroup/rdma
cgroup                                0     0     0    - /sys/fs/cgroup/freezer
cgroup                                0     0     0    - /sys/fs/cgroup/net_cls,net_prio
cgroup                                0     0     0    - /sys/fs/cgroup/blkio
cgroup                                0     0     0    - /sys/fs/cgroup/hugetlb
cgroup                                0     0     0    - /sys/fs/cgroup/memory
cgroup                                0     0     0    - /sys/fs/cgroup/cpu,cpuacct
cgroup                                0     0     0    - /sys/fs/cgroup/perf_event
cgroup                                0     0     0    - /sys/fs/cgroup/pids
cgroup                                0     0     0    - /sys/fs/cgroup/devices
mqueue                                0     0     0    - /dev/mqueue
shm                                 64M   26M   39M  40% /dev/shm
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /usr/sbin/docker-init
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /tmp
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /work
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /state
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% [credential mount]
tmpfs                               63G  4.0G   59G   7% /run/antiphon
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /etc/hosts
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /etc/hostname
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /etc/resolv.conf
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /var/lib/docker
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /home/app/.nuget/packages
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /var/cache/antiphon/nuget-scratch
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  423G  443G  49% /home/app/.npm/_cacache
Filesystem                           1B-blocks         Used    Available Use% Mounted on
overlay                           968012517376 453159972864 475451891712  49% /
/dev/mapper/ubuntu--vg-ubuntu--lv 968012517376 453159972864 475451891712  49% /work
/dev/mapper/ubuntu--vg-ubuntu--lv 968012517376 453159972864 475451891712  49% /tmp
/dev/mapper/ubuntu--vg-ubuntu--lv 968012517376 453159972864 475451891712  49% /state
shm                                   67108864     26357760     40751104  40% /dev/shm
tmpfs                              67591200768   4272795648  63318405120   7% /run/antiphon
nsfs                                  -     -     -    - /run/docker/netns/default

2026-12-07T07:13:57Z
Filesystem                         Size  Used Avail Use% Mounted on
overlay                            902G  429G  437G  50% /
proc                                  0     0     0    - /proc
tmpfs                               64M     0   64M   0% /dev
devpts                                0     0     0    - /dev/pts
sysfs                                 0     0     0    - /sys
tmpfs                               63G     0   63G   0% /sys/fs/cgroup
cgroup                                0     0     0    - /sys/fs/cgroup/systemd
cgroup                                0     0     0    - /sys/fs/cgroup/cpuset
cgroup                                0     0     0    - /sys/fs/cgroup/rdma
cgroup                                0     0     0    - /sys/fs/cgroup/freezer
cgroup                                0     0     0    - /sys/fs/cgroup/net_cls,net_prio
cgroup                                0     0     0    - /sys/fs/cgroup/blkio
cgroup                                0     0     0    - /sys/fs/cgroup/hugetlb
cgroup                                0     0     0    - /sys/fs/cgroup/memory
cgroup                                0     0     0    - /sys/fs/cgroup/cpu,cpuacct
cgroup                                0     0     0    - /sys/fs/cgroup/perf_event
cgroup                                0     0     0    - /sys/fs/cgroup/pids
cgroup                                0     0     0    - /sys/fs/cgroup/devices
mqueue                                0     0     0    - /dev/mqueue
shm                                 64M   26M   39M  40% /dev/shm
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /usr/sbin/docker-init
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /tmp
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /work
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /state
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% [credential mount]
tmpfs                               63G  4.0G   59G   7% /run/antiphon
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /etc/hosts
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /etc/hostname
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /etc/resolv.conf
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /var/lib/docker
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% [credential mount]
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /home/app/.nuget/packages
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /var/cache/antiphon/nuget-scratch
/dev/mapper/ubuntu--vg-ubuntu--lv  902G  429G  437G  50% /home/app/.npm/_cacache
nsfs                                  -     -     -    - /run/docker/netns/default
Filesystem                           1B-blocks         Used    Available Use% Mounted on
overlay                           968012517376 459624386560 468987478016  50% /
/dev/mapper/ubuntu--vg-ubuntu--lv 968012517376 459624386560 468987478016  50% /work
/dev/mapper/ubuntu--vg-ubuntu--lv 968012517376 459624386560 468987478016  50% /tmp
/dev/mapper/ubuntu--vg-ubuntu--lv 968012517376 459624386560 468987478016  50% /state
shm                                   67108864     26357760     40751104  40% /dev/shm
tmpfs                              67591200768   4272795648  63318405120   7% /run/antiphon
```

## Top 25 directory sizes by root

Each section starts with the total for the requested root. Subsequent rows list up to 25 measured child directories. Sizes are allocated bytes.

```text
PATH /
3231559680	/
2390896640	/usr
621035520	/opt
173641728	/home
32403456	/var
11788288	/app
1732608	/etc
36864	/run
4096	/srv
4096	/root
4096	/mnt
4096	/media
4096	/boot
du diagnostics: 9

PATH /work
189999312896	/work
144047579136	/work/worktrees
13504413696	/work/code-evidence
10814615552	/work/debug-evidence
8327843840	/work/review-evidence
7402033152	/work/retained
3326484480	/work/receipt-10141fba.IZq99Fmj
924659712	/work/repos
781828096	/work/merge-evidence
469995520	/work/c5c76-linux.riiiKN
59392000	/work/test-evidence
56586240	/work/c2126-final-c9ee1e20
55447552	/work/c2126-round2.PFjUvcHp
53800960	/work/c2126-round3-repair-05417965
47472640	/work/c2126-review3.Jv7vnhqP
35721216	/work/c2126-round1.CpmjfSxq
22331392	/work/antiphon-c2126-r1.2uPXlTof
20459520	/work/c2126-review2.d1GcfsxX
15470592	/work/c2126-evidence.XYZIV6GW
15024128	/work/a362d084-merge
9007104	/work/workspace-bindings
2543616	/work/evidence
2428928	/work/c2126-ba0a5077.7TKYxYLO
2179072	/work/c2109-a86c5461.jntrOm
1531904	/work/a754972c-rows
393216	/work/cache
du diagnostics: 0

PATH /work/worktrees
144131551232	/work/worktrees
20761362432	/work/worktrees/ws-03-d6
17571696640	/work/worktrees/ws-06-d4
17273323520	/work/worktrees/ws-03-d5
11277291520	/work/worktrees/ws-08-d4
10967048192	/work/worktrees/ws-07-d2
8917929984	/work/worktrees/ws-09-d2
5990748160	/work/worktrees/c77442929-final.UIhDgX
4962549760	/work/worktrees/c0363-red-142edbb0.1Ql8Iy
2994708480	/work/worktrees/checkpoint-overhead-be2c1c43-after
2974531584	/work/worktrees/gh62-s1-review.R3RBwQ3x
2882785280	/work/worktrees/antiphon-b8aaa188-bisect
2879361024	/work/worktrees/ws-05
2795188224	/work/worktrees/ws-02-d5
2641793024	/work/worktrees/ws-10-d2
2571350016	/work/worktrees/ws-06-d4-master-319e4fca
2500288512	/work/worktrees/ws-01-d4
2463567872	/work/worktrees/c0824-compose-out
2096922624	/work/worktrees/card-task-acace01a-verify
2056335360	/work/worktrees/ws-06-d3-c2135-4716041b
2038374400	/work/worktrees/c2127-check-fd295ef9
2038284288	/work/worktrees/checkpoint-326accc3
2034233344	/work/worktrees/ws-06-d3-c2133.7k1efi
2030923776	/work/worktrees/card-task-acace01a-linux
1749053440	/work/worktrees/c2130-repair-row.dpyWWWSx
1741590528	/work/worktrees/c2130-r3-cd16b044.RMgx287g
du diagnostics: 0

PATH /work/retained
7402033152	/work/retained
277430272	/work/retained/43f677a2dbfb44628ea0b741672136d9
188198912	/work/retained/76357f8913ae4dc78c799ba69b04d0e4
187715584	/work/retained/6e6f0e1173684550ac099640e533a1ec
187555840	/work/retained/cea3522f39ff42a688e50a919d9d0f3e
186974208	/work/retained/f2b0a4cb90b34435b6509bcb708b8888
98291712	/work/retained/e0a2a0a10fbc4a8e9c96d19323c0f18a
98091008	/work/retained/c6f69e15b66445cc8fb9789f29ac5f7d
98082816	/work/retained/55ef718d0a7e44319804c8b21ac55b36
98000896	/work/retained/3b3b39b7b7f14290863c498ffce996a4
97984512	/work/retained/4e9ff0d803714db78e0ee275ecc8d77c
97591296	/work/retained/1148d54384934398959f9452960e0672
97476608	/work/retained/fa0c03aa564748a8927395a355aa59f8
97320960	/work/retained/979c6b681e3241b390d69822e44b0736
97148928	/work/retained/45c256a5834a4f30b88a1243563aa574
96935936	/work/retained/18342bdbc3524be6bf8b10c038b89fa2
53657600	/work/retained/9ea2fee442ac4629a1a9c15ab8192efc
7901184	/work/retained/44b5cf91ae4c44d7aa9009e480cc060e
7843840	/work/retained/1205d0785c6e42f382ac6c87fd5a6550
7716864	/work/retained/bff5c4c6c5524174bbccea231159921a
7643136	/work/retained/746a7d08da794550bebaded9efd779c3
7573504	/work/retained/d1b92a07c73b40c3a9c5a35f9e2ce4d5
7458816	/work/retained/dd9cd5003f6d4beab8208a24d7ff64c9
7446528	/work/retained/76a81b9772d0467489e3e50ab7f80344
7442432	/work/retained/4b850e45a18f40a1bffebc52b61aa87f
7438336	/work/retained/f8ff74c375d7402db52b1ad29d87e6dd
du diagnostics: 0

PATH /work/review-evidence
8327864320	/work/review-evidence
4986966016	/work/review-evidence/fbe5fcb2-0306-4e19-8ec4-2a286413280e
1162375168	/work/review-evidence/6b9e0665.MLzuYpyt
746561536	/work/review-evidence/task-90d52fad
487284736	/work/review-evidence/98960da2.znyN8yCk
478793728	/work/review-evidence/7ca18459.gtsK2K0c
291651584	/work/review-evidence/task-1b46177c
62791680	/work/review-evidence/2d938552-93f8-4ec2-8fac-1cfaf006760b
8687616	/work/review-evidence/1178705c-556f-440e-822c-7962b0a7b39a
5767168	/work/review-evidence/a6ba5b4f-7580-4c5a-b464-61aa5fcca0fa
5705728	/work/review-evidence/50fa20d7-2855-46d9-91d5-6d63e7bf39c3
5693440	/work/review-evidence/301910bf-dfd0-4ddd-9812-d8a2cd4d2b97
4354048	/work/review-evidence/e057a02b-f943-459a-b10f-0ad34df33cae
4317184	/work/review-evidence/5dd11ec0-9771-4694-9422-3aeddb83e641
3756032	/work/review-evidence/5c530e2b-29ba-4322-919f-0e4f7abd8691
3010560	/work/review-evidence/414f265a-e60c-4411-84f2-0ea9b80194c8
2863104	/work/review-evidence/43d9ee01-6a5b-4bda-8454-36080c1a174e
2674688	/work/review-evidence/7ac8637f-c3c0-47bf-a53a-1f8f55de7d99
2461696	/work/review-evidence/e9453abb-81d8-41ec-8ef3-a8823777ebf3
2289664	/work/review-evidence/f8fbb57e-c6cf-4b16-b7be-c770b67ee1b2
2174976	/work/review-evidence/8ecbe403-7836-4e6b-b661-1a94036ae6c4
2166784	/work/review-evidence/00b565f0-b972-4e72-8d64-147690db10bc
2150400	/work/review-evidence/task-bbe98c2a
2113536	/work/review-evidence/da014a40-d3e6-48b1-b6d9-50fa615160ae
1998848	/work/review-evidence/b4545495-320e-4457-9b01-3d97797f7131
1880064	/work/review-evidence/6adb9b5c-0428-473c-8a8d-c8fe744daf06
du diagnostics: 0

PATH /tmp
73430511616	/tmp
15299887104	/tmp/antiphon-5f1dc6da.QnJQ6hHc
10926637056	/tmp/claude-1654
5204738048	/tmp/antiphon-card-2269-base-31b4f119
5006270464	/tmp/c2301-scratch-merge-JUuosu
5005504512	/tmp/card-2289-f5b53366-final-golden.h7Ig9A
5002235904	/tmp/card-2289-f5b53366-golden.35qtap
4996186112	/tmp/antiphon-c2292-baseline-z63LhXmp
4986306560	/tmp/c2275-r2-base.c1IaGF
4983443456	/tmp/antiphon-review-00b565f0.u9sVONa2
4983439360	/tmp/antiphon-review-d8f55eb5.IJBsv2vG
899846144	/tmp/antiphon-batch79-sdk-znw1yE
637001728	/tmp/antiphon-ab391c78.4QSM3f
597569536	/tmp/antiphon-s1-baseline-3d999faf
577482752	/tmp/antiphon-f57ef25e-base.zuYlYP
561328128	/tmp/card-2289-review-0428b933.8xOS3aWe
392835072	/tmp/antiphon-7530c1f0-baseline.BK6arI
313458688	/tmp/c2301-master-fKeUNu
312725504	/tmp/card-2289-f5b53366-master.luwwri
272752640	/tmp/antiphon-card-2301-ab0b8395
194744320	/tmp/c2301-review-70000c8d.uER19b3f
178749440	/tmp/card-2289-review-65154fda.JlVgviKh
134017024	/tmp/dotnet-tools
92966912	/tmp/a4018Hp
79831040	/tmp/node-compile-cache
70299648	/tmp/antiphon-review-d1594f83.cZTTLsc6
du diagnostics: 0

PATH /state
5492486144	/state
5413986304	/state/session-runner
67129344	/state/runner-logs
7655424	/state/logs
3284992	/state/launch-generations
413696	/state/host-load
4096	/state/pty-hosts
du diagnostics: 0

NESTED DOCKER
TYPE            TOTAL     ACTIVE    SIZE      RECLAIMABLE
Images          16        6         7.441GB   6.61GB (88%)
Containers      8         0         230.8MB   230.8MB (100%)
Local Volumes   25        4         1.608GB   1.151GB (71%)
Build Cache     0         0         0B        0B
2026-12-07T07:10:01Z
```
