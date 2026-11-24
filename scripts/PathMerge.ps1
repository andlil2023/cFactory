# Pure PATH helpers for install.ps1. ASCII only; no registry access here.

function Merge-PathEntry {
    <#
    .SYNOPSIS
      Returns the raw user PATH with $BinDir appended, or $null when it is already listed.
    .DESCRIPTION
      $RawPath must be the unexpanded registry value (may contain %VAR% references); existing entries are kept
      exactly as they are. Entries are compared in their expanded form, ignoring case and trailing backslashes.
    #>
    param(
        [AllowNull()][AllowEmptyString()][string]$RawPath,
        [Parameter(Mandatory = $true)][string]$BinDir
    )

    $wanted = [Environment]::ExpandEnvironmentVariables($BinDir).Trim().TrimEnd('\')
    if (-not [string]::IsNullOrEmpty($RawPath)) {
        foreach ($entry in $RawPath.Split(';')) {
            $expanded = [Environment]::ExpandEnvironmentVariables($entry).Trim().Trim('"').TrimEnd('\')
            if ($expanded.Length -gt 0 -and $expanded -ieq $wanted) {
                return $null
            }
        }
    }
    $existing = ''
    if (-not [string]::IsNullOrEmpty($RawPath)) { $existing = $RawPath.TrimEnd(';') }
    if ($existing.Length -eq 0) { return $BinDir }
    return $existing + ';' + $BinDir
}
