<#
.SYNOPSIS
  The PBI snapshot shared by submit-pbi.ps1 and factory-update-pbi\update-pbi.ps1. Dot-source it; it reads the work item only.

.DESCRIPTION
  Get-WorkItemJson    the work item JSON, from az boards work-item show or from a file (tests).
  Get-Field           one field of the work item as a string; a missing or null field is ''.
  Get-PbiSnapshotText the "# PBI <id>: ..." text that cfactory submit stores as the run's snapshot.
  update-pbi.ps1 compares a run's stored snapshot with this text, so it must stay byte for byte the same.
#>

function Get-WorkItemJson {
    param([int]$Id, [string]$WorkItemJsonFile, [string]$AzPath = 'az')

    $utf8 = New-Object System.Text.UTF8Encoding($false)
    if ($WorkItemJsonFile) {
        return [System.IO.File]::ReadAllText($WorkItemJsonFile, $utf8)
    }

    # Decode az output as UTF-8 (Windows PowerShell 5.1 would use the console code page).
    # A missing console (no attached stdout, for example) must not stop the script: the encoding set is best effort.
    $savedEncoding = $null
    try { $savedEncoding = [Console]::OutputEncoding } catch { }
    $savedPython = $env:PYTHONIOENCODING
    $savedPreference = $ErrorActionPreference
    $errorFile = [System.IO.Path]::GetTempFileName()
    try {
        try { [Console]::OutputEncoding = $utf8 } catch { }
        $env:PYTHONIOENCODING = 'utf-8'
        $ErrorActionPreference = 'Continue'
        $lines = & $AzPath boards work-item show --id $Id --output json 2> $errorFile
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

function Get-PbiSnapshotText {
    param([int]$Id, $WorkItem)
    $fields = $WorkItem.fields
    $title = Get-Field $fields 'System.Title'
    $type = Get-Field $fields 'System.WorkItemType'
    $description = Get-Field $fields 'System.Description'
    $criteria = Get-Field $fields 'Microsoft.VSTS.Common.AcceptanceCriteria'

    return "# PBI ${Id}: $title`n" +
        "Type: $type`n" +
        "`n" +
        "## Description`n" +
        "$description`n" +
        "`n" +
        "## Acceptance Criteria`n" +
        "$criteria`n"
}
