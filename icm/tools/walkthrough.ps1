# =====================================================================
#  icm\tools\walkthrough.ps1 - mini walkthrough: does the skeleton actually walk?
#
#  Purpose: prove the ICM workspace is self-consistent BEFORE a release run
#  wastes time. A skeleton that "looks fine" but has a dead link, a duplicated
#  checkpoint id, or a missing artifact slot is worse than no skeleton.
#
#  What it asserts (each failure prints expected / actual, and names the item):
#    01a AGENTS.md exists
#    01b AGENTS.md stays <= 60 lines (entry, not handbook)
#    01c AGENTS.md routes to icm\catalog.md
#    02a catalog.md exists
#    02b catalog links all 6 shelves + checkpoint table (link targets parsed)
#    02c every hyperlink target in catalog.md resolves on disk (dead link = red)
#    03a all 6 shelf files exist
#    03b each shelf declares >= 1 checkpoint block (### C-xx)
#    04  each shelf declares verdict tiers (BLOCKED/WARN)
#    04b every ledger tier is one of BLOCKED / WARN / COND
#    05a _checkpoints.md exists
#    05b every shelf checkpoint is registered in the table
#    05c every registered checkpoint is used by a shelf
#    05d ledger "step" column points at the shelf that actually defines the id
#    06a no duplicated checkpoint id inside the shelf set
#    06b no duplicated checkpoint row in _checkpoints.md (checked BEFORE dedupe)
#    06c numbering is contiguous AND in order from C-01 (sequence, not set)
#    07a artifact slot directory exists
#    07b artifact slots are not empty
#    07c slot shape == real dist\*.exe shape
#    08  evidence slots 00..05 exist
#    08b evidence\ holds no stray folder outside 00..05
#    08c evidence files match C-xx-<short>.txt, cite a registered id, <= 40 lines
#    09a every inline path cited by catalog.md resolves on disk (ghost = red)
#    09b catalog still cites the 7 real entry points (engine, gates, source)
#    10  _shape.md exists (slot rules are documented, not implied)
#
#  Accounting rule: every id above emits exactly one of [PASS] / [FAIL] / [SKIP].
#  A short-circuit that cannot evaluate an assert must SKIP it, never drop it -
#  the summary re-checks passed + failed + skipped == assert count and goes red
#  when they disagree, so a half-walked skeleton can never look like a full walk.
#
#  Usage:
#    powershell -ExecutionPolicy Bypass -File icm\tools\walkthrough.ps1
#    powershell -ExecutionPolicy Bypass -File icm\tools\walkthrough.ps1 -Root 'F:\1gui\REM-GUI'
#
#  Exit codes: 0 = walked through, all asserts pass
#              1 = at least one assert failed (skeleton inconsistent)
#              2 = environment error (project root or icm\ missing)
# =====================================================================
[CmdletBinding()]
param(
    [string]$Root = ""
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrEmpty($Root)) {
    # scripts live at <root>\icm\tools\, so root is two levels up
    $Root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
}
if (-not (Test-Path -LiteralPath $Root)) {
    Write-Host "[ENV ] project root not found: $Root"
    exit 2
}
$Icm = Join-Path $Root 'icm'
if (-not (Test-Path -LiteralPath $Icm)) {
    Write-Host "[ENV ] icm workspace not found: $Icm"
    exit 2
}

$script:Failed = 0
$script:Passed = 0
$script:Skipped = 0

# The full roster, in execution order. Every id here must be accounted exactly
# once (PASS / FAIL / SKIP); anything else means an assert was silently dropped
# by a short-circuit and the summary would overstate how much was walked.
$script:AssertIds = @(
    '01a', '01b', '01c', '02a', '02b', '02c', '03a', '03b', '04', '04b',
    '05a', '05b', '05c', '05d', '06a', '06b', '06c',
    '07a', '07b', '07c', '08', '08b', '08c', '09a', '09b', '10'
)
$script:Recorded = New-Object System.Collections.ArrayList

function Assert-That {
    param(
        [string]$Id,
        [string]$Name,
        [bool]$Ok,
        [string]$Expected = "",
        [string]$Actual = ""
    )
    [void]$script:Recorded.Add($Id)
    if ($Ok) {
        Write-Host ("[PASS] {0} {1}" -f $Id, $Name)
        $script:Passed++
    }
    else {
        Write-Host ("[FAIL] {0} {1}" -f $Id, $Name)
        if ($Expected) { Write-Host ("       expected: {0}" -f $Expected) }
        if ($Actual)   { Write-Host ("       actual  : {0}" -f $Actual) }
        $script:Failed++
    }
}

function Skip-That {
    param([string]$Id, [string]$Reason)
    [void]$script:Recorded.Add($Id)
    Write-Host ("[SKIP] {0} {1}" -f $Id, $Reason)
    $script:Skipped++
}

function Read-Utf8([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    return (Get-Content -LiteralPath $Path -Encoding UTF8 -Raw)
}

function Get-CheckpointDefs([string]$Text) {
    # Only '### C-xx ...' headings count as a definition; mentions like
    # "go back to C-04" are cross-references and must not be counted twice.
    if (-not $Text) { return @() }
    $m = [regex]::Matches($Text, '(?m)^###\s+(C-\d{2})\b')
    $ids = New-Object System.Collections.ArrayList
    foreach ($x in $m) { [void]$ids.Add($x.Groups[1].Value) }
    return @($ids)
}

function Get-DuplicateList {
    # One shared detector for BOTH sides (shelf definitions and ledger rows) so
    # the two sides can never disagree about what "duplicated" means.
    # Returns entries shaped 'C-xx xN' where N is the real occurrence count.
    param([string[]]$Ids)
    if (-not $Ids -or $Ids.Count -eq 0) { return @() }
    $out = @()
    foreach ($g in ($Ids | Group-Object | Sort-Object Name)) {
        if ($g.Count -gt 1) { $out += ('{0} x{1}' -f $g.Name, $g.Count) }
    }
    return $out
}

function Resolve-CitedPath {
    # A citation is only dead when it resolves under NONE of the plausible bases.
    param([string]$Token, [string[]]$Bases)
    if ([string]::IsNullOrWhiteSpace($Token)) { return $null }
    $t = $Token.Trim()
    if ($t -match '^[A-Za-z]:[\\/]' -or $t.StartsWith('\\')) {
        if (Test-Path -LiteralPath $t) { return $t }
        return $null
    }
    foreach ($b in $Bases) {
        if ([string]::IsNullOrWhiteSpace($b)) { continue }
        $cand = Join-Path $b $t
        if (Test-Path -LiteralPath $cand) { return $cand }
    }
    return $null
}

function Get-LinkTargets([string]$Text) {
    # Markdown link targets, both '<abs path>' and bare relative form.
    $out = @()
    if (-not $Text) { return @() }
    foreach ($m in [regex]::Matches($Text, '\]\(\s*<?([^)>]+?)>?\s*\)')) {
        $t = $m.Groups[1].Value.Trim()
        if ([string]::IsNullOrWhiteSpace($t)) { continue }
        if ($t -match '^(https?|mailto|#):?') { continue }
        $out += $t
    }
    return @($out | Select-Object -Unique)
}

# Top-level entries of the workspace. A backticked path is treated as a
# citation only when it starts with one of these, so scenario tables can
# quote broken layouts without creating ghost-path noise.
$script:CitedRoots = @('icm\', 'icm/', 'REM-GUI-src\', 'REM-GUI-src/', 'dist\', 'dist/',
                       'AGENTS.md', '.gitignore', 'CHANGELOG.md', 'README.md', 'LICENSE')

function Get-InlinePathTokens([string]$Text) {
    # Backticked tokens that look like real paths. Placeholders (<step>, C-xx),
    # globs (re_*.log), flags (-Test) and prose are deliberately excluded.
    $out = @()
    if (-not $Text) { return @() }
    foreach ($m in [regex]::Matches($Text, '`([^`\r\n]+)`')) {
        $t = $m.Groups[1].Value.Trim()
        if ($t.Length -lt 3) { continue }
        if ($t -notmatch '[\\/]') {
            # A bare top-level file name (AGENTS.md, CHANGELOG.md ...) is still a
            # citation of this workspace; any other separator-free token is prose
            # or a flag and is not a path claim.
            if ($script:CitedRoots -contains $t) { $out += $t }
            continue
        }
        if ($t -match '[\*\<\>\[\]\(\)\|\s]') { continue }
        if ($t.StartsWith('-')) { continue }
        if ($t -match '\.\.' -and $t -notmatch '^\.\.') { continue }
        if ($t -match '^(https?|mailto):') { continue }
        # Only tokens rooted at a top-level entry of this workspace count as a
        # citation. A snippet like `evidence\06\` or `03\note.txt` inside a
        # negative-scenario table is an illustration of a broken layout, not a
        # claim that such a path should exist - checking it would make the
        # report of a past failure turn into a new failure.
        $rooted = $false
        foreach ($rn in $script:CitedRoots) {
            if ($t.StartsWith($rn, [System.StringComparison]::OrdinalIgnoreCase)) { $rooted = $true; break }
        }
        if (-not $rooted) { continue }
        $out += $t
    }
    return @($out | Select-Object -Unique)
}

function Format-Issues([string[]]$Items, [int]$Max = 8) {
    if (-not $Items -or $Items.Count -eq 0) { return '' }
    $head = @($Items | Select-Object -First $Max)
    $txt = ($head -join '; ')
    if ($Items.Count -gt $Max) { $txt += (' ; ...(+' + ($Items.Count - $Max) + ' more)') }
    return $txt
}

Write-Host "== walkthrough: $Root =="

# ---------- 01 AGENTS.md is the entry, and it stays an entry ----------
$agentsPath = Join-Path $Root 'AGENTS.md'
$agents = Read-Utf8 $agentsPath
Assert-That '01a' 'AGENTS.md exists' ([bool]$agents) 'file present at root' $agentsPath

if ($agents) {
    $lineCount = (Get-Content -LiteralPath $agentsPath -Encoding UTF8).Count
    Assert-That '01b' 'AGENTS.md stays <= 60 lines (entry, not handbook)' ($lineCount -le 60) '<= 60 lines' "$lineCount lines"
    Assert-That '01c' 'AGENTS.md routes to icm\catalog.md' ($agents -match [regex]::Escape('icm\catalog.md')) 'contains icm\catalog.md' 'not found'
}
else {
    Skip-That '01b' 'AGENTS.md missing, line budget not evaluated'
    Skip-That '01c' 'AGENTS.md missing, route not evaluated'
}

# ---------- 02 catalog exists and links every shelf ----------
$catalogPath = Join-Path $Icm 'catalog.md'
$catalog = Read-Utf8 $catalogPath
Assert-That '02a' 'catalog.md exists' ([bool]$catalog) 'file present' $catalogPath

$shelfDir        = Join-Path $Icm 'shelves\release'
$checkpointTable = Join-Path $shelfDir '_checkpoints.md'
$shelfNames      = @('00-preflight.md', '01-version.md', '02-build.md', '03-gate.md', '04-accept.md', '05-ship.md')
$stepNames       = @('00-preflight', '01-version', '02-build', '03-gate', '04-accept', '05-ship')

$catalogDir = Split-Path -Parent $catalogPath
$linkBases  = @($catalogDir, $Root, $Icm)
$citedBases = @($Icm, $Root, (Join-Path $Icm 'artifacts\release'))

$linkTargets = @(Get-LinkTargets $catalog)
$deadLinks   = @()
foreach ($t in $linkTargets) {
    if (-not (Resolve-CitedPath -Token $t -Bases $linkBases)) { $deadLinks += $t }
}

$linkNames = @()
foreach ($t in $linkTargets) {
    $norm = ($t -replace '/', '\').TrimEnd('\')
    $leaf = @($norm.Split('\'))[-1]
    if ($leaf) { $linkNames += $leaf }
}
$linkNames = @($linkNames | Select-Object -Unique)

$missingInCatalog = @()
foreach ($s in $shelfNames) {
    if ($linkNames -notcontains $s) { $missingInCatalog += $s }
}
if ($linkNames -notcontains '_checkpoints.md') { $missingInCatalog += '_checkpoints.md' }

if ($catalog) {
    Assert-That '02b' 'catalog links all 6 shelves + checkpoint table' ($missingInCatalog.Count -eq 0) ('link targets: ' + ($shelfNames -join ', ') + ', _checkpoints.md') ("missing link: " + (Format-Issues $missingInCatalog))
    Assert-That '02c' 'every hyperlink target in catalog resolves on disk' ($deadLinks.Count -eq 0) ("all of " + $linkTargets.Count + " link targets resolve") ("dead link: " + (Format-Issues $deadLinks))
}
else {
    Skip-That '02b' 'catalog.md missing, link coverage not evaluated'
    Skip-That '02c' 'catalog.md missing, link targets not evaluated'
}

# ---------- 03/04 shelves exist and carry checkpoint blocks ----------
$missingShelves           = @()
$shelvesWithoutCheckpoint = @()
$shelvesWithoutTier       = @()
$shelfIdBag               = @()
$shelfDefs                = @{}

foreach ($s in $shelfNames) {
    $p = Join-Path $shelfDir $s
    if (-not (Test-Path -LiteralPath $p)) { $missingShelves += $s; continue }
    $txt = Read-Utf8 $p
    $ids = Get-CheckpointDefs $txt
    $shelfDefs[$s] = @($ids)
    if ($ids.Count -eq 0) { $shelvesWithoutCheckpoint += $s }
    if ($txt -notmatch 'BLOCKED' -and $txt -notmatch 'WARN') { $shelvesWithoutTier += $s }
    $shelfIdBag += $ids
}

Assert-That '03a' 'all 6 shelf files exist' ($missingShelves.Count -eq 0) '6 files under icm\shelves\release' ("missing: " + (Format-Issues $missingShelves))
if ($missingShelves.Count -eq 0) {
    Assert-That '03b' 'each shelf declares >= 1 checkpoint' ($shelvesWithoutCheckpoint.Count -eq 0) 'every shelf has C-xx' ("no checkpoint in: " + (Format-Issues $shelvesWithoutCheckpoint))
    Assert-That '04'  'each shelf declares verdict tiers (BLOCKED/WARN)' ($shelvesWithoutTier.Count -eq 0) 'tier words present in every shelf' ("missing tier in: " + (Format-Issues $shelvesWithoutTier))
}
else {
    Skip-That '03b' 'shelf file(s) missing, per-shelf checkpoint check not evaluated'
    Skip-That '04'  'shelf file(s) missing, tier check not evaluated'
}

# ---------- 05 registry == shelves (both directions) ----------
$table = Read-Utf8 $checkpointTable
$ledger = @()
if ($table) {
    # | C-xx | step | name | tier | rule | evidence |
    foreach ($m in [regex]::Matches($table, '(?m)^\|\s*(C-\d{2})\s*\|([^|]*)\|([^|]*)\|([^|]*)\|')) {
        $ledger += [pscustomobject]@{
            Id   = $m.Groups[1].Value
            Step = $m.Groups[2].Value.Trim()
            Tier = $m.Groups[4].Value.Trim()
        }
    }
}

# A ledger with a header but no rows is the same failure as a missing ledger:
# every downstream check below has nothing to compare against, so they skip -
# and this one has to be the assert that turns red instead of them going quiet.
$ledgerOk = ($ledger.Count -gt 0)
$ledgerActual = 'file missing: ' + $checkpointTable
if ($ledgerOk) { $ledgerActual = '' + $ledger.Count + ' checkpoint rows' }
elseif ($table) { $ledgerActual = 'file present but holds 0 checkpoint rows' }
Assert-That '05a' '_checkpoints.md exists and holds >= 1 checkpoint row' $ledgerOk 'file present with C-xx rows' $ledgerActual

$registeredIdsRaw = @($ledger | ForEach-Object { $_.Id })   # duplicates preserved on purpose
$registeredIds    = @($registeredIdsRaw | Select-Object -Unique)

$onlyInShelves = @($shelfIdBag | Select-Object -Unique | Where-Object { $registeredIds -notcontains $_ })
$onlyInTable   = @($registeredIds | Where-Object { $shelfIdBag -notcontains $_ })

if ($ledgerOk) {
    Assert-That '05b' 'every shelf checkpoint is registered in the table' ($onlyInShelves.Count -eq 0) 'registered set covers shelf set' ("unregistered: " + (Format-Issues $onlyInShelves))
    Assert-That '05c' 'every registered checkpoint is used by a shelf' ($onlyInTable.Count -eq 0) 'no orphan registry rows' ("orphan: " + (Format-Issues $onlyInTable))
}
else {
    Skip-That '05b' '_checkpoints.md empty or missing, registration coverage not evaluated'
    Skip-That '05c' '_checkpoints.md empty or missing, orphan rows not evaluated'
}

# 05d - the ledger "step" column must point at the file that really defines the id.
# Walking every ledger row IS the two-way comparison: once 05b/05c pin the two
# sets equal, a row whose step column lies about its owner leaves a shelf holding
# an orphan definition - which this loop reports by id and by both file names.
$ownershipIssues = @()
foreach ($row in $ledger) {
    if ($stepNames -notcontains $row.Step) {
        $ownershipIssues += ('{0}: step column "{1}" is not one of the 6 shelf steps' -f $row.Id, $row.Step)
        continue
    }
    $wantFile = $row.Step + '.md'
    if (-not $shelfDefs.ContainsKey($wantFile)) { continue }   # missing file already red at 03a
    if ($shelfDefs[$wantFile] -notcontains $row.Id) {
        $realOwner = @($shelfNames | Where-Object { $shelfDefs[$_] -contains $row.Id })
        $ownerTxt = if ($realOwner.Count -gt 0) { $realOwner -join '/' } else { '<no shelf defines it>' }
        $ownershipIssues += ('{0}: step column says {1} but the definition lives in {2}' -f $row.Id, $wantFile, $ownerTxt)
    }
}
$ownershipIssues = @($ownershipIssues | Select-Object -Unique)
if ($ledgerOk) {
    Assert-That '05d' 'ledger step column matches the shelf that defines the id' ($ownershipIssues.Count -eq 0) 'every C-xx registered under its defining shelf' ("mismatch: " + (Format-Issues $ownershipIssues))
}
else {
    Skip-That '05d' '_checkpoints.md empty or missing, step column not evaluated'
}

# ---------- 04b ledger tier values ----------
$allowedTiers = @('BLOCKED', 'WARN', 'COND')
$badTiers = @()
foreach ($row in $ledger) {
    if ($allowedTiers -notcontains $row.Tier) { $badTiers += ('{0}: "{1}"' -f $row.Id, $row.Tier) }
}
if ($ledgerOk) {
    Assert-That '04b' 'every ledger tier is BLOCKED / WARN / COND' ($badTiers.Count -eq 0) 'tier in {BLOCKED, WARN, COND}' ("illegal tier: " + (Format-Issues $badTiers))
}
else {
    Skip-That '04b' '_checkpoints.md empty or missing, tier values not evaluated'
}

# ---------- 06 no duplicates (shelf side and ledger side), contiguous ordering ----------
$dupShelf  = @(Get-DuplicateList $shelfIdBag)
$dupLedger = @(Get-DuplicateList $registeredIdsRaw)

Assert-That '06a' 'no duplicated checkpoint id inside the shelf set' ($dupShelf.Count -eq 0) 'each id defined exactly once across shelves' ($dupShelf -join ', ')
if ($ledgerOk) {
    Assert-That '06b' 'no duplicated checkpoint row in _checkpoints.md (before dedupe)' ($dupLedger.Count -eq 0) 'each id registered exactly once in the ledger' ($dupLedger -join ', ')
}
else {
    Skip-That '06b' '_checkpoints.md empty or missing, duplicate rows not evaluated'
}

# 06c compares the real row ORDER, not a sorted set: a shelf that lists
# C-25..C-01 backwards is broken even though its id set is perfect.
$uniqueSeq = @()
foreach ($id in $registeredIdsRaw) { if ($uniqueSeq -notcontains $id) { $uniqueSeq += $id } }
$seqIssues = @()
for ($i = 0; $i -lt $uniqueSeq.Count; $i++) {
    $want = ('C-{0:d2}' -f ($i + 1))
    if ($uniqueSeq[$i] -ne $want) {
        $seqIssues += ('row {0}: expected {1}, got {2}' -f ($i + 1), $want, $uniqueSeq[$i])
        if ($seqIssues.Count -ge 5) { break }
    }
}
if ($ledgerOk) {
    Assert-That '06c' 'numbering is contiguous and in order from C-01' ($seqIssues.Count -eq 0 -and $uniqueSeq.Count -gt 0) 'C-01..C-<n> in ledger row order' ("out of order: " + (Format-Issues $seqIssues))
}
else {
    Skip-That '06c' '_checkpoints.md empty or missing, row order not evaluated'
}

# ---------- 07 artifact slots are shape-identical to real dist ----------
$slotDist = Join-Path $Icm 'artifacts\release\dist'
Assert-That '07a' 'artifact slot directory exists' (Test-Path -LiteralPath $slotDist) 'icm\artifacts\release\dist' $slotDist

if (Test-Path -LiteralPath $slotDist) {
    $slotExe = @(Get-ChildItem -LiteralPath $slotDist -File -Filter *.exe | ForEach-Object { $_.Name } | Sort-Object)
    Assert-That '07b' 'artifact slots are not empty' ($slotExe.Count -gt 0) '>= 1 *.exe slot' "$($slotExe.Count) slots"

    $realDist = Join-Path $Root 'dist'
    if (Test-Path -LiteralPath $realDist) {
        $realExe = @(Get-ChildItem -LiteralPath $realDist -File -Filter *.exe | ForEach-Object { $_.Name } | Sort-Object)
        $shapeDiff = Compare-Object -ReferenceObject $realExe -DifferenceObject $slotExe
        Assert-That '07c' 'slot shape == real dist\*.exe shape' ($null -eq $shapeDiff) ('dist: ' + ($realExe -join ', ')) ('slots: ' + ($slotExe -join ', '))
    }
    else {
        Skip-That '07c' 'real dist\ not found, shape not compared'
    }
}
else {
    Skip-That '07b' 'artifact slot directory missing, slots not enumerated'
    Skip-That '07c' 'artifact slot directory missing, shape not compared'
}

# ---------- 08 evidence slots ----------
# Three separate questions, three separate reds:
#   08  are the six step folders there?
#   08b did somebody add a seventh folder (evidence filed where no shelf reads)?
#   08c are the files inside them shaped like evidence (name / id / line budget)?
$evidenceRoot    = Join-Path $Icm 'artifacts\release\evidence'
$evidenceSlotIds = @('00', '01', '02', '03', '04', '05')
$missingEvidence = @()
foreach ($s in $evidenceSlotIds) {
    if (-not (Test-Path -LiteralPath (Join-Path $evidenceRoot $s))) { $missingEvidence += $s }
}
Assert-That '08' 'evidence slots 00..05 exist' ($missingEvidence.Count -eq 0) 'six step folders' ("missing: " + (Format-Issues $missingEvidence))

if (-not (Test-Path -LiteralPath $evidenceRoot)) {
    Skip-That '08b' 'evidence root missing, stray folder not evaluated'
    Skip-That '08c' 'evidence root missing, evidence files not evaluated'
}
else {
    # 08b - a whitelist, not a "contains" test: evidence\06\ or evidence\tmp\
    # collects files that no shelf and no ledger row will ever point at.
    $strayEvidenceDirs = @()
    foreach ($d in (Get-ChildItem -LiteralPath $evidenceRoot -Directory)) {
        if ($evidenceSlotIds -notcontains $d.Name) { $strayEvidenceDirs += ($d.Name + '\') }
    }
    $strayEvidenceDirs = @($strayEvidenceDirs | Sort-Object)
    Assert-That '08b' 'no stray folder under evidence\ (only 00..05)' ($strayEvidenceDirs.Count -eq 0) ('exactly ' + ($evidenceSlotIds -join ', ')) ("stray: " + (Format-Issues $strayEvidenceDirs))

    # 08c - _shape.md section 2 fixes three rules: name C-xx-<short>.txt, the id
    # must be a registered checkpoint, and one file stays <= 40 lines (paste the
    # tail 20, not the whole log). .gitkeep is the only allowed non-evidence file.
    $evidenceIssues = @()
    $evidenceFiles  = 0
    foreach ($s in $evidenceSlotIds) {
        $dir = Join-Path $evidenceRoot $s
        if (-not (Test-Path -LiteralPath $dir)) { continue }
        foreach ($f in (Get-ChildItem -LiteralPath $dir -File)) {
            if ($f.Name -eq '.gitkeep') { continue }
            $evidenceFiles++
            $rel = ('evidence\{0}\{1}' -f $s, $f.Name)
            if ($f.Name -notmatch '^(C-\d{2})-[^\\/:*?"<>|]{1,40}\.txt$') {
                $evidenceIssues += ($rel + ': name must match C-xx-<short>.txt')
                continue
            }
            $cpId = $Matches[1]
            if ($registeredIds -notcontains $cpId) {
                $evidenceIssues += ($rel + ': ' + $cpId + ' is not a registered checkpoint')
            }
            $lineCount = @(Get-Content -LiteralPath $f.FullName -Encoding UTF8).Count
            if ($lineCount -gt 40) {
                $evidenceIssues += ($rel + ': ' + $lineCount + ' lines > 40')
            }
        }
    }
    $evidenceIssues = @($evidenceIssues | Select-Object -Unique)
    Assert-That '08c' 'evidence files are C-xx-<short>.txt, registered id, <= 40 lines' ($evidenceIssues.Count -eq 0) ("naming + registered id + <= 40 lines for " + $evidenceFiles + " evidence file(s)") ("violation: " + (Format-Issues $evidenceIssues))
}

# ---------- 09 every path cited by catalog must exist ----------
# 09a - inline (backticked) paths are extracted, not whitelisted: a ghost path
# added anywhere in catalog prose is caught even if nobody listed it before.
$inlineTokens = @(Get-InlinePathTokens $catalog)
$ghostPaths   = @()
foreach ($t in $inlineTokens) {
    # A citation rooted at a top-level entry is a claim about this workspace,
    # so it must resolve against the project root and nothing else. Letting it
    # fall back to a slot directory with the same leaf name would let a
    # deleted dist\ hide behind icm\artifacts\release\dist\.
    if (-not (Resolve-CitedPath -Token $t -Bases @($Root))) { $ghostPaths += $t }
}
if ($catalog) {
    Assert-That '09a' 'every inline path cited by catalog resolves on disk' ($ghostPaths.Count -eq 0) ("all " + $inlineTokens.Count + " inline paths resolve") ("ghost path: " + (Format-Issues $ghostPaths))
}
else {
    Skip-That '09a' 'catalog.md missing, inline paths not evaluated'
}

# 09b - the engine entry points must stay cited (deleting a citation is also rot).
$mustCite = @(
    'REM-GUI-src\build_csharp.ps1',
    'REM-GUI-src\tools\scan_catch.ps1',
    'REM-GUI-src\tools\e2e_test.ps1',
    'REM-GUI-src\tools\smoke_test.ps1',
    'REM-GUI-src\csharp\Program.cs',
    'REM-GUI-src\update.json',
    'dist\'
)
$notCited = @()
if ($catalog) {
    foreach ($rel in $mustCite) {
        if ($catalog -notmatch [regex]::Escape($rel)) { $notCited += $rel }
    }
}
if ($catalog) {
    Assert-That '09b' 'catalog still cites the 7 real entry points' ($notCited.Count -eq 0) 'engine / gates / version source / dist cited inline' ("citation removed: " + (Format-Issues $notCited))
}
else {
    Skip-That '09b' 'catalog.md missing, entry-point citations not evaluated'
}

# ---------- 10 slot rules documented ----------
$shapeDoc = Join-Path $Icm 'artifacts\_shape.md'
Assert-That '10' '_shape.md documents slot rules' (Test-Path -LiteralPath $shapeDoc) 'icm\artifacts\_shape.md' $shapeDoc

# ---------- summary ----------
# The counter is not decoration: it is the only place that proves the walk was
# complete. passed + failed + skipped must equal the roster, each id exactly once.
$accounted = $script:Passed + $script:Failed + $script:Skipped
$dropped   = @($script:AssertIds | Where-Object { $script:Recorded -notcontains $_ })
$unknown   = @($script:Recorded | Where-Object { $script:AssertIds -notcontains $_ })
$doubled   = @($script:Recorded | Group-Object | Where-Object { $_.Count -gt 1 } | ForEach-Object { $_.Name })
$balanced  = ($dropped.Count -eq 0 -and $unknown.Count -eq 0 -and $doubled.Count -eq 0 -and $accounted -eq $script:AssertIds.Count)

Write-Host ''
Write-Host ("== summary: passed={0} failed={1} skipped={2} total={3} checkpoints={4} ==" -f $script:Passed, $script:Failed, $script:Skipped, $script:AssertIds.Count, $registeredIds.Count)

if (-not $balanced) {
    Write-Host ("== STATS BROKEN: counted {0} of {1} asserts, a short-circuit dropped or doubled one ==" -f $accounted, $script:AssertIds.Count)
    if ($dropped.Count -gt 0) { Write-Host ('       never reported : ' + (Format-Issues $dropped)) }
    if ($unknown.Count -gt 0) { Write-Host ('       unknown id     : ' + (Format-Issues $unknown)) }
    if ($doubled.Count -gt 0) { Write-Host ('       reported twice : ' + (Format-Issues $doubled)) }
    Write-Host '== NOT WALKABLE: the summary cannot be trusted until every assert reports once =='
    exit 1
}
if ($script:Failed -gt 0) {
    Write-Host '== NOT WALKABLE: fix the failed asserts above, do not proceed to a release run =='
    exit 1
}
Write-Host '== WALKABLE: workspace skeleton is self-consistent =='
exit 0
