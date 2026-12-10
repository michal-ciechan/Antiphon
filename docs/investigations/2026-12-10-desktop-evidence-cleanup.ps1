#requires -Version 7
# Task 2e87fc62: desktop Tier B evidence cleanup. Plan mode lists; Execute mode regenerates the plan and deletes.
param(
    [ValidateSet('Plan', 'Execute')][string]$Mode = 'Plan',
    [Parameter(Mandatory)][string]$OutDir
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
$log = Join-Path $OutDir "evidence-cleanup-$Mode-$stamp.log"
function Log([string]$m) { $line = (Get-Date).ToUniversalTime().ToString('o') + ' ' + $m; Add-Content -LiteralPath $log -Value $line; Write-Output $line }

$now = (Get-Date).ToUniversalTime()
$cutoff7 = $now.AddDays(-7)
$cutoff48 = $now.AddHours(-48)
Log "MODE=$Mode now=$($now.ToString('o')) cutoff7=$($cutoff7.ToString('o')) cutoff48=$($cutoff48.ToString('o'))"
$freeBefore = (Get-PSDrive C).Free
Log "FREE_BEFORE=$freeBefore"

# ---- tree scan: size, counts, newest mtime; never descends into reparse points ----
function Scan([string]$root) {
    $bytes = [long]0; $files = 0; $dirs = 0; $reparse = 0; $git = 0
    $newest = [IO.Directory]::GetLastWriteTimeUtc($root)
    $stack = [Collections.Generic.Stack[string]]::new(); $stack.Push($root)
    while ($stack.Count -gt 0) {
        $d = $stack.Pop()
        foreach ($e in [IO.DirectoryInfo]::new($d).EnumerateFileSystemInfos()) {
            if ($e.LastWriteTimeUtc -gt $newest) { $newest = $e.LastWriteTimeUtc }
            if ($e.Name -eq '.git') { $git++ }
            if ($e.Attributes -band [IO.FileAttributes]::ReparsePoint) { $reparse++; continue }
            if ($e -is [IO.DirectoryInfo]) { $dirs++; $stack.Push($e.FullName) } else { $files++; $bytes += $e.Length }
        }
    }
    [pscustomobject]@{ Bytes = $bytes; Files = $files; Dirs = $dirs; Reparse = $reparse; Git = $git; Newest = $newest }
}

$plan = [Collections.Generic.List[object]]::new()
function Add-Entry($class, $path, $parent, $pattern, $scan, $eligible, $reason) {
    if ($scan.Git -gt 0) { $reason = $(if ($eligible) { 'contains-.git' } else { $reason + ';contains-.git' }); $eligible = $false }
    $plan.Add([pscustomobject]@{ Class = $class; Path = $path; Parent = $parent; Pattern = $pattern; Bytes = $scan.Bytes; Files = $scan.Files;
            Newest = $scan.Newest.ToString('o'); Reparse = $scan.Reparse; Git = $scan.Git; Eligible = $eligible; Reason = $reason; Outcome = '' })
}

# ---- class 1: per-rc candidate evidence older than rc/2026-12-07.23 ----
$c1Parent = 'C:\Antiphon\releases\candidates'
$c1Pattern = '^rc-(\d{4}-\d{2}-\d{2})(?:\.(\d+))?-([0-9a-f]{12})$'
$rc23Created = [DateTime]::Parse('2026-12-06T19:35:23.4936351Z').ToUniversalTime()
foreach ($d in Get-ChildItem -LiteralPath $c1Parent -Directory -Force) {
    $s = Scan $d.FullName
    $m = [regex]::Match($d.Name, $c1Pattern)
    $ok = $true; $why = @()
    if (-not $m.Success) { $ok = $false; $why += 'name-not-rc-candidate' }
    else {
        $date = $m.Groups[1].Value; $n = if ($m.Groups[2].Success) { [int]$m.Groups[2].Value } else { 0 }
        $olderLine = ($date -lt '2026-12-07') -or ($date -eq '2026-12-07' -and $n -lt 23)
        if (-not $olderLine) { $ok = $false; $why += "line-not-before-rc23(rc/$date$(if($m.Groups[2].Success){'.'+$n}))" }
        $cjPath = Join-Path $d.FullName 'candidate.json'
        if (-not (Test-Path -LiteralPath $cjPath)) {
            # Pre-candidate.json layout (2026-11-14..17 lines): the directory name is the candidate id; require all content to predate rc23.
            if ($s.Newest -ge $rc23Created) { $ok = $false; $why += 'no-candidate.json-and-content-not-before-rc23' }
        } else { try {
            $cj = Get-Content -Raw -LiteralPath $cjPath | ConvertFrom-Json
            $expectedRef = 'rc/' + $date + $(if ($m.Groups[2].Success) { '.' + $n } else { '' })
            if ($cj.candidateId -ne $d.Name) { $ok = $false; $why += 'candidate.json-id-mismatch' }
            if ($cj.ref -ne $expectedRef) { $ok = $false; $why += "candidate.json-ref=$($cj.ref)" }
            $created = ([DateTime]$cj.createdAt).ToUniversalTime()
            if ($created -ge $rc23Created) { $ok = $false; $why += 'created-not-before-rc23' }
        } catch { $ok = $false; $why += 'candidate.json-unreadable' } }
    }
    if ($s.Newest -ge $cutoff48) { $ok = $false; $why += 'younger-than-48h' }
    if ($s.Reparse -gt 0) { $ok = $false; $why += 'contains-reparse-point' }
    Add-Entry 1 $d.FullName $c1Parent $c1Pattern $s $ok ($(if ($ok) { 'rc line before rc/2026-12-07.23, candidate.json verified' } else { $why -join ';' }))
}

# ---- class 2: server2 rollout run directories ----
$c2Parent = 'C:\src\Antiphon\.antiphon\rolling-server2'
$c2Pattern = '^c727[0-9a-f]{12}$'
$c2 = foreach ($d in Get-ChildItem -LiteralPath $c2Parent -Directory -Force) {
    $s = Scan $d.FullName
    $top = @(Get-ChildItem -LiteralPath $d.FullName -File -Force)
    $readable = $false
    foreach ($f in $top | Where-Object Extension -eq '.json') { try { Get-Content -Raw -LiteralPath $f.FullName | ConvertFrom-Json | Out-Null; $readable = $true; break } catch {} }
    $phase = ''
    $hj = $top | Where-Object Name -match '^host-jq-(.+)\.json$' | Select-Object -First 1
    if ($hj) { try { $phase = (Get-Content -Raw -LiteralPath $hj.FullName | ConvertFrom-Json).phase } catch {} }
    $applyOk = $false
    if ($phase -eq 'retire-temp') {
        try {
            $r = Get-Content -Raw -LiteralPath (Join-Path $d.FullName 'c590-result.json') | ConvertFrom-Json
            $mf = Get-Content -Raw -LiteralPath (Join-Path $d.FullName 'retire-temp-runner.manifest.json') | ConvertFrom-Json
            $applyOk = ($r.accepted -eq $true) -and ($r.exit -eq 0) -and ($mf.recycle.dryRun -eq $false)
        } catch {}
    }
    [pscustomobject]@{ Dir = $d; Scan = $s; Readable = $readable; Phase = $phase; ApplyOk = $applyOk }
}
$newest5 = @($c2 | Sort-Object { $_.Scan.Newest } -Descending | Select-Object -First 5 | ForEach-Object { $_.Dir.FullName })
$applies = @($c2 | Where-Object ApplyOk | ForEach-Object { $_.Scan.Newest })
Log ("CLASS2 retire-temp applies: " + (($c2 | Where-Object ApplyOk | Sort-Object { $_.Scan.Newest } | ForEach-Object { $_.Dir.Name + '@' + $_.Scan.Newest.ToString('o') }) -join ', '))
foreach ($e in $c2) {
    $d = $e.Dir; $s = $e.Scan; $ok = $true; $why = @()
    if ($d.Name -notmatch $c2Pattern) { $ok = $false; $why += 'not-a-c727-run-dir(out of census scope)' }
    if ($newest5 -contains $d.FullName) { $ok = $false; $why += 'one-of-5-newest' }
    if ($s.Newest -ge $cutoff7) { $ok = $false; $why += 'newer-than-7d' }
    if (-not $e.Readable) { $ok = $false; $why += 'no-readable-json-receipt' }
    $later = @($applies | Where-Object { $_ -ge $s.Newest })
    if ($later.Count -eq 0) { $ok = $false; $why += 'no-later-retire-temp-apply(rollout not finished)' }
    if ($s.Reparse -gt 0) { $ok = $false; $why += 'contains-reparse-point' }
    $reason = if ($ok) { "phase=$(if($e.Phase){$e.Phase}else{'n/a'}); >7d; a later successful retire-temp apply is recorded" } else { $why -join ';' }
    Add-Entry 2 $d.FullName $c2Parent $c2Pattern $s $ok $reason
}

# ---- class 3: other old evidence ----
$c3 = @(
    @{ Parent = 'C:\src\Antiphon\.antiphon'; Pattern = '^(retirement-tooling|server2-rescue-20261016|investigations|review-927ba091|review-f4617673|c481r5-evidence)$' },
    @{ Parent = 'C:\Antiphon\evidence'; Pattern = '^[A-Za-z0-9][A-Za-z0-9._-]*$' },
    @{ Parent = 'C:\Antiphon\traces'; Pattern = '^\d{4}-\d{2}-\d{2}$' },
    @{ Parent = 'C:\Antiphon\repair-evidence'; Pattern = '^[A-Za-z0-9][A-Za-z0-9._-]*$' }
)
# Live references: any non-historical tracked file on origin/master naming the leaf (docs/investigations, docs/superpowers,
# docs/cards and docs/archive are historical records, not currently used paths).
$repo = 'C:\Antiphon\worktrees\card-task-2e87fc62'
$procText = (Get-CimInstance Win32_Process | ForEach-Object CommandLine) -join "`n"
foreach ($c in $c3) {
    foreach ($d in Get-ChildItem -LiteralPath $c.Parent -Directory -Force) {
        if ($d.Name -notmatch $c.Pattern) { continue }
        $s = Scan $d.FullName; $ok = $true; $why = @()
        if ($d.Name -like '*.removing-*') { $ok = $false; $why += 'removing-folder' }
        if ($s.Newest -ge $cutoff7) { $ok = $false; $why += 'newer-than-7d' }
        if ($s.Reparse -gt 0) { $ok = $false; $why += 'contains-reparse-point' }
        $pl = Split-Path $c.Parent -Leaf
        $hits = @(git -C $repo grep -l -F -e ($pl + '\' + $d.Name) -e ($pl + '/' + $d.Name) origin/master -- . ':!docs/investigations' ':!docs/superpowers' ':!docs/cards' ':!docs/archive' 2>$null)
        # docs/docker-stack.md names retirement-tooling\<40 hex> only as the export path to avoid (use C:\rt\<8 hex>).
        if ($d.Name -eq 'retirement-tooling') { $hits = @($hits | Where-Object { $_ -ne 'origin/master:docs/docker-stack.md' }) }
        if ($hits.Count -gt 0) { $ok = $false; $why += ('referenced:' + (($hits | Select-Object -First 3) -join ',')) }
        if ($procText -and $procText.Contains($d.FullName)) { $ok = $false; $why += 'referenced-by-running-process' }
        Add-Entry 3 $d.FullName $c.Parent $c.Pattern $s $ok ($(if ($ok) { 'older than 7 days; no live reference' } else { $why -join ';' }))
    }
}

# ---- report the plan ----
$plan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir "plan-$Mode-$stamp.json")
foreach ($cls in 1, 2, 3) {
    $el = @($plan | Where-Object { $_.Class -eq $cls -and $_.Eligible })
    $sk = @($plan | Where-Object { $_.Class -eq $cls -and -not $_.Eligible })
    Log ("CLASS$cls eligible=$($el.Count) bytes=$(($el | Measure-Object Bytes -Sum).Sum) skipped=$($sk.Count) skippedBytes=$(($sk | Measure-Object Bytes -Sum).Sum)")
}

if ($Mode -eq 'Execute') {
    $forbidden = '^C:\\Antiphon\\worktrees(\\|$)|\\\.git(\\|$)|\.removing-|^C:\\Antiphon\\releases\\checkout-'
    foreach ($e in $plan | Where-Object Eligible) {
        $p = [string]$e.Path
        try {
            if ([IO.Path]::GetFullPath($p) -ne $p) { throw 'fullpath-mismatch' }
            if ($p -match $forbidden) { throw 'forbidden-path' }
            if ([IO.Path]::GetDirectoryName($p) -ne $e.Parent) { throw 'parent-mismatch' }
            if ([IO.Path]::GetFileName($p) -notmatch $e.Pattern) { throw 'leaf-pattern-mismatch' }
            $item = Get-Item -LiteralPath $p -Force
            if ($item -isnot [IO.DirectoryInfo]) { throw 'not-a-directory' }
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'reparse-point' }
            # Holder probe: NTFS refuses to rename a directory while any file or subdirectory in it is open (incl. a cwd).
            $probe = $p + '.cleanup-probe-2e87fc62'
            if (Test-Path -LiteralPath $probe) { throw 'probe-name-exists' }
            try { [IO.Directory]::Move($p, $probe) } catch { throw ('held-or-denied: ' + $_.Exception.InnerException.Message) }
            [IO.Directory]::Move($probe, $p)
            Remove-Item -LiteralPath $p -Recurse -Force
            if (Test-Path -LiteralPath $p) { throw 'still-present-after-remove' }
            $e.Outcome = 'removed'
            Log "REMOVED class=$($e.Class) bytes=$($e.Bytes) newest=$($e.Newest) $p"
        } catch {
            $e.Outcome = 'failed: ' + $_.Exception.Message
            Log "FAILED class=$($e.Class) $p :: $($_.Exception.Message)"
        }
    }
    $plan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir "result-$stamp.json")
    foreach ($cls in 1, 2, 3) {
        $rm = @($plan | Where-Object { $_.Class -eq $cls -and $_.Outcome -eq 'removed' })
        $fl = @($plan | Where-Object { $_.Class -eq $cls -and $_.Outcome -like 'failed*' })
        Log ("CLASS$cls removed=$($rm.Count) bytesFreed=$(($rm | Measure-Object Bytes -Sum).Sum) failed=$($fl.Count)")
    }
}
Log "FREE_AFTER=$((Get-PSDrive C).Free)"
