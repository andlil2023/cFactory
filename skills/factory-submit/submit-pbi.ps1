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

function Get-WorkItemJson {
    if ($WorkItemJsonFile) {
        return [System.IO.File]::ReadAllText($WorkItemJsonFile, $utf8)
    }

    # Decode az output as UTF-8 (Windows PowerShell 5.1 would use the console code page).
    # A missing console (no attached stdout, for example) must not stop the submit: the encoding set is best effort.
    $savedEncoding = $null
    try { $savedEncoding = [Console]::OutputEncoding } catch { }
    $savedPython = $env:PYTHONIOENCODING
    $savedPreference = $ErrorActionPreference
    $errorFile = [System.IO.Path]::GetTempFileName()
    try {
        try { [Console]::OutputEncoding = $utf8 } catch { }
        $env:PYTHONIOENCODING = 'utf-8'
        $ErrorActionPreference = 'Continue'
        $lines = & az boards work-item show --id $Id --output json 2> $errorFile
        $azExit = $LASTEXITCODE
        $ErrorActionPreference = $savedPreference
        if ($azExit -ne 0) {
            $message = [System.IO.File]::ReadAllText($errorFile, $utf8).Trim()
            if (-not $message) { $message = "az exited with code $azExit" }
            [Console]::Error.WriteLine($message)
            exit 1
        }
        return ($lines -join "`n")
    } catch {
        $ErrorActionPreference = $savedPreference
        [Console]::Error.WriteLine("Could not run az: $($_.Exception.Message)")
        exit 1
    } finally {
        if ($null -ne $savedEncoding) {
            try { [Console]::OutputEncoding = $savedEncoding } catch { }
        }
        $env:PYTHONIOENCODING = $savedPython
        Remove-Item -LiteralPath $errorFile -Force -ErrorAction SilentlyContinue
    }
}

function Get-Field {
    param($Fields, [string]$Name)
    $value = $null
    if ($null -ne $Fields) {
        $property = $Fields.PSObject.Properties[$Name]
        if ($null -ne $property) { $value = $property.Value }
    }
    if ($null -eq $value) { return '' }
    return [string]$value
}

$json = Get-WorkItemJson
try {
    $workItem = $json | ConvertFrom-Json
} catch {
    [Console]::Error.WriteLine("The work item response is not valid JSON: $($_.Exception.Message)")
    exit 1
}

$fields = $workItem.fields
$title = Get-Field $fields 'System.Title'
$type = Get-Field $fields 'System.WorkItemType'
$description = Get-Field $fields 'System.Description'
$criteria = Get-Field $fields 'Microsoft.VSTS.Common.AcceptanceCriteria'

$snapshot = "# PBI ${Id}: $title`n" +
    "Type: $type`n" +
    "`n" +
    "## Description`n" +
    "$description`n" +
    "`n" +
    "## Acceptance Criteria`n" +
    "$criteria`n"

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
