# Antiphon Review triage · 2026-12-23

**Start with CARD-2126, 2549, 2440, 2269 and 2144.** Of 229 in scope, 51 have reviewed work on master, 101 have a next stage, 59 are held and 18 are superseded.

1. **CARD-2126 · Investigate · origin/master · 2–3 h.** Measure current free space, evidence growth and Postgres exposure after the disk-full crash. The last investigation lacked Linux samples. Heartbeat support has since landed.
2. **CARD-2549 · Debug · origin/feat/card-task-a6ef199b · 1–2 h.** Determine what remains to land the terminal lease release. The third review was clean. The Merge helper now conflicts in three files and a later attempt hit provider sign-in refusal.
3. **CARD-2440 · Investigate · origin/master · 1–3 h.** Trace the unhandled server2-temp cold-reset exception in revision 13. Quarantine recovery and visibility landed. CARD-2541 owns activation.
4. **CARD-2269 · Plan · origin/master · 3–5 h.** Use the existing disk census and share measurements with CARD-2126. The December incident recurred after the November crash. Evidence retention still needs a plan. Leave execution off.
5. **CARD-2144 · Plan · origin/master · 2–3 h.** Address the remaining case where an unacknowledged canceled resume can hold a workspace indefinitely. The reviewed repair covered stop retries.

## Scope

The 00:06 UTC listing contained 234 cards, with no truncation. Excluded by request as active at assignment — CARD-2294, CARD-2676 and CARD-2677. Operator holds — CARD-2437, CARD-2132, CARD-2133, CARD-2134, CARD-2135, CARD-2136, CARD-2161, CARD-2640, CARD-2620, CARD-2094 and CARD-2151. Only 2294, 2677, 2094, 2133 and 2151 were in the final 234. No other Review card had an open delegate in the board-scoped check including specialist tasks.

[Investigation, sources and limits](../docs/investigations/2026-12-23-card-0cba44c5-triage-review-column-old-cards.md) · Evidence tip `origin/master` at `2a799bef58352d3980296b25bbca85f85482a80f`. The review column reflects settlement of many kinds of work. It does not certify publication. No board or runtime changes were made.

## A · Landed, awaiting closure (51)

Use the last column as draft closing text after confirming any required linked verification companion, final acceptance and deployment conditions. A publication does not prove activation. Keep the stated outstanding evidence in the reason. PC denotes a positive control for Mutation. Historical Interim scope is limited to the acceptance recorded at the time.

Land identifies a structured publication task. Merge identifies an older integration receipt. Matched gives the source commit whose stable patch ID matches the cited master commit after integration. Task and Review identifiers are short task IDs. “Clean” denotes a recorded verdict and “found no blockers in the stated scope” a favorable written conclusion. Check counts come from those records.

| Card | Publication evidence | Proposed closing reason |
| --- | --- | --- |
| CARD-0817 | Land `f3fc782f` | Master fead34620fd7fef081b9573d121bcd463bd6f85a. Review 0dfbe070 Clean. Non-Antiphon runner push support shipped. Deploy d659de2a recorded live acceptance. Inherited CP-19 unresolved and controls pending. |
| CARD-1224 | Matched `bb4f2811c`, also `0c9b47bac` → `1557475b6d` · task `9d9adb37` | Master b35ed98633c4234f037a0fe589547206cf6b747d. Review b6ebea9c Clean. UnixPty delivery ceilings measured and recorded, with follow-up aa5e14b6. PC-1–10 pending. |
| CARD-1351 | Matched `34083e79c` · task `b28f2cb5` | Master 2d61d1358ac6b1faa692b2e569b78049b1c85453. Review ab4e2125 found no blockers in the stated scope. Output distiller v5 landed. Seat activation separate. The later v6 proposal is CARD-2473. |
| CARD-1379 | Land `e1e0eae5` | Master a05a3456554aebbd01ffb584690b104ee12976f3. Review b1239bb4 Clean. Verification releases the repository lease while retaining worktree identity (f612cbe6). Mutation pending. Backport separately reviewed by 41f0874b. |
| CARD-1527 | Land `cee89aca` | Master 2a22d9b9855424f5d2758e329f3fced39f096df1. Review 507e572b Clean. AppHost watchdog detection and alert safeguards landed. 7c574b4d followed at 3d234eda. R-3/R-4 and PC-1–4 pending. |
| CARD-1597 | Land `b4bb1e71` · subject `c739b97b` | Master 6b614a14800464bdf299b925b307f9acd8e13f51. Review c5516a19 Clean. Qualification timing scanner and size handling ported to master. Linux counts matched the rc. Desktop native load row still pending. |
| CARD-1601 | Matched `e1496bd64`, also `25c715b051` → `0c010abf59` · task `e9436c0d` | Master 82227976ab120b4a8426d7d510606f93ff9f87a3. Review b228ce92 found no blockers in the stated scope. Independent receipt-read supervision landed at 0c010abf and the three-second documentation at cc6a727b. Native Windows load proof remains. |
| CARD-1624 | Merge `421e496e` | Master f5283ad087512bde775f4a43669441e4790f7d86. Review 253f7e9d found no blockers in the stated scope. Tailer rescan and timestamp tie-break repairs shipped on master. Windows cmd classes, NTFS check and PerfView comparison owed. |
| CARD-1690 | Merge `378de644` | Master 2cad8a419ec3644560a9aebdcd5f768897df981b. Review 4230f0b9 found no blockers in the stated scope. Client polling and setup performance work including lazy error printing at 11a142c2 landed after clean R2. Two advisories remain separate. |
| CARD-1701 | Matched `b2448d0e2`, also `f3f92fc62` → `5dc313e839` · task `60cb0a38` | Master 6b0e2f9da792647579c0952c7ebcf0ef15ac6bbc. Review 189595a5 Clean. Slot filing backoff and ref spelling shipped under operator-accepted master-only Interim scope. Follow-up f303b3ec detected the PC-69–73 mutations. Desktop CP-25 and earlier controls remain. |
| CARD-1723 | Matched `e33acee6b`, also `750af1ab9` → `6a8738b4fe` · task `c5d82758` | Master 534e3e66aa061e88eff4658fb5a668b576d009d1. Review 8a2a0e71 Clean. Cancellation and bounded scan fixes shipped. Clean Interim with Unit excluded under CARD-1720. Mutation pending. |
| CARD-1728 | Matched `5acde1e2b`, also `8bf38064e` → `293e7e6a79` · task `b1ceb641` | Master 1d0d4f9f3b9fd7813927c5d81e9271b91c34898f. Review 3d2eb2ca Clean. Unit shard diagnosis at c7216a06 and closed-row Final scope shipped. R2 Full clean. PC-1 and the embedded bundle control pending. |
| CARD-1757 | Matched `86b1a964b`, also `01199454a` → `2e0dbd1c09` · task `67d2b6b3` | Master e54425152eb8817f6adb7975fe2793a8f60a3388. Review ed6858e5 Clean. Host-stats process query repair via aa1cb08e passed 31/31. PC-1–4 pending including native Windows PC-4. |
| CARD-1770 | Matched `34d383692`, also `23e38ffef` → `cad49b3048` · task `39248db6` | Master fbf9418c1f347e3fc8a4256c73f669d9a0b4212e. Review 777ca96d Clean. Release evidence read failures now refuse publication. Controls 1–7 and native Windows checks remain pending. |
| CARD-1818 | Matched `a8e4325b2`, also `674e0d24c` → `df1248539b` · task `22a3d6a2` | Master 09d80f11a71cffa03edebc2866b561a8d0962fcb. Review 5b3c6c26 found no blockers in the stated scope. GC owner and stop-supervisor safeguards shipped including lock ownership df124853. Windows and Mutation pending. A-4/A-5 separate. |
| CARD-1831 | Matched `4791d7307`, also `d037f383d` → `01d2455dfb` · task `2ad4156e` | Master 6079295d27edf054b194d1a51bf130239c0f7ac0. Review 14c87e0b Clean. Backup retarget checks landed. 28dc44fe confirmed active Windmill backup and stale-check schedules. |
| CARD-1832 | Matched `22e52129b`, also `bf0aaaad2` → `449f72b1e4` · task `9b04bed7` | Master acaa9d9b1ef3ab32c5f7776913aa964bdbe70550. Review 9308b48d Clean. Class platform taxonomy S1/S2 landed, Final Full clean. Mutation pending. |
| CARD-1844 | Matched `97b49c3ba`, also `b71dc6516` → `b4420d8d88` · task `6a008315` | Master 243545c48e4225a2982dcb5601c372f3f1bdc552. Review 57962847 Clean. Database move planning and rollback checks shipped, including b4420d8d. c363b9e8 recorded a passing post-cutover canary. Windows parse and controls deferred. |
| CARD-1868 | Land `99e597b8` | Master 64e6de859df76a68c46c445a39f6c9dfe3fd221b. Review 75490c86 Clean. Selector advisory witnesses landed. Type-edge precision D-2 remains a separate resolver decision. |
| CARD-1876 | Land `bc952d17` | Master 354ac095dbab7e089d657900468cadba2d974e0b. Review 1664c52a Clean. Containment ambiguity and no-child handling landed with clean Final Full Review. |
| CARD-1878 | Matched `0340a8cce`, also `1e72b3555` → `42b4f6975a` · task `d7c12587` | Master 661a10f82d54027f428b26e46505d4b36b8ba396. Review 03afb6f5 found no blockers in the stated scope. Structural sort, identifier and case-key advisories shipped. CARD-1965 owns further advisories. PowerShell 5.1 and Mutation pending. |
| CARD-1885 | Matched `2c801bfca`, also `e4db002a7` → `00d0000bba` · task `58c3a29f` | Master 6f5ce63cb209b856d757691c08426f6fad3dfab5. Review fe5b7764 Clean. Compiler cap and trial shipped from 17799819. Windows CP-8/9 and Mutation pending. Default-on remains separate. |
| CARD-1890 | Matched `80b5494f5`, also `80cd228dc` → `b6b015d213` · task `23a610fb` | Master ebb5beb68e47171bf7832e37f6b535f3546b9907. Review 69bc3cb2 found no blockers in the stated scope. Routine coordinator messages moved to Debug at bac7f1d8. Activation follows the rc restart. |
| CARD-1894 | Matched `414938cea`, also `b36cb1f47` → `0d6e311e49` · task `fd90dcd8` | Master 0e03ea037b6be1f450dc3a6db592ede5ef3e754f. Review bfc93b81 Clean. Confirmed Ready debts no longer hold trees (0d6e311e). Preserve Held debts. First post-deploy observation is preview only. |
| CARD-1925 | Matched `eb7bb5473`, also `59dc85ba5` → `011ac5318f` · task `8112d494` | Master 02faa4518da4f848b7f4658d95a632824e04fe5e. Review bf127f48 Clean. Production-query clock witnesses and impacted selection landed. The remaining audited hoists are CARD-1946. Platform-specific proof outstanding. |
| CARD-1955 | Matched `9cb0c9ab1`, also `ef767befb` → `7877669887` · task `235c38c6` | Master 153c72efaa943bb35f3d52ca3f2fb8012559eb79. Review cd9b15c9 Clean. Audit rendering and freshness fence work landed with 78776698. Windows preview and controls remain. CARD-1956 owns the inherited N3 failure. |
| CARD-1957 | Merge `7f6ac898` | Master 7901e9ba537b757740c2913aa2211d513b0b31f2. Review cad48ede found no blockers in the stated scope. MAX_PATH, custody and receipt checks shipped including 819783fd. Native Windows retire-temp preview and Mutation pending. |
| CARD-1968 | Land `ee721a69` | Master 538c33f2d4374ea9b7afce7b33294c4bcb92e734. Review 438b8810 found no blockers in the stated scope. Compiler heap and affinity corrections landed. Policy default stayed zero. A post-rollout measurement remains necessary before any default change. |
| CARD-1978 | Matched `f13fce3e8`, also `53e6fc335` → `bfcf24bcae` · task `c099d1cf` | Master a23bfdc984a7b5b9011fbb895eb9448eb6fd3ade. Review ea96b123 Clean. RcBridge placement skip rostered at bfcf24bc. Final Full clean. PC-1/2 pending. |
| CARD-1979 | Matched `8628247a6`, cherry-pick `a95ebc4439` → `b1523e46` · task `acfe82da` | Master f3efc1cb942b31c066ab931cee032cd740b4b079. Review fed992f6 found no blockers in the stated scope. Cutover UUID key checks shipped with timeout and pin corrections at b1523e46. Native PowerShell handling remains advisory. |
| CARD-1984 | Matched `8a8159595`, also `457b92d33` → `ae39d80bf8` · task `632bba95` | Master 6d3b11351a396103f648325d4fcb4111bd739087. Review 9439df80 Clean. Script-test concurrency repair and stress results landed. Mutation waived. The Windows overlap fixture received a subsequent repair at 95eb1d6a. |
| CARD-2000 | Land `5444bf45` | Master edd710f3952da65fcc606604f5b9ab6746c2d179. Review 4baa5d75 found no blockers in the stated scope. Copy timing and skip-row corrections shipped. All 13 checkpoint rows green and M1/M2 failed as intended. |
| CARD-2004 | Land `12129c89` · task `fa472ac7` | Master 441c46d81fd1a0ec996cda6ba5ea42aa07df15d4. Review 163589c2 found no blockers in the stated scope. Caller redaction and registered attribution landed, including 5f0804e4. Scratch-copy advisory followed in 438c3f76. Windows unobserved. |
| CARD-2006 | Land `d44940d7` | Master b7ae73d843fa8c19f81654e81f13d16011e540e5. Review 0e6a7829 found no blockers in the stated scope. Group-110 shared fixture work landed despite the old parked title. Classes 32/32, guard counts 56 and 55. Windows unobserved and controls pending. |
| CARD-2009 | Land `16766c13` | Master bcd80734025b44edfe7ddf33b5458a689faee7be. Review ec77dddc Clean. Owner-map and E2E advisories cleared R3. CP-9 was explicitly unrun under the one-build rule. |
| CARD-2022 | Land `cf792bfc` | Master 2850aba5a801c8969362b1b5d31a975fca5a56a7. Review 76b77db6 Clean. FT-5 runtime verification constraints documented and guarded at f2a8d87c. Controls pending. |
| CARD-2031 | Land `3a33b568` | Master d0acab4475e35d087a8e0ae84147214c68816d68. Review df3e4f4d Clean. SHA-stamp restart guidance and compatible fixtures landed. Follow-up 6348b683 shipped. Windows C467 and controls pending. |
| CARD-2040 | Land `bc823630` | Master e5bd06f7a9aad39f99a428c8d5a11bb12fd31f47. Review 9b8c302a Clean. Deploy clearability and the receipt-less case shipped with 2041/2042 (c9445f96). Mutation pending. |
| CARD-2044 | Land `acbc3a5d` | Master adce1900111e85c0e437e2caf7c2f98b8c9a203f. Review 69da5408 Clean. Release root and copied supervisor loading fixed. Mutation pending. |
| CARD-2045 | Land `2e578038` · subject `5dd16507` | Master 50d47f9b6dc8f01ed688d5ac2619bc0781193f45. Review 3116882e Clean. Copied qualification supervisor dependency and path handling shipped via 5dd16507. Subsequent C# port 9cabf2f0 retained the workflow. |
| CARD-2047 | Land `e3e939aa` | Master 70c13dfe001c5df6c2108000584da6151ce42e43. Review 0a358a31 Clean. Desktop Grok failure handling shipped. Linux 171/171. Windows R-2 and PC-1–11 pending. Activation requires server restart. |
| CARD-2061 | Merge `18f28f95` · subject `8d589181` | Master bdca854ff5ecb92400f45c453b751211f6e192c4. Review b7a5925b Clean. Quarantine recovery landed via Merge of ac8bf731. December visibility follow-up shipped in 32d32c81. Activation belongs to 2541. Controls pending. |
| CARD-2064 | Land `cae8bb4f` | Master 06a2dcb7e4ddeccb4d41af28af6ef4b40da55a08. Review b6941f8f found no blockers in the stated scope. Stack checks honor the Postgres opt-out. Default requirement preserved. Inherited mirror test tracked separately. |
| CARD-2065 | Land `df888b77` | Master 518445cc43e0010a810c95de3cd38522aa54a66b. Review 4eb4ec09 found no blockers in the stated scope. Desktop commands now route to server2 Postgres via ed338d6b and 6bb8b0c4. Desktop live acceptance and controls pending. |
| CARD-2067 | Land `4051baa2` | Master 12d1a13338b8c9987882abde2a4fae6b55223cbf. Review 74192988 Clean. Linux custody identity port 0ab54f1c and recovery refusal witnesses landed. Retry residue went to 2083. |
| CARD-2074 | Land `055d076d` | Master 3a16983de58b40d8968d4628ea8748b46438b055. Review be54318a found no blockers in the stated scope. Native witness and retention advisories shipped, preserving pending release intents. Two further test advisories remain separate. |
| CARD-2083 | Land `99ffacae` | Master 4bbf49f19391148e39e70109d77562c7c6d79afa. Review b6b74d31 Clean. Lost-host residue retry shipped with Linux helper coverage. Server and runner activation separate. PC-1–3 pending. |
| CARD-2085 | Merge `0ce88962` · task `90695a4b` · subject `943b3cf8` | Master 127c221be44267fcedad2ea703b7f1b1c3fca32d. Review 060c2de6 Clean. Held-handle custody and watchdog repairs landed in Merge 0ce88962. Windows overlap row and controls pending. Timing sample collection separate. |
| CARD-2395 | Land `9f36cde4` | Master bdf56a110d1ac8cbc8129e596c5a4af98c7012e0. Review d30ec95a Clean. Null-UUID queue replay deduplication and its migration shipped. Server activation separate. Historical deletion remains an operator decision after backup. |
| CARD-2398 | Land `b6eb5014` | Master 1c15bd3f9021326e1d4cbc0c60a9b110366e5baa. Review 77f40e4c Clean. Both phone-home sockets gained a 60-second deadline with lease unchanged. 23 controls pending. Server and runner activation remains operator-held. |
| CARD-2639 | Land `c9798cb4` | Master d9d5b06290fefd27cf9d24193314f2bf4bd5dfd7. Review 86375ba7 Clean. Desktop low-space hold and alert recovery landed. All four findings cleared, 659 checks passed. Retirement continued on CARD-2672 (Done). Mutation PC-1–10 pending. |

## B · Incomplete and ready for the named stage (101)

Ranked by disk and outage exposure, then other reliability work, performance and feature value. Estimates are agent hours for that stage only. The starting ref is the source of the work or plan. Older task branches may be behind master. The recommendation concerns the named next step only. In particular, a Review on a published patch begins with recovering the prior verdict and scope under the existing round limit. Absence of a directly linked verdict is an evidence gap.

The next stages comprise 48 Investigate, 9 Debug, 3 Plan, 3 TestDesign, 14 Code and 24 Review. No item here starts with Mutation.

| Card | Rank | Stage | Starting ref | Effort | Goal and evidence |
| --- | ---: | --- | --- | ---: | --- |
| CARD-2126 | 1 | Investigate | `origin/master` | 2–3 h | Establish current exposure of the database volume, per-task evidence growth and reserve after the disk-full crash. Investigation 1fcc0995 found no Linux samples at the time. d261a5f0 and 45525060 cover clone registration and heartbeat stats. Review 08939552 left execution off. Coordinate with 2269. |
| CARD-2549 | 2 | Debug | `origin/feat/card-task-a6ef199b` at `6dc81c4f1a180b2c417a034ecb1c55e53b752e2f` | 1–2 h | Establish what prevents the reviewed release of terminal tasks’ leases from landing. Clean R3 10eb1929 covered e17f38ee at b01380e9. Helper 6dc81c4f conflicts on the live-lane digest, policy and impact index. f1af14a3 hit sign-in refusal. Owner 6d19132a. No fourth review. All 17 controls and activation pending. |
| CARD-2440 | 3 | Investigate | `origin/master` | 1–3 h | Trace the server2-temp cold-reset exception 0HNQMGG09D9ME:00000003. Revision 13 explicitly kept this open after 8aa1db50 cleared 32d32c81. CARD-2541 owns ScheduledExecute activation. |
| CARD-2269 | 4 | Plan | `origin/master` | 3–5 h | Scope safe evidence retention after the read-only census. 1a3ddc72 cleared 62a5e1ca only. Both sweeps default to dry run. Keep automatic execution outside this handoff and reuse 2126 measurements. |
| CARD-2144 | 5 | Plan | `origin/master` | 2–3 h | Define the remaining acceptance criteria for canceled resumes that can retain a workspace indefinitely. f272647e cleared 12f1fb2a for stop retries only. SessionReconciliationService.cs:199–225 keeps unacknowledged cancellations pending. |
| CARD-1931 | 6 | Code | `origin/feat/card-task-c554490d` at `b39cf6d0de425473c8b4ddfa2ad941b1d396784c` | 4–7 h | Resolve natural-exit custody acceptance. R2 45bfbc5f failed the exact native case after 20.98 seconds on b39cf6d0. Reconcile with later CARD-2067 before spending R3. |
| CARD-1954 | 7 | TestDesign | `origin/master` | 2–3 h | Refresh reviewed fixture plan af2b5a46 for Code. LandQueueRaceWorker.cs:48 still writes under acceptance. tests/checkpoint-retired-selections.json:164 retires planned selections. 82a03c61 covered the plan. |
| CARD-1981 | 8 | Investigate | `origin/master` | 1–2 h | Check remaining /tmp families and growth after 9fc9b664. 4334d7fa cleared only c487 release at 13ec68f4. The card still lists dotnet-sdk-empty and disabled sweeping. |
| CARD-1872 | 9 | Code | `origin/feat/card-task-adc3b7bb` at `eb49a27d83b4887abf719f38bfcaddec133d5b8a` | 3–5 h | Resolve the platformless Windows anchor acceptance returned by 74b2bdb1 on eb49a27d. No title match for the repair on master. Preserve the unfinished Final scope. |
| CARD-1850 | 10 | Code | `origin/master` | 5–8 h | Complete Windows process-tree custody S3b. ea79a8f2 cleared preparation 9a94a62d only and explicitly left native assignment and termination outstanding. |
| CARD-1726 | 11 | Debug | `origin/master` | 2–4 h | Isolate any unowned failure group after checking the running release repairs. Revision 55 records Dec 22 failures across three assemblies. November Review 8eb266f0 covered different work. |
| CARD-2140 | 12 | Review | `origin/master` | 2–4 h | Review desktop slot custody and replay at published fb82e717. f0875942 requested round 1. Recover any existing external verdict first. |
| CARD-1939 | 13 | Debug | `origin/master` | 1–2 h | Complete the invalidated receipt on the landed diagnostic change b07ec47b. 1aaeb843 found no product defect but requested CP-2–11 with the missing driver present. |
| CARD-1615 | 14 | Code | `origin/feat/card-task-c1db9627` at `739b64a44ed16c503cfc50173466a67a18ea3e56` | 4–6 h | Complete the deploy and land deadlock work under the revised six-row plan. Its CARD-1609 prerequisite is Done. The earlier rounds concerned the plan. |
| CARD-2646 | 15 | Code | `origin/feat/card-task-fa513fd5` at `a30f1ea7c721a2c9dc0b053a1ee024cb71e25c86` | 3–5 h | Prove and resolve the Windows LiveClaude strict-build collision under the existing S1 plan. Antiphon.Tests.csproj:128,162 still references and stages it. bb63d5f5 cleared a different selector repair. |
| CARD-1905 | 16 | Review | `origin/master` | 1–2 h | Recover the requested short R3 evidence for late-confirm notice clearance. 4e02b770 reported 619 passes. Master includes 15afa484. Establish the previous reviewed range before calling another round. |
| CARD-0655 | 17 | Review | `origin/master` | 1–2 h | Confirm unread-reservation closure at f3b5a62f after 97965d58 returned the work. d869b193 recorded a deployment, with no later bound clean verdict. |
| CARD-0278 | 18 | Review | `origin/master` | 1–2 h | Check the entire test-home and nonce contract against S1–S4. 765a962a and 933768ea reached master, but Debug 564c77b0 only recorded checkpoint work and no bound Review. |
| CARD-0511 | 19 | Investigate | `origin/master` | 1–2 h | Recheck capability desynchronization against current boot behavior. 79253363 cleared 63cab35e on f1139c44 in September but its reviewed fix is absent from master. Avoid a blind stale land. |
| CARD-1378 | 20 | Investigate | `origin/master` | 2–4 h | Determine whether 17203 ingress stalls still affect the current topology. f3b2d395 lacked failure-time queue evidence. No live config changes authorized. |
| CARD-2081 | 21 | Review | `origin/master` | 1 h | Verify native process cleanup in 771bc1a4. 449ab7d0 recorded native and guard receipts only. Check for an independent disposition before closure. |
| CARD-0707 | 22 | Investigate | `origin/master` | 1–2 h | Recheck whether unrelated blocked work still stalls a land. c9570fad timed recovery after cancellation at c0e0f416, leaving the cross-project writer condition unresolved. |
| CARD-1892 | 23 | Investigate | `origin/master` | 1–2 h | Confirm original retention-lock and ambiguous-startup acceptance after the late-confirm fix 15afa484. Latest clean 18072e35 at 6697dfc1 covers operator abandonment only. Coordinate with 1905. |
| CARD-2246 | 24 | Investigate | `origin/master` | 1–2 h | Verify remaining starvation and live sampling after CARD-0290 S1. 0ab61065 cleared ffbb2acc for latest-per-key reads alone. MonitorService:124–131 still caps candidates. |
| CARD-1591 | 25 | Investigate | `origin/master` | 2–3 h | Check current adopted-session notification delivery and backlog disposition. 2e0375f1 cleared S1 at e265c59f only. The card prohibits blind replay. |
| CARD-1893 | 26 | Investigate | `origin/master` | 1–2 h | Verify a new real server2 history window and task coverage after 625755ca. 039450e9 cleared S1 only, with binding and rollout still required for live acceptance. |
| CARD-1593 | 27 | Investigate | `origin/master` | 2–3 h | Check outstanding atomic grant and rollback cases. cbd4b6fc cleared S3 Round A including b6a87dde. The plan separates the reconciler decision and later consume sites. |
| CARD-0824 | 28 | Investigate | `origin/master` | 2–3 h | Reconcile F1–F4, subsequent slot changes and actual acceptance. 576c5e2e addressed 26427a41 at e1f2b065 with inherited CP-5 still red. |
| CARD-0121 | 29 | Investigate | `origin/master` | 1–2 h | Compare the current composer proof with d1693f6e before continuing Code. 147f83c7 requested retype protection, later 78534c40 changed the proof and no C0121 witnesses surfaced. |
| CARD-2051 | 30 | Review | `origin/master` | 1–2 h | Confirm quiet-test-host supervision at 59db3604. a589c78d verified the Linux cutoff and left Windows pending. No bound verdict. |
| CARD-2046 | 31 | Review | `origin/master` | 1–2 h | Confirm closure of 05dbe337 on the real Codex boot canary after replay 0f59f07a. Master has c4fef5aa and 7e77de23, and the inherited CP-5 exception requires explicit accounting. |
| CARD-0987 | 32 | Investigate | `origin/master` | 2–3 h | Determine remaining cleanup S3–S5 work beyond the S2 port 62adf992. 3fed84bf confirmed 54 passes. Preserve the per-host dry-run and activation hold. |
| CARD-1927 | 33 | Review | `origin/master` | 1 h | Verify the Claude empty-store fixture isolation at d7ad08b7. Debug 93f5087b requested the inherited-credential host witness and has no linked Review. |
| CARD-1614 | 34 | Investigate | `origin/master` | 2–3 h | Reconcile the ten native cases after 6f20dbbc and later custody work. 392649e9 gave slice B only Interim scope. Separate the 1931 natural-exit failure. |
| CARD-1908 | 35 | Investigate | `origin/master` | 1–2 h | Bind the genuine Full summary digest and count its entries per cf58c961. 14d77891 reproduced the traversal limit without resolving real-file coverage. |
| CARD-1616 | 36 | Investigate | `origin/master` | 1–2 h | Confirm the admission-timeout witness and native finalization cost. 744a7aeb reports 89 passes on rc only. Master has e6e4c687 but no later clear disposition of a379849c. |
| CARD-1920 | 37 | Code | `origin/master` | 2–4 h | Complete the clustered-switch SuppressJit case and real-session verification. 10145984 cleared the plan 0fd8fbae only. |
| CARD-1347 | 38 | Plan | `origin/master` | 1–2 h | Address the scheduled dry-run sweep requirement. e36a0edf demonstrated a one-time reduction from 828 to 218 MB, with no schedule verdict. |
| CARD-0500 | 39 | Debug | `origin/master` | 1–2 h | Repeat the desktop submit-confirm measurement requested by f439753d at 1961f0ab. The canary has moved to Antiphon.Agents.Codex.Tests. |
| CARD-1636 | 40 | Review | `origin/master` | 1–2 h | Establish final acceptance for non-custody identity rejection 4c1a3049. 4521968e recorded Interim only with Windows and Unit outstanding. |
| CARD-1732 | 41 | Code | `origin/master` | 3–5 h | Complete missing verification and remaining A-2/A-3/A-5/A-6/A-7 per card. 0539a7d2 found A-1/A-4 clear at Interim. Do not repeat the admission guard 315f8566. |
| CARD-1891 | 42 | Investigate | `origin/master` | 1–3 h | Verify empty imports, second TRX, production clock and full-universe timing. 1fede724 cleared counters at 21daf59e, plan D-7 explicitly leaves these checks. |
| CARD-1836 | 43 | Investigate | `origin/master` | 2–3 h | Reconcile later activation gates with S1–S6 at ef381ddf. bb48f316 cleared the combined branch, 19c11d61 published it and earlier S8b ports exist. No whole-epic activation verdict. |
| CARD-2344 | 44 | Review | `origin/master` | 0.5–1 h | Confirm review coverage for the PlacedBy schema replay repair. Merge 4a6dbf44 published 9926fff5, with no bound Review verdict. |
| CARD-1715 | 45 | Investigate | `origin/master` | 1–2 h | Verify items 1 and 3 against current diagnostics. d67a21b1 cleared post-reset labeling a77bae94 and explicitly left both open. 5e5930cc later supplied tests and docs. |
| CARD-1733 | 46 | Debug | `origin/master` | 1–2 h | Check current allocator matrix timeouts after 6799d85c. 34fb74ed measured six failures in seven cases at 300 seconds and explicitly withheld a green diagnosis. |
| CARD-1354 | 47 | Investigate | `origin/master` | 1–2 h | Check recurring nested moving-tip scratch refusals against the newer retirement guard d1f37ce1. c4058e50 recovered the rollout and left prevention open. |
| CARD-1823 | 48 | Investigate | `origin/master` | 1–2 h | Compare actual failed-first ordering and carry-forward with S2–S4. d3c686cb cleared S1 at 72fada66. SeedMerge.cs:274 now emits a cumulative report. |
| CARD-1368 | 49 | Investigate | `origin/master` | 1–2 h | Verify cleanup of runtime TestResults against the current tool. b874a8b3 was clean on the old repair, but 77f16afc names CARD-1336 and CP-8–13 were deferred. |
| CARD-1217 | 50 | Investigate | `origin/master` | 1–2 h | Establish remaining S2/S3 conditional-skip admission after 5d096d4b. 619682aa was Interim and f89d69d0 retained qualification. Windows CP-20 outstanding. |
| CARD-1608 | 51 | Review | `origin/master` | 1–2 h | Confirm the cross-platform witness and final verdict for strict Git decoding at 07305033. fbadfb4e requested portability work and 3ddc57d3 reported an rc batch. |
| CARD-0931 | 52 | Review | `origin/master` | 1 h | Confirm Final evidence for checkpoint OR-filter validation. f3492a34 adopted c2420e03 at fe84f79f with 82 earlier passes but no independent bound verdict. |
| CARD-1305 | 53 | Investigate | `origin/master` | 1–2 h | Reconcile D-2–D-6 with the modern lane profile. 674b4e96 cleared the fixture slice at 862f6852 but left the C540 red under 1359 and CP-5/7 unrerun. |
| CARD-1618 | 54 | Investigate | `origin/master` | 2–4 h | Reconcile the 35 Windows-skipped rows against current platform coverage. 11874f32 left port conflicts and native evidence despite 7ba9c862 recording aggregate timing. |
| CARD-1348 | 55 | TestDesign | `origin/feat/card-task-d4cf796f` at `813d06b7eac396164a72f1077c9b24ec26675c22` | 3–5 h | Verify which test-isolation S1–S4 and C1 obligations survive the tooling ports and complete the pending cross-platform design. The plan never progressed to a bound Code task. |
| CARD-1641 | 56 | Investigate | `origin/master` | 1–2 h | Reconcile remaining reap and retirement advisories against master. 0665f172 explicitly covered A-1/A-4 only at ba1c0580. |
| CARD-1866 | 57 | Investigate | `origin/master` | 1 h | Confirm the remaining A-2 binding-content integrity finding. 373fdb0c verified six checks for A-1/A-3 and explicitly excluded A-2. |
| CARD-1659 | 58 | Investigate | `origin/master` | 2–3 h | Identify any residual Linux fixture and sudo cases after 2d523e7e. The last linked verdict 88cb4849 concerns CARD-1661. Full 1659 acceptance remains unclear. |
| CARD-2079 | 59 | Review | `origin/master` | 1 h | Check same-directory staging and retained Windows evidence for 1cc664b3. bfd902b8 recorded the failed move and restoration, no bound clean verdict. |
| CARD-0356 | 60 | Code | `origin/master` | 1–2 h | Finish the overdue-test isolation in S2. Merge 4c4b1437 published the boot-title S1 at 9ef9f548. AgentTaskOverdueDeadlineTests.cs:576–611 still uses shared alias state. |
| CARD-1040 | 61 | Debug | `origin/master` | 1–2 h | Verify the deferred Fixture and jq limits after CARD-1066 (Done). cb100e90 deferred that case, with only S1 timing recorded at 90b78672. |
| CARD-1352 | 62 | Investigate | `origin/master` | 1–2 h | Recheck the pack-pin obligation against the current image wrapper. 448d04b9 handed off Code after 81cfb267. scripts/fixtures/c913-image-contract.sh:27 still names the old pack. |
| CARD-2015 | 63 | Review | `origin/master` | 1 h | Verify the AppHost and Windows environment selector coverage in d7c46ddb from 5c8e8229. Latest clean 8b13571f instead covers a post-land lock witness at 565d2239. |
| CARD-1699 | 64 | Investigate | `origin/master` | 1–2 h | Reconcile slot-test timing and legacy resend semantics against current master. 1a8785ed produced docs only, 37/37, represented by 5d095e8c. |
| CARD-1932 | 65 | Review | `origin/master` | 1 h | Check native transient-PID fixture evidence from bf619976. Master has cd9dd896, red 513ec2e5 and green d1728679 reported, no independent verdict found. |
| CARD-1929 | 66 | Review | `origin/master` | 1 h | Confirm custody cleanup repair 7488dc68 against its inherited C1614 failures. dadd4e40 reports the scoped red and green, no linked independent Review. |
| CARD-2001 | 67 | Review | `origin/master` | 1 h | Confirm the negative C488 witnesses at 40ec0a65 and 4da65a3c. da2ad302 returned Land without a bound Review and left PC-1–3 pending. |
| CARD-2049 | 68 | Review | `origin/master` | 1–2 h | Check replayed Astra migration and launch coverage at 3f018851. cc901359 requested Final Review of 6031efb9 with inherited graph refusal recorded. |
| CARD-1698 | 69 | Investigate | `origin/master` | 1–2 h | Compare test assemblies, land and nightly entry points to the floor checklist. 2f58c570 cleared only S1 at 28f2c530. The restart path was later ported at 59c6fbdc. |
| CARD-1882 | 70 | Investigate | `origin/master` | 1–2 h | Re-evaluate digest coverage after the C# selector port 6c43a477. c913e8aa cleared only the file-19 amendment 5c587191. Windows and M7 proof still unconfirmed. |
| CARD-2137 | 71 | TestDesign | `origin/feat/card-task-42a47968` at `cc7380ba93c0c6aa12db0641ddbbaeb84f78e66b` | 2–4 h | Quantify the three remaining allocation paths from the plan. 58da2ef6 covered host stats, no C2137AllocationTests found. Production profiling stays separate. |
| CARD-1570 | 72 | Review | `origin/master` | 1–2 h | Resolve remaining scope for S1 retained red outputs at 286eab52. d7614fb7 left Final verification outstanding. |
| CARD-2595 | 73 | Review | `origin/feat/card-task-48469d78` at `74e5d803d7b8cdb7cc61d121968acdcb0267462c` | 1–2 h | Review the unmerged worker and telemetry change at 74e5d803. Code reports 170 cases, an inherited Git failure and no Linux gain. Determine whether the performance claim holds. |
| CARD-2066 | 74 | Investigate | `origin/master` | 1–2 h | Compare automatic final-tree approval in plan 13bb4db6 with the established land refresh rule at orchestration-loop.md:721–722. 34eb04d1 handed off Code, but later batches already refresh records. |
| CARD-1246 | 75 | Debug | `origin/master` | 1–2 h | Recheck load-sensitive client failures after d154f726. Review 9f702ddb cleared the repair but e10fbce9 explicitly reported failures under stress despite 46/46 at idle. |
| CARD-2013 | 76 | Investigate | `origin/master` | 1–2 h | Recheck unchanged PtyHost rebuilds. e3531ec6 measured zero Csc calls but CP-7 stayed red. c7f53256 landed faf7ff1b for selector inventory only. |
| CARD-2593 | 77 | Debug | `origin/master` | 1–2 h | Measure matched full-class cost before crediting savings. ac3ac5c9 cleared 339acd24 with ten fewer Git starts and left elapsed time for Debug. |
| CARD-1915 | 78 | Investigate | `origin/master` | 2–3 h | Establish which S4–S8 session-state work remains beyond e3b56ca4. 882cae23 cleared S1–S3 only and prohibited activation. |
| CARD-1947 | 79 | Debug | `origin/master` | 1–2 h | Verify C519 startup headroom after shared broker f0ef8980. 23686c59 cleared only the 70-second rc baseline at 87aa6c2c, the second of two budgets. |
| CARD-2084 | 80 | Investigate | `origin/master` | 1–2 h | Establish the outstanding timing set and M5 disposition. 6d3f0b85 cleared placement custody at 11307539 but did not certify both 20-sample host sets. |
| CARD-1784 | 81 | Investigate | `origin/master` | 1–2 h | Reconcile early-warning activation with the C# port 653d135d. c270da97 cleared S1 at da4f168d, without proving the ongoing post-land run. |
| CARD-1598 | 82 | Review | `origin/master` | 1–2 h | Reconcile Interim 614831b6 with 6db185df and 4c38fd8e. Confirm the 600-journal cost and the unresolved ordinary scope before closure. |
| CARD-1884 | 83 | Investigate | `origin/master` | 1–2 h | Verify Linux CPU attribution under compiler load after 522cd98c. cf50eda6 cleared Windows scan 0c553111 only. No live Linux comparison in that verdict. |
| CARD-1545 | 84 | Investigate | `origin/master` | 2–3 h | Compare current scoped qualification with the remaining plan obligations. a7108dd6 cleared S2b at 6dbd129b only as Interim and subsequent cuts changed selection. |
| CARD-1638 | 85 | Investigate | `origin/master` | 2–3 h | Reconcile the planner refit, history and failed-first requirements against the landed budget chain e6be6ab3. f4cf239f was Interim only. |
| CARD-1820 | 86 | Investigate | `origin/master` | 2–3 h | Reconcile remaining selector ownership against the current index. 87a2e7ed identified 28 noop rows, six owner roots and 18 unresolved paths after the earlier reviewed slices. |
| CARD-1439 | 87 | Investigate | `origin/master` | 1–2 h | Recount the 14 limited test files that appeared not to spawn. b692ae99 changed the migration timeout at 0ce91e6a and did not settle that inventory. |
| CARD-2117 | 88 | Code | `origin/feat/card-task-00d173b1` at `37a861cd2e807cbb5b3510aa537a813521d5b9c9` | 5–8 h | Complete the observation-only scheduling slice under TestDesign 37a861cd (14 rows). The lock-skip prerequisite now appears in AgentTaskDispatcherStore.Queries.cs:132–135 and CapacityLockOrderTests.cs:53–85. CP-1 still needs its own witness. |
| CARD-1889 | 89 | Investigate | `origin/master` | 1–2 h | Compare remaining desktop, Postgres and slow-query attribution gaps with CARD-1893. 43193a26 approved the plan abafacfb, no full delivery verdict. |
| CARD-1639 | 90 | Investigate | `origin/master` | 1–2 h | Verify whether equal-tree receipt reuse remains outstanding. 48e15e43 cleared a2b75342 for lease documentation only. |
| CARD-2072 | 91 | Review | `origin/master` | 0.5–1 h | Verify the fake-clock guard at 5a6b4841. 536d46db reproduced the 23cdd650 shape and reported green, with no bound Review. |
| CARD-0290 | 92 | Code | `origin/master` | 4–8 h | Complete usage rollups and Routing visibility. 159c7064 verified S1 with 378 passes at 6d629de7. Plan lines 28–32 specify S2/S3. |
| CARD-2026 | 93 | Review | `origin/master` | 0.5 h | Confirm FT-5 checkpoint counts at 7356da7d against guard run 20261126-050817-a421 from 49516f30. No bound Review. |
| CARD-2055 | 94 | Review | `origin/master` | 0.25 h | Confirm the comment-only golden correction 6ae1b0fe. a2ff679e published it with build evidence but no bound Review. |
| CARD-0311 | 95 | Investigate | `origin/master` | 1–2 h | Inventory S2–S6 diagnostics against 9738647e. 48941c9d verified S1/S7 at ea11303b with one unrelated guard failure. |
| CARD-1695 | 96 | Code | `origin/master` | 4–8 h | Complete server-side AlwaysOn startup and standing acceptance S2–S4. 7b8380b7 found only runner cwd admission 06031970 live. Keep activation separate. |
| CARD-0318 | 97 | Code | `origin/master` | 4–8 h | Complete the revised status and ETA exchange. Merge 20c8f81f landed Attention S1 at 4b3826bd. Plan lines 37–38 still call for S2/S3. |
| CARD-0507 | 98 | Code | `origin/master` | 3–5 h | Complete the separate custom-tool S2 bundle and settlement evidence. f19f5188 cleared only S1 at 88540bab. S3 remains held. |
| CARD-1800 | 99 | Code | `origin/feat/card-task-121cbdd3` at `7a5ede06e2b827994af6136fe7de4b8a24ca618e` | 3–5 h | Start the documented Telegram large-file contract slice. No matching S1 publication found. CARD-1799 is relevant only to wording. |
| CARD-0317 | 100 | Investigate | `origin/master` | 2–4 h | Gather cache-lifetime and cost evidence for S2. 58f4b679 landed Grok accounting 6b98aed6 and 79972f6c deferred remaining checkpoints. |
| CARD-0599 | 101 | Investigate | `origin/master` | 2–4 h | Reconcile remaining release workflow and publication requirements with current releases. d44699fc confirmed B1 ed326d92, and the card supersedes its separate-board decision. |

## C · Held or awaiting decision (59) and D · Superseded (18)

C includes every identified GitHub issue reference even where a slice landed. None of CARD-2649 through CARD-2671 was in this column. D records work overtaken by another change, an existing owner or a completed historical investigation. No moves are implied.

| Card | Bucket | Evidence and required decision or superseding work |
| --- | --- | --- |
| CARD-0038 | C | Operator explicitly retained the epic until each split is Done or dispositioned. 37f474bc made the split. CARD-1221 is Done, but 1224 and cutover evidence must be reconciled. |
| CARD-0416 | C | Revision 3 explicitly deferred the live two-compaction Grok proof. 31ea7c27 needs an isolated Windows host only when released. |
| CARD-0552 | C | Master 0d7765c1 is a plan. e67555ad left test-only work without Review. Decide whether automatic companion creation remains wanted under today’s manual CARD-0478 policy. |
| CARD-0972 | C | This card is itself Windows half-reset and SourceLanding debt. 8423cb1a recovered qualification locks only. Obtain the native result and verification disposition for 0954/0955. |
| CARD-1010 | C | fd423b29 requires the 0980 → 1030 → 0983 chain and native predecessor proof. 1030 remains InProgress, 0983 is Done. Hold the maintenance opt-ins. |
| CARD-1023 | C | 63057c79 requires an operator decision on observation-first scope and the Sol seed before TestDesign. Refresh the stale version assumptions with the owner. |
| CARD-1068 | C | Plan 57c0d543 landed 8ba516cd. Decide the image qualification/import prerequisite and separate cleanup authority before the fixture gate. |
| CARD-1109 | C | eb1fe340 and f772e6a5 require an attestation decision and a week of post-1082 measurement. 39cfde8d still calls out the unfetched residual. |
| CARD-1148 | C | 45a8ab48 landed plan 71838f79. Resolve registration-identity persistence against the no-migration constraint before Code. |
| CARD-1281 | C | 36edd914 confirmed prior D-7–D-12 work on master but explicitly left release-train policy to the operator. Obtain current policy disposition given newer release rules. |
| CARD-1401 | C | c28bc03a and 2f544fb3 require four operator receipt sets. Writer, monitoring and 24-hour proof remain tied to 1744 P-2. |
| CARD-1406 | C | Postgres layout 317aa9e6 is present. ff5ff6a5 explicitly lacks a clean-source receipt. Reconcile scratch-restore drill evidence with the operator before releasing the 1744 dependency. |
| CARD-1470 | C | 18bc8a19 records fallback memory policy. e7c70293 requested Final Unit coverage or explicit acceptance of Interim. Operator also owns activation. |
| CARD-1477 | C | 09570633 delivered investigation 462379b0. Updater ownership and the conflicting local edit are in ClaudeBot. Its owner must decide there. |
| CARD-1548 | C | 679be8d0 recorded adoption under an operator waiver at fa20f1bd. Confirm native qualification and rc disposition under that waiver. |
| CARD-1581 | C | 74191620 refused approval at the extra-round cap. Operator must decide how to handle B-6 retry reset, B-7 and missing proof with owner edc7b76c. |
| CARD-1594 | C | aca30c35 carries the retire-temp name fix. 1e0bce38 explicitly left Interim acceptance to the operator. Obtain Final evidence or disposition. |
| CARD-1596 | C | fe73cfd2 contains the symlink repair. c28cf67e was R3 Interim, whole Unit, Windows and Mutation pending. Resolve historical acceptance without a fourth review. |
| CARD-1623 | C | 19a14614 found desktop verification dormant with server2 merges. Decide whether the proposed desktop contention work is still required alongside 1625. |
| CARD-1625 | C | f7703a17 requires an operator choice on land verifier build policy. Check current Windows measurements before selecting the option. |
| CARD-1653 | C | S2 d1bbbfdb landed with Interim 2c8d00db. 7dfff223 reported 53/53 Linux controls under waiver. Resolve PC-80 masking and Windows 64/76/79/81 with the owner. |
| CARD-1658 | C | b46f1f3f carries per-batch retention. 39a11efd was Interim and the card explicitly holds acceptance for an operator decision. |
| CARD-1662 | C | Sweep b842c9bf on the 49a09ac9 era reported 41/50 kills without formal landing proof. Decide survivor disposition and the missing Final scope before closure. |
| CARD-1669 | C | e72c27bd and Review e418768c cover Linux group repairs. 2deb2419 reports 41/54 killed under waiver. Resolve reachable and masked cases with the verification owner. |
| CARD-1703 | C | 41839950 carries the heartbeat tie witness. 7eb005f3 explicitly waived separate review. Obtain Windows timing and confirmation evidence or waiver disposition. |
| CARD-1704 | C | a695169d left Track L and GitBackend ownership to the operator. Later fceeab72 already shares a repository within a read. Reconcile that scope before reopening. |
| CARD-1708 | C | Salvage reached 7ad1ee9a, but 382b8506 returned an Interim red CP-3 and disallowed a fourth behavioral Review. Obtain S4a acceptance from the existing integration owner. |
| CARD-1717 | C | R3 1999cb95 exhausted on unregister and branch handling. 02b4b74e is witness evidence only. Require operator disposition before S4a execution. |
| CARD-1718 | C | b055e88c reported R3 behavior clean but source-clean false. 6b05eda7 records the nested-secret repair. Resolve the deferred scope with the S4a owner. |
| CARD-1737 | C | R3 1e6caa41 left a decision. a501d1a4 reports publication including d56310d0 but retains qualification. Obtain S4a operator disposition without R4. |
| CARD-1744 | C | Cutover remains dependent on 1406 in the board relationships. 68a67a5e proved a runner canary only. Reconcile d8a65be7 and the 1401 operator receipts before declaring production cutover. |
| CARD-1752 | C | a816c556 cleared S1 at c59ec923 and prohibited enablement. Verify the matching cluster and single bridge member. Relationships still show Review and InProgress blockers. |
| CARD-1778 | C | de3c5999 and 304984ac cover runner preparation only. Obtain the CARD-1744 window and evidence of actual standing-agent and specialist migration. |
| CARD-1833 | C | Operator-owned decision queue, refreshed only on request. fc6c9ec7 cleared a separate slash-palette change bfbcadc2, which does not settle the queue. |
| CARD-1875 | C | Matcher fixes 704d271e and a4a03d25 passed c95de2ba. Card explicitly requires activation on both runners and server. Obtain those receipts, Windows fixture and PC-1 disposition. |
| CARD-1906 | C | baba7a4e cleared default-off compiler policy at f767cb90. The operator still owns host concurrency, load budgeting and extra capacity decisions. |
| CARD-1912 | C | 843d81c4 explicitly requires the shared 60-second Windows JIT trace on a build including 3cdd5a4c. Both historic reviews stayed Interim. Resolve jointly with 1913. |
| CARD-1950 | C | 9c6efe95 measured 2.2× cold cost. 438b8810 cleared 538c33f2 with policy off and explicitly deferred 1950 until a post-rollout trial. Obtain that result and the operator’s decision. |
| CARD-2043 | C | Retirement guard at 0010001a cleared 4f502d44. af28e771 still requires the operator’s desktop absence and container census before the ordered Close and dry run. |
| CARD-2050 | C | 250452ca explicitly parked edeb9dd4 at the round limit for B-4/B-6. Owner should assess against the later CARD-2054 seal repair 62b73261 before resuming. |
| CARD-2052 | C | Original cleanup speedup is parked after four rounds. 0796aa89 and 766242de concern hygiene only. Keep separate from 2062. |
| CARD-2053 | C | Production LandingGit drain remains parked at the round limit. bb3346e1 and cbab2558 cover test-side containment only. Obtain operator disposition on the original blockers. |
| CARD-2054 | C | 8b2639b7 escalated a third-round limiter regression after B-4/B-6 closed. 70562bdf landed 62b73261. a7833cf9 clears separate b3d3001f at f4ab1ef7. Obtain the adoption disposition and Windows group 113 evidence. |
| CARD-2062 | C | TestDesign aa089566 landed 1ef90248 after demonstrating same-UID writes. Resolve the historical hold against CARD-2590 ownership rules and newer dc24732c before reviving the retired speedup. |
| CARD-2082 | C | Guard repair 48b143f8 requested disposition of inherited GitInProcess after 5f8c163d. Merge 9b72b2b0 published 2db6c287. Recover the operator acceptance under the three-round limit. |
| CARD-2109 | C | GitHub #62. Workflow validation changes reached 72b3e38a. a86c5461 settled. Issue owner retains acceptance. |
| CARD-2118 | C | Merge 7a623bd6 published 113937d1 and 573aca19. Require the release pick and effective server, Hangfire and messaging settings before lifting the temporary database override. |
| CARD-2164 | C | GitHub #81. 55b82e17 confirmed four points at 6fe47b94 and sent point 4 to CARD-2424. |
| CARD-2184 | C | GitHub #93. Plan 8ec0f080 landed aea827cd and proxy implementation 13d9afaf followed. Issue owner to confirm acceptance. |
| CARD-2186 | C | GitHub #98. a281ffab found duplicate paid dispatch on replay. Owner must release admission planning. |
| CARD-2187 | C | GitHub #97. S1 landed 3357c358, S2 got Clean 1e169798 and matching db5f4fc2. Issue owner reconciles remaining scope. |
| CARD-2225 | C | GitHub #103. 0e7ec98d cleared S1 owner fallback at fa527c2a. Leave further extension types to the issue owner. |
| CARD-2293 | C | Plan 0e4832d3 landed e0348013. Card explicitly holds Herdr custody work until rc20 diagnostics establish causality. Obtain that verdict before TestDesign. |
| CARD-2373 | C | GitHub #210. 0329ab4c confirmed slice A at d66fe4bb. Worth assessment is still CARD-2415. |
| CARD-2473 | C | Revision names 7afc1b30 and explicitly requires human prompt review of v6 at 679c7fdf. No master publication found. |
| CARD-2481 | C | GitHub #275. Review 0442377a returned D1–D4 to Code. Keep the prefetch change with the issue owner. |
| CARD-2489 | C | Mentions GitHub #262. 6f74b92c cleared D-1 at f4d7b6f4. Leave linked-thread scope and issue disposition with owner. |
| CARD-2641 | C | Round 3 exhausted per 330ba159. Repair 3202482a passed Linux 206/206. Operator must resolve Clean adoption for owner 5cf4a979 and D-5 Windows proof. |
| CARD-2673 | C | Schedule #256 links to CARD-2620 (GitHub 256). d4b2a8dc landed fe40bc3a, Review 6af99a2e clean. Issue owner must confirm Windows and two successful schedule fires. |
| CARD-0512 | D | Historical investigation completed per r4 and docs/investigations/2026-10-08-review-column-triage.md:261. No active defect scope remains on this record. No timeout repair inferred. |
| CARD-0692 | D | 0c270f73 landed the old branch audit at c0e0f416. Reusable slots, retirement and evidence cleanup now have separate owners under 0824, 1894 and 0478. Avoid a second cleanup pipeline. |
| CARD-0856 | D | 242906fa targeted an October rc pick of CARD-1420. Schema work reached master including 78c39d4c, and the release line and monolithic timing baseline have since been replaced. |
| CARD-1039 | D | The October activation brief predates the current Windmill nightly and watchdog (docs/nightly-watchdog.md:13–15). CARD-1726 r55 records Dec 22 failures. Do not register a second job. |
| CARD-1287 | D | 20826ceb published 59ed791f on master plus the rc port. The old whole-Unit requirement was replaced by scoped lanes under CARD-1281 and current release rules. |
| CARD-1327 | D | dc24732c replaced per-entry native Git reads with stamped index lookups, superseding e6123466’s old preflight diagnosis. |
| CARD-1573 | D | be434b98 and b71e6e3b cover the 1 GiB output fingerprint. c5985c83 observed the 69,351,424-byte DLL digest. 03e8946e supersedes the whole-Unit gate. |
| CARD-1589 | D | c634b0a5’s offline-temp handling reached de762e8f. efaa1cf8, 091ed59c, 84e9bf0c and 8344227b recorded passing canaries. The original gate failure is obsolete. |
| CARD-1599 | D | 445477ba’s six-second mitigation 1c49dcb7 was superseded by CARD-1601 supervision 0c010abf and the restored three-second window cc6a727b. |
| CARD-1629 | D | 3deae49f cleared native-output step 1 at 4518ce64. Step 2 belongs to explicitly held CARD-2151. Do not open duplicate reuse work here. |
| CARD-1750 | D | The initial activation request from 41c0a548 predates live slots. bdca854f and 32d32c81 now cover quarantine and reset recovery for that pool. No fresh enablement implied. |
| CARD-1877 | D | 4a404450’s delegate and generic reflection omissions were subsequently covered by CARD-1883 at 040d8a2b and 38c64361 following 743f12fd. |
| CARD-1911 | D | 5eac8f0a split the diagnosis across 1912, 1913 and 1914. 3cdd5a4c addressed both EF causes. The shared trace is already tracked by 1912. |
| CARD-1934 | D | 6c28fa5c and df901291 record aligned broker startup and phases per 5786ffb9. The subsequent headroom work is CARD-1947. |
| CARD-1985 | D | 039450e9 reviewed the S1 retirement with CARD-1893. e839cf8e and 625755ca supersede the S0 HistoryEnabled line and its temporary witness 84ff126e. |
| CARD-2014 | D | be11c5c3 put type-cache children in owned scratch. Debug 8a6a1b24 verified the exact class on e56d8255 with one pass and no failures. |
| CARD-2420 | D | Review 07e26040 rejected path-based exemptions. CARD-2505 replaced the entire name guard with nested-repository custody at 8c4f24fe and 6c6651aa. |
| CARD-2591 | D | 51a8c268 produced the checklist inventory. CARD-2592 delivered R11 at b3d00e0b and the concrete land and worker work has CARD-2593 and CARD-2595. |
