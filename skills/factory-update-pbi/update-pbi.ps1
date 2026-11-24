<#
.SYNOPSIS
  Shows the acceptance criteria a cFactory run restated next to the PBI's current ones and, only with -Apply,
  writes them to the PBI. The only script in cFactory that changes Azure DevOps.

.DESCRIPTION
  1. Runs: cfactory proposal <Run> --out <temp file>. A failure is passed through with its exit code.
  2. Reads the work item (az boards work-item show) and builds its snapshot text the way submit-pbi.ps1 does.
     If it differs from the run's snapshot text the PBI changed after the run was submitted: nothing is written, exit 3.
  3. Refuses an empty criteria list, or one with a blank criterion (exit 1): the field is never replaced by an empty list.
  4. Prints the current and the proposed acceptance criteria, and the blocking gaps that are still open.
  5. Only with -Apply: az boards work-item update --id <id> --fields "Microsoft.VSTS.Common.AcceptanceCriteria=<html>"
     --discussion "Acceptance criteria updated from cFactory run <Run>." --output none
     Nothing else is written: no other field, no state, only that one comment. A command line longer than 8000
     characters is refused (exit 1) before az is started.
  An argument that cannot be passed on safely (for example a temp path with % ! or ^) stops the script (exit 1)
  before the program it is meant for is started.

.PARAMETER Run
  The cFactory run whose restated criteria are proposed.

.PARAMETER Apply
  Write the proposed criteria. Without it nothing is written.

.PARAMETER WorkItemJsonFile
  Read the work item JSON from this file instead of calling az boards work-item show (used by tests).

.PARAMETER CFactoryPath
  The cfactory executable. Default: cfactory on PATH.

.PARAMETER AzPath
  The az executable. Default: az on PATH.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][long]$Run,
    [switch]$Apply,
    [string]$WorkItemJsonFile,
    [string]$CFactoryPath = 'cfactory',
    [string]$AzPath = 'az'
)

$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)

$snapshotScript = Join-Path $PSScriptRoot '..\factory-submit\pbi-snapshot.ps1'
if (-not (Test-Path -LiteralPath $snapshotScript -PathType Leaf)) {
    [Console]::Error.WriteLine('The factory-submit skill was not found next to this one. Run install.ps1.')
    exit 1
}
. $snapshotScript

# The preview holds work item text, which is rarely ASCII only. Redirected (the skill, the tests), it is written as
# UTF-8 whatever the console code page is; in a console window it goes through the console as usual.
if ([Console]::IsOutputRedirected) {
    $script:Out = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
    $script:Out.AutoFlush = $true
} else {
    $script:Out = [Console]::Out
}

function Write-Line {
    param([string]$Text = '')
    $script:Out.WriteLine($Text)
}

function Stop-WithError {
    param([string]$Message, [int]$Code = 1)
    [Console]::Error.WriteLine($Message)
    exit $Code
}

function Find-Application {
    param([string]$Name)
    $command = Get-Command -Name $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $command) { return $null }
    return $command.Path
}

function Join-CommandLine {
    # Every argument goes in double quotes, so it reaches the program as exactly one argument, unchanged:
    # az is az.cmd, so the line passes through cmd.exe, which treats < > & | ( ) as operators outside quotes.
    # PowerShell's own call operator only adds quotes when an argument contains a space, so it is not used here.
    # Inside quotes only " % ! ^ a line break or a trailing \ could still change an argument; none of them can occur
    # (the criteria are entity-encoded, the rest is fixed text, numbers and a temp path), and one that does is refused.
    param([string[]]$Arguments)
    foreach ($argument in $Arguments) {
        if ($argument -match '["%!^\r\n]' -or $argument.EndsWith('\')) {
            throw "the argument $argument cannot be passed on safely"
        }
    }
    return (($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' ')
}

function New-CommandLine {
    # The arguments of a program as one quoted line (Join-CommandLine). One that cannot be passed on safely stops the
    # script with a message, before anything is started.
    param([string]$Path, [string[]]$Arguments)
    try {
        return Join-CommandLine $Arguments
    } catch {
        Stop-WithError "Cannot start ${Path}: $($_.Exception.Message). Nothing was written."
    }
}

function Invoke-Program {
    # Runs a program with an argument line from New-CommandLine and returns its exit code. Its stderr always goes
    # straight through; with -CaptureOutput its stdout is kept in $script:CapturedOutput instead of being printed.
    param([string]$Path, [string]$CommandLine, [switch]$CaptureOutput)
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $Path
    $startInfo.Arguments = $CommandLine
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = [bool]$CaptureOutput
    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        $script:CapturedOutput = ''
        if ($CaptureOutput) { $script:CapturedOutput = $process.StandardOutput.ReadToEnd() }
        $process.WaitForExit()
        return $process.ExitCode
    } finally {
        $process.Dispose()
    }
}

function ConvertTo-HtmlText {
    # Every character outside A-Z a-z 0-9, space and . , ; : ( ) / _ - becomes a decimal entity of its code point
    # (a character outside the BMP as one entity). What is left cannot be read as markup or by cmd.exe.
    param([string]$Text)
    $builder = New-Object System.Text.StringBuilder
    for ($i = 0; $i -lt $Text.Length; $i++) {
        $character = $Text[$i]
        $code = [int]$character
        $plain = ($code -ge 0x41 -and $code -le 0x5A) -or ($code -ge 0x61 -and $code -le 0x7A) -or
            ($code -ge 0x30 -and $code -le 0x39) -or (' .,;:()/_-'.IndexOf($character) -ge 0)
        if ($plain) {
            [void]$builder.Append($character)
            continue
        }
        if ([char]::IsHighSurrogate($character) -and $i + 1 -lt $Text.Length -and [char]::IsLowSurrogate($Text[$i + 1])) {
            $code = [char]::ConvertToUtf32($character, $Text[$i + 1])
            $i++
        }
        [void]$builder.Append('&#').Append($code.ToString([System.Globalization.CultureInfo]::InvariantCulture)).Append(';')
    }
    return $builder.ToString()
}

function Get-TextList {
    # A JSON array of strings as a string array; $null for anything else (a missing list is empty).
    param($Value)
    $items = @()
    if ($null -eq $Value) { return ,$items }
    foreach ($item in @($Value)) {
        if ($item -isnot [string]) { return $null }
        $items += $item
    }
    return ,$items
}

$cfactory = Find-Application $CFactoryPath
if ($null -eq $cfactory) {
    Stop-WithError 'cfactory was not found. Run install.ps1 and open a new terminal.'
}

$proposalPath = Join-Path ([System.IO.Path]::GetTempPath()) ("cfactory-proposal-$Run-" + [guid]::NewGuid().ToString('N') + '.json')
try {
    # 1. The proposal. cfactory's own success line is not shown; on a failure its output and exit code are passed through.
    $proposalLine = New-CommandLine -Path $cfactory -Arguments @('proposal', [string]$Run, '--out', $proposalPath)
    $cfactoryExit = Invoke-Program -Path $cfactory -CommandLine $proposalLine -CaptureOutput
    if ($cfactoryExit -ne 0) {
        if ($script:CapturedOutput) { $script:Out.Write($script:CapturedOutput) }
        exit $cfactoryExit
    }
    try {
        $proposal = [System.IO.File]::ReadAllText($proposalPath, $utf8) | ConvertFrom-Json
    } catch {
        Stop-WithError "The proposal of run #$Run could not be read: $($_.Exception.Message)"
    }
    $pbiId = 0
    $criteria = Get-TextList $proposal.criteria
    $blockingGaps = Get-TextList $proposal.blockingGaps
    if (-not [int]::TryParse([string]$proposal.pbiId, [ref]$pbiId) -or $pbiId -le 0 -or
        $proposal.snapshotText -isnot [string] -or $null -eq $criteria -or $null -eq $blockingGaps) {
        Stop-WithError "The proposal of run #$Run is not in the expected form. Nothing was written."
    }

    # 2. Stale check: the PBI's title, type, description and acceptance criteria must be what the run was given.
    $json = Get-WorkItemJson -Id $pbiId -WorkItemJsonFile $WorkItemJsonFile -AzPath $AzPath
    try {
        $workItem = $json | ConvertFrom-Json
    } catch {
        Stop-WithError "The work item response is not valid JSON: $($_.Exception.Message)"
    }
    $current = (Get-PbiSnapshotText -Id $pbiId -WorkItem $workItem).Replace("`r`n", "`n")
    $stored = ([string]$proposal.snapshotText).Replace("`r`n", "`n")
    if (-not [string]::Equals($current, $stored, [System.StringComparison]::Ordinal)) {
        Stop-WithError "PBI $pbiId changed after run #$Run was submitted. Nothing was written. Submit the PBI again." 3
    }

    # 3. The field is never replaced by an empty list.
    if ($criteria.Count -eq 0) {
        Stop-WithError "Run #$Run has no restated criteria. Nothing was written."
    }
    foreach ($criterion in $criteria) {
        if ([string]::IsNullOrWhiteSpace($criterion)) {
            Stop-WithError "Run #$Run has a blank criterion. Nothing was written."
        }
    }

    # 4. The preview.
    $currentCriteria = Get-Field $workItem.fields 'Microsoft.VSTS.Common.AcceptanceCriteria'
    if ([string]::IsNullOrWhiteSpace($currentCriteria)) { $currentCriteria = '(empty)' }
    Write-Line "PBI $pbiId, run #$Run"
    Write-Line
    Write-Line 'Current acceptance criteria:'
    Write-Line $currentCriteria
    Write-Line
    Write-Line 'Proposed acceptance criteria:'
    for ($i = 0; $i -lt $criteria.Count; $i++) {
        Write-Line ("{0}. {1}" -f ($i + 1), $criteria[$i])
    }
    Write-Line
    if ($blockingGaps.Count -gt 0) {
        Write-Line 'Still open, needs your own edit:'
        foreach ($gap in $blockingGaps) { Write-Line "- $gap" }
        Write-Line
    }
    if (-not $Apply) {
        Write-Line 'Nothing was written. Run again with -Apply to write this.'
        exit 0
    }

    # 5. The one write: the Acceptance Criteria field and one discussion comment.
    $az = Find-Application $AzPath
    if ($null -eq $az) {
        Stop-WithError 'az was not found. Install the Azure CLI, then run: az extension add --name azure-devops. Nothing was written.'
    }
    $html = '<ol>' + (($criteria | ForEach-Object { '<li>' + (ConvertTo-HtmlText $_) + '</li>' }) -join '') + '</ol>'
    $updateLine = New-CommandLine -Path $az -Arguments @(
        'boards', 'work-item', 'update', '--id', [string]$pbiId,
        '--fields', "Microsoft.VSTS.Common.AcceptanceCriteria=$html",
        '--discussion', "Acceptance criteria updated from cFactory run $Run.",
        '--output', 'none')
    # az is az.cmd: its line passes through cmd.exe, which cuts a line longer than 8191 characters. The complete line
    # is the quoted program path, a space and the arguments; past 8000 nothing is started.
    $lineLength = ('"' + $az + '" ' + $updateLine).Length
    if ($lineLength -gt 8000) {
        Stop-WithError "The acceptance criteria are too long to write in one az call ($lineLength characters, limit 8000). Nothing was written."
    }
    $azExit = Invoke-Program -Path $az -CommandLine $updateLine
    if ($azExit -ne 0) {
        Stop-WithError "az boards work-item update failed with exit code $azExit." $azExit
    }

    # 6.
    Write-Line "Wrote $($criteria.Count) acceptance criteria to PBI $pbiId and added a comment."
    exit 0
} finally {
    Remove-Item -LiteralPath $proposalPath -Force -ErrorAction SilentlyContinue
}
