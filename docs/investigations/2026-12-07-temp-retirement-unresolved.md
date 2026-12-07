# Server2 temp retirement blocked by a November 23 journal

The December 7 apply completed. Gate 1 still refuses because operation `c1008183e33f3990342b1af67961299c8c7b3` from November 23 is `PartialRefused` without a closure. Use audited Close on that operation. All four temp-private volumes already have typed Docker absence, and the all-state temp container query returned no IDs.

## Evidence

At 11:56Z on December 7, the production `TempRetirementRead` clear packet, reconstructed from rc23 commit `45a97f99ef4438523e20cafa1e1e716235cf133a` and sent to `mc@server2`, exited 0 with this exact stdout.

```json
{"error":"TempRetirementUnresolved"}
```

The packet returns only `error` on refusal. The host predicate supplies the reason without a state suffix, and `CheckTempRetirementCensus` forwards it. On success the packet emits `{"volumes":[],"journals":[]}` after validating the actual host records. Separate read-only queries confirmed that `antiphon-runner-temp_work`, `antiphon-runner-temp_runner-tmp`, `antiphon-runner-temp_dind-data` and `antiphon-runner-temp_runner-state` each returned `null`. The standing runner container was running, with ID `bf7f80348d1b6721771e2cd226ce3d811ef2c8639f892d7ca625d21b69beb23c` and start time `2026-11-22T14:02:20.366277379Z`. [Desktop packet](../../scripts/lib/Antiphon.Nightly/Server2RollingPs.cs#L403) · [Wrapper refusal](../../scripts/lib/Antiphon.Nightly/Server2RollingDeploy.cs#L1131) · [Host predicate](../../scripts/c590-remote.sh#L10062)

- `c1008183e33f3990342b1af67961299c8c7b3` consumed its preview on November 23 and durably recorded removal of `runner-state`, `dind-data` and `runner-tmp`. It recorded no removal intent for `work`, whose original fingerprint was present. Desktop run `c727c8e792bf8940` exited 2 and recorded `RecycleGitAuditUnknown audit check=host-ls-remote status=2 repo=repos/antiphon` in an exchange result. The protected lifecycle is `Apply`, `active=false`, `complete=true`, with all 11 children joined and the owner PID/start-tick pair gone. The receipt owner is `null`. Both `closure.json` and `close-pending.json` are absent.
- Later November 23 operation `c10089b7b3d6080b648f5a1ff5047d6539705` removed `work` with the identical volume fingerprint and finished `Completed` (desktop run `c727bb772b0ec749`). Resume of the earlier operation cannot reconcile an originally present volume now absent without that operation's own intent. Audited Close can record `unattributed-absence` for `work` and `removed-observed` for the three targets with durable intents. The earlier receipt passed canonical and schema validation. Its original Preview and daemon bindings validated, and two read-only runs of the Close container/reference census matched. [Resume and Close checks](../../scripts/c1008-retirement.sh#L895) · [Close host transition](../../scripts/c1008-retirement.sh#L1271)
- December 7 preview `c727d5e4899cb753` yielded `c100887b5af5d1c114e26b0e29b9f4e508e3d`. Apply `c727539316445c8d` supplied that exact ID and the bound digest about six minutes later, and the host persisted `Completed`, with four `alreadyAbsent` effects and zero removal intents. A preview chooses a new ID each time. The subsequent `c7273fa0a69f6ab7` preview created `c10088b73f728774640e9b3baf1255c87653c`, `Ready` with zero effects and intents, which passes the clear check. IDs are `c1008` followed by 32 lowercase hexadecimal GUID characters, totaling 37 characters. A normal apply binds one receipt and leaves earlier operations independently accountable. [Operation selection and proof binding](../../scripts/lib/Antiphon.Nightly/Server2RollingDeploy.cs#L1417)

## Recovery from the canonical desktop checkout

1. Open PowerShell 7 and pin the older receipt. The expected hash is shown in the Close command. Stop on a different hash or failed read and refresh the read-only evidence.

   ```powershell
   Set-Location -LiteralPath 'C:\src\Antiphon'
   ssh -o BatchMode=yes -o ConnectTimeout=15 mc@server2 'sha256sum -- /home/mc/antiphon-server2/retirement/c1008183e33f3990342b1af67961299c8c7b3/receipt.json'
   ```

2. Have the operator use the standard desktop operator credential. A commissioned delegate also passes `--authority-file` with the operator-issued schema-1 grant for this exact operation. Write a local reason file and run Close. It requires no apply enablement token or `--retirement-proof`. Expect exit 0 and `TempRetirementClosed operation=c1008183e33f3990342b1af67961299c8c7b3 idempotent=false` on first success (`true` on an exact replay). On any refusal, preserve the output and stop before gate 1. `Authority` requires the operator credential and, for a delegate, the grant. `JournalUnknown`, `ChildrenUnknown`, `Daemon`, `DigestMismatch`, `OwnerActive`, `TempVolumesRetained`, `CensusUnknown` or `CensusDrift` require the reported precondition to be re-established before continuing. The observed journal is valid and no manual host-file repair is indicated. [Close authority and gate](../docker-stack.md#volume-recycling-and-disk-reclaim-card-1008)

   ```powershell
   $reasonFile = [IO.Path]::GetTempFileName()
   Set-Content -LiteralPath $reasonFile -Encoding utf8 -Value 'Reconcile November 23 partial temp retirement. The later operation c10089b7b3d6080b648f5a1ff5047d6539705 removed the matching work volume. The December 7 census proved all four targets absent.'
   .\scripts\antiphon.cmd retire-runner-volumes --close --operation-id c1008183e33f3990342b1af67961299c8c7b3 --expected-journal-digest 78f3dad812fc57416012af0f62df4ccac1af49bdec0d0690b88ef068b4a96439 --reason-file $reasonFile
   ```

3. Rerun the read-only packet below and require `{"volumes":[],"journals":[]}`. Check `scripts\antiphon.cmd runner-drain status --runner-id server2` for an accepting, undrained standing runner and `scripts\antiphon.cmd runner-drain status --runner-id server2-temp` for a retired, offline temp. Compare the standing container identity and start time before and after Close. Close takes the rollout/cache locks and writes a closure appendix while preserving the original receipt. It makes no Docker, routing, worktree or Git changes. Keep dispatching to standing `server2` while temp is absent. [Continuous dispatch](../docker-stack.md#continuous-dispatch-during-the-rollout)

4. Resume the separate rollout at gate 1 after the rc23 runbook's broker window and probe pass. The command is `.\scripts\antiphon.cmd deploy-server2 --rolling --sha 45a97f99ef4438523e20cafa1e1e716235cf133a --phase deploy-temp`. Expect exit 0, `Rolling deploy complete: <evidence path>`, unchanged standing container ID/start time and temp accepting at the pinned SHA. This phase creates temp containers and volumes, prepares the deployment checkout and uses shared caches and the broker through the normal gates. It does not recycle non-temp volumes or restart the standing runner. Keep dispatch on standing until temp passes smoke and the sanctioned Plan canary. Stop on any refusal or standing identity change before draining old. [Gate 1 and smoke](../docker-stack.md#staged-server2-rolling-rollout-card-0934)

At the end of the new rollout, gate 9 still requires a fresh `--phase retire-temp --dry-run` after `drain-temp` succeeds. Expect `C1609_RETIREMENT state=Ready operation=<id>` from a complete preview. Within 900 seconds set `ANTIPHON_VOLUME_RETIREMENT_APPLY=enabled-<id>` for the command with `--phase retire-temp --retirement-proof <id>` and clear the enablement afterward. Expect exit 0 and validate the journal and typed absence independently. `RecycleUnpublishedWork`, `RecycleWorktreeDirty` and `RecycleGitAuditUnknown reason=registry-missing` are immediate stops. Only the operator writes `/home/mc/antiphon-server2/retirement-origins.json`. Other retire-temp refusals get one fresh preview/apply before Debug escalation. [Gate 9](../docker-stack.md#staged-server2-rolling-rollout-card-0934) · [Autonomy rules](../orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout)

## Read-only census replay

Run from the canonical rc23 checkout. This extracts the production clear packet and streams it over SSH with UTF-8 and LF, matching the CLI transport. It produces no host receipt.

```powershell
$source = [IO.File]::ReadAllText((Join-Path $PWD 'scripts/lib/Antiphon.Nightly/Server2RollingPs.cs'))
$remote = [IO.File]::ReadAllText((Join-Path $PWD 'scripts/c590-remote.sh'))
$coordinator = [IO.File]::ReadAllText((Join-Path $PWD 'scripts/c1008-retirement.sh'))
$lf = [string][char]10
$crlf = [string][char]13 + $lf
$functions = foreach ($name in 'c1008_volume','c1609_temp_retirement_clearable') {
    $match = [regex]::Match($remote, "(?ms)^$name\(\) \{\n.*?^\}")
    if (!$match.Success) { throw "Missing $name" }
    $match.Value
}
$utf8 = [Text.UTF8Encoding]::new($false)
$encoded = [Convert]::ToBase64String($utf8.GetBytes($coordinator + $lf + ($functions -join $lf)))
$match = [regex]::Match($source, '(?s)private const string ReadPacketBody = @"(.*?)";\r?\n    \}\r?\n\}')
if (!$match.Success) { throw 'Missing ReadPacketBody' }
$body = $match.Groups[1].Value.Replace('""','"').Replace($crlf,$lf).Replace('__OP__','').Replace('__MODE__','clear').Replace('__PACKET__',$encoded)
$packet = @("timeout --kill-after=2s 25s bash <<'C1609_READ_PACKET_EOF'",$body,'C1609_READ_PACKET_EOF','') -join $lf
$start = [Diagnostics.ProcessStartInfo]::new('ssh')
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
$start.StandardInputEncoding = $utf8
foreach ($argument in '-o','BatchMode=yes','-o','ConnectTimeout=15','mc@server2','bash','-s') { $start.ArgumentList.Add($argument) }
$ssh = [Diagnostics.Process]::Start($start)
$ssh.StandardInput.Write($packet)
$ssh.StandardInput.Close()
if (!$ssh.WaitForExit(30000)) { $ssh.Kill($true); $ssh.WaitForExit(); throw 'SSH timed out' }
if ($ssh.ExitCode -ne 0) { throw "Census SSH exited $($ssh.ExitCode)" }
```

## Host journal inventory

The supplemental read at `2026-12-07T11:57:49Z` found 39 operation directories under `/home/mc/antiphon-server2/retirement/<operation>/`, with 17 protected schema-2 `receipt.json` files and 22 exempt lifecycle-only records. The paths for the two mtime columns are `receipt.json` and `lifecycle.json` under each operation directory. All mtimes are UTC. `Closed=true` means the separate `closure.json` validated. No operation had `close-pending.json`, a live lifecycle owner or unjoined children. All lifecycle records had `complete=true` and `active=false`. The exempt records also had `readyPublished=false`.

`R` means `removed`, `A` means `alreadyAbsent`. Intent entries are `remove` with the recorded result. Names `state`, `dind`, `tmp` and `work` denote `antiphon-runner-temp_runner-state`, `antiphon-runner-temp_dind-data`, `antiphon-runner-temp_runner-tmp` and `antiphon-runner-temp_work`. A dash marks an absent receipt field or an empty ledger. Lifecycle owner is the recorded PID/start ticks, distinct from the receipt owner.

| Operation | Receipt mtime | State | Receipt owner | Effects | Intents | Closed | Lifecycle mtime | Lifecycle owner |
|---|---|---|---|---|---|---|---|---|
| `c100802184bb93f1645f4bc3b6a3b9785a09d` | — | — | — | — | — | false | 2026-11-13T10:42:39.908422457Z | 30766/2028809442 |
| `c10080d9aee9b7a1c45bda8fa0dde479568ff` | — | — | — | — | — | false | 2026-11-04T01:23:10.734917580Z | 14304/1947666996 |
| `c100811abfece53d749ac9c5924ed55ec98f5` | — | — | — | — | — | false | 2026-11-16T15:18:20.706876977Z | 5584/2056351997 |
| `c1008183e33f3990342b1af67961299c8c7b3` | 2026-11-23T14:06:47.847256799Z | PartialRefused | null | state R, dind R, tmp R | state R, dind R, tmp R | false | 2026-11-23T14:06:49.051303098Z | 12737/2116303167 |
| `c100827c70eddf11d47bea40d7afc294964ea` | 2026-11-07T01:07:39.632596929Z | Completed | null | state R, dind R, tmp R, work R | state R, dind R, tmp R, work R | false | 2026-11-07T01:07:41.212658933Z | 29752/1973452611 |
| `c100833f5a03ff1dc43ea8d2f7ebb7e1b2be7` | — | — | — | — | — | false | 2026-11-03T23:51:51.527728771Z | 30138/1947137807 |
| `c10083dae2830fba5467a9aebb69c9a0bcace` | — | — | — | — | — | false | 2026-11-04T04:49:14.827612954Z | 30016/1948773880 |
| `c1008534cbbaa3a594c069bef51662d3b8a8a` | — | — | — | — | — | false | 2026-11-13T18:16:27.395711572Z | 13719/2031483440 |
| `c10085a6c40ad1f8e49b5b449403634b3f63f` | — | — | — | — | — | false | 2026-11-18T06:46:30.281403348Z | 28052/2070534439 |
| `c10085b602b7fbbd14b9a80dc1e53330243cd` | 2026-11-18T12:23:28.482864839Z | Completed | null | state A, dind A, tmp A, work R | work R | false | 2026-11-18T12:23:30.506943044Z | 31872/2072551537 |
| `c10085de57e3f6d4648b6a31cb935f9ebb1aa` | 2026-11-12T14:04:02.110908087Z | Completed | null | state R, dind R, tmp R, work R | state R, dind R, tmp R, work R | false | 2026-11-12T14:04:03.774972416Z | 17727/2021326648 |
| `c10086099753987d446a5b31d7cc562545aa6` | — | — | — | — | — | false | 2026-11-13T10:40:34.059548002Z | 4941/2028797597 |
| `c100861e99ef7cab640fa9a498798c3135fb2` | — | — | — | — | — | false | 2026-11-03T23:55:22.572047932Z | 7612/1947160761 |
| `c10086ada906f08e74f2795fcb20e44739103` | 2026-11-04T07:13:23.064322565Z | Completed | null | state R, dind R, tmp R, work R | state R, dind R, tmp R, work R | false | 2026-11-04T07:13:27.508495130Z | 23228/1949604177 |
| `c10086c620d156d404d34af22b56aa4fbe8bd` | 2026-11-13T19:36:01.625938642Z | Completed | null | state R, dind R, tmp R, work R | state R, dind R, tmp R, work R | false | 2026-11-13T19:36:03.670018394Z | 8309/2031922725 |
| `c10086e8e92b479e445829af9560548e09124` | — | — | — | — | — | false | 2026-11-03T19:59:42.891619263Z | 27003/1945743531 |
| `c100871b94454a62f4cbfb51c5ad40c91bbf8` | — | — | — | — | — | false | 2026-11-18T05:16:48.783872216Z | 20607/2070027331 |
| `c100871bc894857c24fb9a7031a723123f1eb` | 2026-11-22T08:09:43.323726428Z | PartialRefused | null | state R, dind R | state R, dind R | true | 2026-11-22T08:09:44.699779278Z | 2909/2105542613 |
| `c10087a20669a75ff4e35bb65eae1660d5a23` | 2026-11-21T04:16:17.103497480Z | Ready | null | — | — | false | 2026-11-21T04:21:35.811819865Z | 27489/2095619046 |
| `c10088385c6bd7f0147d68be72479706fb1f7` | 2026-11-18T05:00:52.574757849Z | Ready | null | — | — | false | 2026-11-18T05:10:01.824074858Z | 1081/2069968345 |
| `c100883c05ad597cf43ad86bc0e595b81c2e0` | — | — | — | — | — | false | 2026-11-13T18:53:48.827048910Z | 19734/2031693486 |
| `c100884ecc9a17ca049e4862f423ba2433321` | 2026-11-16T00:10:43.712794402Z | Ready | null | — | — | false | 2026-11-16T00:10:44.732831607Z | 22460/2050905193 |
| `c100884f1e02a03b541118d329379ce16e480` | 2026-11-18T06:13:12.375367373Z | PartialRefused | null | state R, dind R, tmp R | state R, dind R, tmp R | true | 2026-11-18T06:13:13.659417344Z | 32268/2070345873 |
| `c100887b5af5d1c114e26b0e29b9f4e508e3d` | 2026-12-07T11:48:22.287108383Z | Completed | null | state A, dind A, tmp A, work A | — | false | 2026-12-07T11:48:23.211143107Z | 17775/2236535039 |
| `c100887d8977ced91429d887f033a1b4136b7` | — | — | — | — | — | false | 2026-11-22T15:31:51.097730507Z | 25593/2108289633 |
| `c1008889fa09871c542c5aa3ec33a2753f7b7` | — | — | — | — | — | false | 2026-11-04T04:21:24.786422634Z | 31841/1948598308 |
| `c10088b73f728774640e9b3baf1255c87653c` | 2026-12-07T11:52:46.369099010Z | Ready | null | — | — | false | 2026-12-07T11:52:46.813115903Z | 9349/2236583480 |
| `c10088c403826c67343f69a1c544d9ec6c8c2` | — | — | — | — | — | false | 2026-11-15T08:53:59.729005928Z | 32263/2045437393 |
| `c10089b7b3d6080b648f5a1ff5047d6539705` | 2026-11-23T14:31:28.531847561Z | Completed | null | state A, dind A, tmp A, work R | work R | false | 2026-11-23T14:31:30.507923235Z | 29018/2116503148 |
| `c1008a066824f3aa9473b8260a8275958dd30` | — | — | — | — | — | false | 2026-11-21T04:29:42.614649596Z | 4337/2095653456 |
| `c1008a2f306fe21fb48c18a4053d264b8bf43` | — | — | — | — | — | false | 2026-11-03T23:57:58.106180007Z | 32566/1947176832 |
| `c1008ae839c9870f94480b3ef83b22dc4dd46` | — | — | — | — | — | false | 2026-11-15T08:55:39.912876053Z | 30191/2045447163 |
| `c1008bf8478d354ad401ba21ff540695c3600` | — | — | — | — | — | false | 2026-11-16T00:38:44.024268638Z | 31759/2051072519 |
| `c1008c0320b3009824d4cbeeda7a7b4e497a0` | — | — | — | — | — | false | 2026-11-03T16:11:32.664761079Z | 19517/1944382344 |
| `c1008c0662d69f7d34c9b856e1d49223bce5f` | 2026-11-22T08:35:57.060171084Z | Completed | null | state A, dind A, tmp R, work R | tmp R, work R | false | 2026-11-22T08:35:59.100249441Z | 1595/2105711297 |
| `c1008c1bdd626ffbf40bea419318bb2575d1a` | 2026-11-16T15:36:39.681425812Z | Refused | null | — | — | false | 2026-11-16T15:36:40.833470272Z | 19298/2056440700 |
| `c1008d39c6761f7344685aa02e337e47998fa` | — | — | — | — | — | false | 2026-11-16T12:50:21.249847301Z | 23813/2055461335 |
| `c1008eaa442fa7eb64ebc8e45a221be5ffe62` | 2026-11-15T11:52:33.091600486Z | Completed | null | state R, dind R, tmp R, work R | state R, dind R, tmp R, work R | false | 2026-11-15T11:52:35.207681944Z | 5105/2046444366 |
| `c1008fe3e93fa43184dc99705752c0eb57612` | — | — | — | — | — | false | 2026-11-04T02:13:26.601620504Z | 28536/1947815321 |
