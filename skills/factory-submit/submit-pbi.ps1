<#
.SYNOPSIS
  Submits one Azure DevOps PBI to the local cFactory. Reads the work item only; never changes it.

.DESCRIPTION
  Gets the work item JSON (az boards work-item show), writes a snapshot file in the temp folder
  (UTF-8 without BOM, field contents exactly as returned), then runs: cfactory submit --pbi <id> --snapshot-file <path>
  With -Repo, the call also gets: --repo <name>
  cfactory's output and exit code are passed through unchanged.

.PARAMETER Id
  The PBI number.

.PARAMETER WorkItemJsonFile
  Read the work item JSON from this file instead of calling az (used by tests).

.PARAMETER Repo
  The name of a configured repository. The run then implements the PBI in a worktree of that repository.
  Without it the run only summarises the PBI.

.PARAMETER CFactoryPath
  The cfactory executable. Default: cfactory on PATH.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][int]$Id,
    [string]$WorkItemJsonFile,
    [string]$Repo,
    [string]$CFactoryPath = 'cfactory'
)

$ErrorActionPreference = 'Stop'

# Checked here, not with ValidatePattern, so the message is the same in Windows PowerShell 5.1 and pwsh.
# An omitted -Repo is $null and passes. The pattern keeps the name one safe argument (no quote, space or leading dash).
if ($PSBoundParameters.ContainsKey('Repo') -and $Repo -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') {
    [Console]::Error.WriteLine('The repository name may only contain letters, digits, ".", "_" and "-", and must start with a letter or digit.')
    exit 1
}
$utf8 = New-Object System.Text.UTF8Encoding($false)

. (Join-Path $PSScriptRoot 'pbi-snapshot.ps1')

$json = Get-WorkItemJson -Id $Id -WorkItemJsonFile $WorkItemJsonFile
try {
    $workItem = $json | ConvertFrom-Json
} catch {
    [Console]::Error.WriteLine("The work item response is not valid JSON: $($_.Exception.Message)")
    exit 1
}

$snapshot = Get-PbiSnapshotText -Id $Id -WorkItem $workItem

$snapshotPath = Join-Path ([System.IO.Path]::GetTempPath()) "cfactory-pbi-$Id.md"
[System.IO.File]::WriteAllText($snapshotPath, $snapshot, $utf8)

$exitCode = 0
try {
    $submitArguments = @('submit', '--pbi', $Id, '--snapshot-file', $snapshotPath)
    if ($Repo) { $submitArguments += @('--repo', $Repo) }
    & $CFactoryPath @submitArguments
    $exitCode = $LASTEXITCODE
} catch [System.Management.Automation.CommandNotFoundException] {
    [Console]::Error.WriteLine("cfactory was not found. Run install.ps1 and open a new terminal.")
    $exitCode = 1
} finally {
    Remove-Item -LiteralPath $snapshotPath -Force -ErrorAction SilentlyContinue
}
exit $exitCode
