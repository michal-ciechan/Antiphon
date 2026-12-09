# CARD-2378: verifier for the Linux rc companion (.github/workflows/rc-checkpoint-parity.yml).
# It credits a checkpoint row only from its fresh TRX, parsed as XML:
#   - counters equal the expected count, with no failed/error/timeout/aborted/notExecuted;
#   - the roster comes from the EXECUTED results (UnitTestResult), each joined to exactly one
#     definition by testId, never from the definitions alone; every executed result passed;
#   - with -ParityTest: the one executed result of that test is resolved by id, must have passed,
#     and its stdout must carry exactly one C2378_PARITY line holding exactly one complete JSON
#     record (strict parse: a truncated, duplicated or trailing-garbage record fails) with
#     completed=true and a parity status;
#   - with -Candidate: the row's own CHECKPOINT line names this TRX, the candidate commit and
#     source, matching counts and (with -RequireStrictSource) sourceMode=strict; the TRX run and
#     the parity result started no earlier than -NotBefore, the start of this run attempt.
# Only after all of that does it write the binding JSON (-Out) that the workflow publishes.
# -SelfTest derives refusal controls from the given (passing) TRX first: each must fail for its
# own reason, or the verifier itself is broken and nothing is credited.
# Exit 0 credited; exit 1 refused (reason on stderr). ASCII only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Trx,
    [Parameter(Mandatory)] [int] $Count,
    [Parameter(Mandatory)] [string] $Expect,
    [string] $ParityTest,
    [string] $CheckpointLog,
    [string] $CheckpointName,
    [string] $Candidate,
    [string] $RunId,
    [string] $RunAttempt,
    [string] $NotBefore,
    [switch] $RequireStrictSource,
    [string] $Out,
    [switch] $SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ns = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'

function Refuse([string] $reason, [string] $detail) {
    throw [System.InvalidOperationException]::new("c2378-refused[$reason]: $detail")
}

function Read-Trx([string] $path) {
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $reader = [System.Xml.XmlReader]::Create($path, $settings)
    try {
        $doc = [System.Xml.XmlDocument]::new()
        $doc.XmlResolver = $null
        $doc.Load($reader)
        return $doc
    } finally { $reader.Dispose() }
}

function Short([string] $className, [string] $name) {
    $parts = $className.Split('.')
    return $parts[$parts.Length - 1] + '.' + $name
}

# Verifies the TRX content. Returns the parity facts (or $null without -ParityTest).
function Test-TrxContent([System.Xml.XmlDocument] $doc, [int] $count, [string] $expect, [string] $parityTest) {
    $m = [System.Xml.XmlNamespaceManager]::new($doc.NameTable)
    $m.AddNamespace('t', $ns)
    $counters = $doc.SelectNodes('/t:TestRun/t:ResultSummary/t:Counters', $m)
    if ($counters.Count -ne 1) { Refuse 'counters' "expected one Counters element, found $($counters.Count)" }
    $c = $counters[0]
    foreach ($name in 'total', 'executed', 'passed') {
        if ($c.GetAttribute($name) -ne "$count") { Refuse 'counters' "$name=$($c.GetAttribute($name)), expected $count" }
    }
    foreach ($name in 'failed', 'error', 'timeout', 'aborted', 'notExecuted') {
        if ($c.GetAttribute($name) -ne '0') { Refuse 'counters' "$name=$($c.GetAttribute($name)), expected 0" }
    }

    $definitions = @{}
    foreach ($unit in $doc.SelectNodes('/t:TestRun/t:TestDefinitions/t:UnitTest', $m)) {
        $id = $unit.GetAttribute('id')
        if ($definitions.ContainsKey($id)) { Refuse 'definitions' "duplicate definition id $id" }
        $method = $unit.SelectNodes('t:TestMethod', $m)
        if ($method.Count -ne 1) { Refuse 'definitions' "definition $id has $($method.Count) TestMethod elements" }
        $definitions[$id] = Short $method[0].GetAttribute('className') $method[0].GetAttribute('name')
    }

    $results = @($doc.SelectNodes('/t:TestRun/t:Results/t:UnitTestResult', $m))
    if ($results.Count -ne $count) { Refuse 'roster' "$($results.Count) executed results, expected $count" }
    $roster = [System.Collections.Generic.List[string]]::new()
    $executions = @{}
    foreach ($result in $results) {
        $testId = $result.GetAttribute('testId')
        $executionId = $result.GetAttribute('executionId')
        if (-not $definitions.ContainsKey($testId)) { Refuse 'roster' "result $executionId has no definition for testId $testId" }
        if ($executions.ContainsKey($executionId)) { Refuse 'roster' "duplicate executionId $executionId" }
        $executions[$executionId] = $true
        if ($result.GetAttribute('outcome') -ne 'Passed') { Refuse 'outcome' "$($definitions[$testId]) outcome=$($result.GetAttribute('outcome'))" }
        $roster.Add($definitions[$testId])
    }
    $actual = ($roster | Sort-Object -CaseSensitive) -join ','
    $wanted = ($expect.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Sort-Object -CaseSensitive) -join ','
    if ($actual -cne $wanted) { Refuse 'roster' "executed roster [$actual] != expected [$wanted]" }

    if (-not $parityTest) { return $null }
    $ids = @($definitions.Keys | Where-Object { $definitions[$_] -ceq $parityTest })
    if ($ids.Count -ne 1) { Refuse 'parity-result' "$($ids.Count) definitions of $parityTest" }
    $mine = @($results | Where-Object { $_.GetAttribute('testId') -ceq $ids[0] })
    if ($mine.Count -ne 1) { Refuse 'parity-result' "$($mine.Count) executed results of $parityTest" }
    $result = $mine[0]
    if ($result.GetAttribute('outcome') -ne 'Passed') { Refuse 'outcome' "$parityTest outcome=$($result.GetAttribute('outcome'))" }
    $stdout = @($result.SelectNodes('t:Output/t:StdOut', $m))
    if ($stdout.Count -ne 1) { Refuse 'parity-record' "$($stdout.Count) StdOut elements on the $parityTest result" }
    $text = $stdout[0].InnerText
    $marker = 'C2378_PARITY '
    $occurrences = ([regex]::Matches($text, [regex]::Escape('C2378_PARITY'))).Count
    $lines = @($text -split "`r?`n" | Where-Object { $_.StartsWith($marker, [System.StringComparison]::Ordinal) })
    if ($occurrences -ne 1 -or $lines.Count -ne 1) { Refuse 'parity-record' "expected exactly one C2378_PARITY record, found $occurrences markers on $($lines.Count) lines" }
    $json = $lines[0].Substring($marker.Length)
    try {
        $options = [System.Text.Json.JsonDocumentOptions]::new()
        $record = [System.Text.Json.JsonDocument]::Parse($json, $options)
    } catch {
        Refuse 'parity-record' "the C2378_PARITY record is not one complete JSON document: $($_.Exception.Message)"
    }
    try {
        $root = $record.RootElement
        if ($root.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { Refuse 'parity-record' 'record is not a JSON object' }
        function Field([string] $name) {
            $value = [System.Text.Json.JsonElement]::new()
            if (-not $root.TryGetProperty($name, [ref] $value)) { Refuse 'parity-record' "record lacks $name" }
            return $value
        }
        if ((Field 'protocol').ToString() -cne 'c2378-parity/1') { Refuse 'parity-record' 'protocol is not c2378-parity/1' }
        if ((Field 'test').ToString() -cne $parityTest) { Refuse 'parity-record' "record test $((Field 'test').ToString()) != $parityTest" }
        $attempt = (Field 'attempt').ToString()
        if ($attempt -cnotmatch '^[0-9a-f]{32}$') { Refuse 'parity-record' "record attempt '$attempt' is not a 32-hex id" }
        if ((Field 'completed').ValueKind -ne [System.Text.Json.JsonValueKind]::True) { Refuse 'parity-incomplete' 'record completed is not true' }
        $status = (Field 'parity')
        if ($status.ValueKind -ne [System.Text.Json.JsonValueKind]::String -or $status.GetString() -cnotin 'equal', 'held') {
            Refuse 'parity-record' "parity status '$status' is neither equal nor held"
        }
        return [pscustomobject]@{
            TestId = $ids[0]; ExecutionId = $result.GetAttribute('executionId'); StartTime = $result.GetAttribute('startTime')
            RecordAttempt = $attempt; Parity = $status.GetString(); RecordSha256 = (Sha256Text $json)
        }
    } finally { $record.Dispose() }
}

function Sha256Text([string] $text) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
    return ([System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes))).ToLowerInvariant()
}

# Binds the TRX to the candidate and to this run attempt through the row's own CHECKPOINT line.
function Test-Binding([System.Xml.XmlDocument] $doc, $facts) {
    if ($Candidate -cnotmatch '^[0-9a-f]{40}$') { Refuse 'binding' "candidate '$Candidate' is not a full 40-hex SHA" }
    if (-not $CheckpointLog -or -not $CheckpointName) { Refuse 'binding' 'binding needs -CheckpointLog and -CheckpointName' }
    $prefix = "CHECKPOINT $CheckpointName commit="
    $lines = @(Get-Content -LiteralPath $CheckpointLog | Where-Object { $_.StartsWith($prefix, [System.StringComparison]::Ordinal) })
    if ($lines.Count -ne 1) { Refuse 'binding' "expected one '$prefix' line, found $($lines.Count)" }
    $fields = @{}
    foreach ($token in $lines[0].Split(' ')) {
        $eq = $token.IndexOf('=')
        if ($eq -gt 0) { $fields[$token.Substring(0, $eq)] = $token.Substring($eq + 1) }
    }
    foreach ($pair in @(@('commit', $Candidate), @('source', $Candidate), @('build', 'ok'), @('executed', "$Count"),
            @('passed', "$Count"), @('failed', '0'), @('skipped', '0'), @('sourceState', 'clean'))) {
        if (-not $fields.ContainsKey($pair[0]) -or $fields[$pair[0]] -cne $pair[1]) {
            Refuse 'binding' "CHECKPOINT $($pair[0])=$($fields[$pair[0]]), expected $($pair[1])"
        }
    }
    if ($RequireStrictSource -and $fields['sourceMode'] -cne 'strict') { Refuse 'binding' "CHECKPOINT sourceMode=$($fields['sourceMode']), expected strict" }
    if (-not $fields.ContainsKey('trx') -or [System.IO.Path]::GetFullPath($fields['trx']) -cne [System.IO.Path]::GetFullPath($Trx)) {
        Refuse 'binding' "CHECKPOINT trx=$($fields['trx']) is not the verified $Trx"
    }
    if (-not $NotBefore) { Refuse 'binding' 'binding needs -NotBefore (this run attempt start)' }
    $floor = [System.DateTimeOffset]::Parse($NotBefore, [System.Globalization.CultureInfo]::InvariantCulture)
    $m = [System.Xml.XmlNamespaceManager]::new($doc.NameTable)
    $m.AddNamespace('t', $ns)
    $times = $doc.SelectSingleNode('/t:TestRun/t:Times', $m)
    if ($null -eq $times) { Refuse 'binding' 'TRX has no Times element' }
    $starts = @($times.GetAttribute('start'))
    if ($facts) { $starts += $facts.StartTime }
    foreach ($start in $starts) {
        if (-not $start) { Refuse 'binding' 'TRX lacks a start time' }
        if ([System.DateTimeOffset]::Parse($start, [System.Globalization.CultureInfo]::InvariantCulture) -lt $floor) {
            Refuse 'binding' "TRX start $start precedes this run attempt ($NotBefore)"
        }
    }
}

function Invoke-SelfTest([string] $text) {
    if (-not $ParityTest) { Refuse 'selftest' '-SelfTest needs -ParityTest' }
    $record = [regex]::Match($text, 'C2378_PARITY \{[^\r\n<]*')
    if (-not $record.Success) { Refuse 'selftest' 'no record to derive controls from' }
    $line = $record.Value
    $cut = $line.IndexOf('"parity":"')
    if ($cut -lt 0) { Refuse 'selftest' 'record has no parity field' }
    $cut = $line.IndexOf('"', $cut + 10) + 1
    $controls = [ordered]@{
        'truncated' = @('parity-record', $text.Replace($line, $line.Substring(0, $cut)))
        'duplicated' = @('parity-record', $text.Replace($line, $line + "`n" + $line))
        'trailing' = @('parity-record', $text.Replace($line, $line + '}'))
        'incomplete' = @('parity-incomplete', $text.Replace($line, $line.Replace('"completed":true', '"completed":false')))
        'failed-outcome' = @('outcome', ([regex]::new('outcome="Passed"')).Replace($text, 'outcome="Failed"', 1))
        'definition-only' = @('roster', ([regex]::new('(?s)<UnitTestResult .*?</UnitTestResult>')).Replace($text, '', 1))
    }
    foreach ($name in $controls.Keys) {
        $expected, $variant = $controls[$name]
        if ($variant -ceq $text) { Refuse 'selftest' "control $name did not change the TRX" }
        $doc = [System.Xml.XmlDocument]::new()
        $doc.XmlResolver = $null
        $doc.LoadXml($variant)
        $reason = $null
        try { $null = Test-TrxContent $doc $Count $Expect $ParityTest } catch { $reason = $_.Exception.Message }
        if (-not $reason -or -not $reason.StartsWith("c2378-refused[$expected]", [System.StringComparison]::Ordinal)) {
            Refuse 'selftest' "control $name was not refused as $expected (got: $reason)"
        }
        Write-Host "c2378 self-test: $name refused ($expected)"
    }
}

try {
    if (-not (Test-Path -LiteralPath $Trx -PathType Leaf)) { Refuse 'trx' "no TRX at $Trx" }
    $doc = Read-Trx $Trx
    if ($SelfTest) { Invoke-SelfTest ([System.IO.File]::ReadAllText($Trx)) }
    $facts = Test-TrxContent $doc $Count $Expect $ParityTest
    if ($Candidate) { Test-Binding $doc $facts }
    if ($Out) {
        $binding = [ordered]@{
            protocol = 'c2378-parity-binding/1'; candidate = $Candidate; runId = $RunId; runAttempt = $RunAttempt
            checkpoint = $CheckpointName; trxSha256 = (Get-FileHash -LiteralPath $Trx -Algorithm SHA256).Hash.ToLowerInvariant()
            count = $Count; roster = $Expect
        }
        if ($facts) {
            $binding.testId = $facts.TestId; $binding.executionId = $facts.ExecutionId; $binding.recordAttempt = $facts.RecordAttempt
            $binding.recordSha256 = $facts.RecordSha256; $binding.completed = $true; $binding.parity = $facts.Parity
        }
        $binding | ConvertTo-Json -Compress | Set-Content -LiteralPath $Out -Encoding ascii
    }
    Write-Host "c2378 credited: $Trx ($Count executed$(if ($facts) { ", parity=$($facts.Parity)" }))"
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
