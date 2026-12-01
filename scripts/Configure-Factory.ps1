<#
.SYNOPSIS
Interactive repository and factory-wide configuration wizard (PowerShell 5.1+).
.DESCRIPTION
Preserves unrelated settings, previews changes, backs up existing configuration,
and replaces it only after confirmation. Does not install backends or restart cFactory.
#>
[CmdletBinding()]
param(
    [string]$ConfigPath,
    [switch]$LibraryOnly
)
$ErrorActionPreference = 'Stop'

function Set-Setting($Object, [string]$Name, $Value) {
    $Object | Add-Member -MemberType NoteProperty -Name $Name -Value $Value -Force
}
function Read-Value([string]$Label, [string]$Default = '') {
    $answer = Read-Host "$Label [$Default]"
    if ([string]::IsNullOrWhiteSpace($answer)) { return $Default }
    return $answer.Trim()
}
function Read-Yes([string]$Label, [bool]$Default = $true) {
    $hint = if ($Default) { 'y' } else { 'n' }
    while ($true) {
        $answer = Read-Value "$Label (y/n)" $hint
        if ($answer -match '^(y|yes)$') { return $true }
        if ($answer -match '^(n|no)$') { return $false }
    }
}
function Select-Value([string]$Label, [string[]]$Values, [string]$Default) {
    Write-Host "`n$Label"
    for ($i = 0; $i -lt $Values.Count; $i++) { Write-Host "  $($i + 1). $($Values[$i])" }
    while ($true) {
        $answer = Read-Value 'Number or custom value' $Default
        $number = 0
        if ([int]::TryParse($answer, [ref]$number)) {
            if ($number -ge 1 -and $number -le $Values.Count) { return $Values[$number - 1] }
        } elseif ($answer) { return $answer }
    }
}
function Read-Choice([string]$Label, [string[]]$Values, [string]$Default) {
    do { $value = Select-Value $Label $Values $Default } until ($Values -contains $value)
    return $value
}
function Get-GitValue([string]$RepoPath, [string[]]$GitArgs) {
    $result = & git -C $RepoPath @GitArgs 2>$null
    if ($LASTEXITCODE -eq 0) { return ($result -join "`n").Trim() }
    return ''
}
function Get-GitHubSlug([string]$Remote) {
    if ($Remote -match '^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([^/\s]+/[^/\s]+?)(?:\.git)?/?$') {
        return $Matches[1]
    }
    return ''
}
function Get-ModelChoices([string]$Backend, $Config, [string]$StateDirectory) {
    if ($Backend -eq 'claude-code') { return @('haiku', 'sonnet', 'opus') }
    $models = @()
    $worker = Join-Path $StateDirectory 'pi/worker'
    $node = if ($Config.pi.nodePath) { $Config.pi.nodePath } else { 'node' }
    if (Test-Path -LiteralPath $worker) {
        Push-Location -LiteralPath $worker
        try {
            # Query the pinned worker catalog, not a hard-coded list of OpenAI model IDs.
            $output = 'import { ModelRuntime } from "@earendil-works/pi-coding-agent"; const runtime = await ModelRuntime.create({ credentials: { async read() {}, async list() { return []; } }, modelsPath: null, refreshOnCreate: false }); console.log(JSON.stringify(runtime.getModels("openai").map(m => m.id)));' | & $node --input-type=module 2>$null
            if ($LASTEXITCODE -eq 0) { $models = @($output | ConvertFrom-Json | ForEach-Object { $_ }) }
        } catch { Write-Host 'Could not read the local Pi catalog; using configured models and custom input.' }
        finally { Pop-Location }
    }
    if ($Config.pi.defaultModel) { $models += $Config.pi.defaultModel }
    if ($Config.pi.models) { $models += @($Config.pi.models.PSObject.Properties | ForEach-Object { $_.Value }) }
    return @($models | Where-Object { $_ } | Sort-Object -Unique)
}
function Save-FactoryConfig([string]$Path, $Config, $Original) {
    $current = if (Test-Path -LiteralPath $Path) { [IO.File]::ReadAllText($Path) } else { $null }
    if ($current -cne $Original) { throw 'Configuration changed during the wizard. Nothing saved; run it again.' }
    $json = $Config | ConvertTo-Json -Depth 100
    $null = $json | ConvertFrom-Json
    $directory = Split-Path -Parent $Path
    $null = [IO.Directory]::CreateDirectory($directory)
    $temp = Join-Path $directory ([IO.Path]::GetRandomFileName())
    try {
        [IO.File]::WriteAllText($temp, $json + [Environment]::NewLine, (New-Object Text.UTF8Encoding($false)))
        if (Test-Path -LiteralPath $Path) {
            $backup = "$Path.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$([guid]::NewGuid().ToString('N').Substring(0,8))"
            [IO.File]::Replace($temp, $Path, $backup)
            Write-Host "Backup: $backup"
        } else { [IO.File]::Move($temp, $Path) }
    } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp } }
}

if ($LibraryOnly) { return }
if (-not $ConfigPath) {
    $state = if ($env:CFACTORY_HOME) { $env:CFACTORY_HOME } else { Join-Path $env:LOCALAPPDATA 'cFactory' }
    $ConfigPath = Join-Path $state 'config.json'
}
$ConfigPath = [IO.Path]::GetFullPath($ConfigPath)
$original = if (Test-Path -LiteralPath $ConfigPath) { [IO.File]::ReadAllText($ConfigPath) } else { $null }
$config = if ($null -ne $original) { $original | ConvertFrom-Json } else { [pscustomobject]@{} }
if (-not $config.repos) { Set-Setting $config 'repos' ([pscustomobject]@{}) }
Write-Host "Configuration: $ConfigPath"
Write-Host 'No running factory or existing run will be changed. Ctrl+C cancels before saving.'
Write-Host ('Existing repositories: ' + ($config.repos.PSObject.Properties.Name -join ', '))
$name = Read-Value 'Repository name (existing name to edit)' (Split-Path -Leaf (Get-Location).Path)
if ($name -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') { throw 'Use letters, numbers, dots, underscores or hyphens for the repository name.' }
$repo = $config.repos.$name
if (-not $repo) { $repo = [pscustomobject]@{} }
$defaultPath = if ($repo.path) { $repo.path } else { (Get-Location).Path }
$repoPath = [IO.Path]::GetFullPath((Read-Value 'Local Git clone path' $defaultPath))
if (-not (Test-Path -LiteralPath $repoPath -PathType Container)) { throw 'Repository directory does not exist.' }
if ((Get-GitValue $repoPath @('rev-parse', '--is-inside-work-tree')) -ne 'true') { throw 'Not a Git working tree.' }
Set-Setting $repo 'path' $repoPath
$remote = Get-GitValue $repoPath @('remote', 'get-url', '--push', 'origin')
$slug = Get-GitHubSlug $remote
$hostingDefault = if ($repo.hostingProvider) { $repo.hostingProvider } elseif ($slug) { 'github' } elseif ($config.hostingProvider) { $config.hostingProvider } else { 'azure-devops' }
$hosting = Read-Choice 'Repository hosting' @('github', 'azure-devops') $hostingDefault
Set-Setting $repo 'hostingProvider' $hosting
if ($hosting -eq 'github') {
    if ($repo.githubRepository) { $slug = $repo.githubRepository }
    $slug = Read-Value 'GitHub owner/repository (github.com only)' $slug
    if ($slug -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw 'Expected owner/repository.' }
    Set-Setting $repo 'githubRepository' $slug
}
$branch = if ($repo.baseBranch) { $repo.baseBranch } else { (Get-GitValue $repoPath @('symbolic-ref', '--short', 'refs/remotes/origin/HEAD')) -replace '^origin/', '' }
if (-not $branch) { $branch = 'main' }
$branch = Read-Value 'Base branch' $branch
& git check-ref-format --branch $branch *> $null
if ($LASTEXITCODE -ne 0) { throw 'Invalid base branch name.' }
Set-Setting $repo 'baseBranch' $branch
foreach ($setting in @('investigate', 'review', 'selfVerify')) {
    $default = if ($null -ne $repo.$setting) { [bool]$repo.$setting } else { $true }
    Set-Setting $repo $setting (Read-Yes "Enable $setting" $default)
}
Write-Host 'Pi has no shell tools: cFactory still executes verification; selfVerify applies to Claude only.'
if (Read-Yes 'Configure verification commands? (otherwise preserve existing)' $false) {
    $preset = Read-Choice 'Verification preset (replaces existing commands)' @('dotnet', 'npm', 'custom', 'none') 'dotnet'
    $commands = @()
    if ($preset -eq 'dotnet') {
        $target = Read-Value 'Solution/project path relative to clone (blank for auto-discovery)' ''
        foreach ($operation in @('build', 'test')) {
            $arguments = @($operation)
            if ($target) { $arguments += $target }
            $arguments += @('--nologo', '-nodeReuse:false', '-p:UseSharedCompilation=false')
            $commands += [pscustomobject]@{ name = $operation; command = 'dotnet'; args = $arguments; timeoutMinutes = 30 }
        }
    } elseif ($preset -eq 'npm') {
        Write-Host 'npm.cmd is used on Windows; scripts must already exist in package.json. Dependencies must be installed separately.'
        foreach ($operation in @('build', 'test')) {
            $commands += [pscustomobject]@{ name = $operation; command = 'npm.cmd'; args = @('run', $operation); timeoutMinutes = 30 }
        }
    } elseif ($preset -eq 'custom') {
        do {
            $commandName = Read-Value 'Command label' 'verify'
            $executable = Read-Value 'Executable (no shell expression)' ''
            if (-not $executable) { throw 'Executable is required.' }
            $argumentJson = Read-Value 'Arguments as JSON array, e.g. ["build"]' '[]'
            if (-not $argumentJson.StartsWith('[')) { throw 'Arguments must be a JSON array.' }
            $arguments = @($argumentJson | ConvertFrom-Json | ForEach-Object { $_ })
            foreach ($argument in $arguments) { if ($argument -isnot [string]) { throw 'Every argument must be a string.' } }
            $minutes = 0
            if (-not [int]::TryParse((Read-Value 'Timeout minutes' '30'), [ref]$minutes) -or $minutes -lt 1) { throw 'Timeout must be a positive integer.' }
            $commands += [pscustomobject]@{ name = $commandName; command = $executable; args = $arguments; timeoutMinutes = $minutes }
        } while (Read-Yes 'Add another verification command?' $false)
    }
    Set-Setting $repo 'verify' @($commands)
}
if (Read-Yes 'Choose review panel members? (otherwise preserve existing/all enabled)' $false) {
    Write-Host ('Configured reviewers: ' + ($config.reviewers.name -join ', '))
    $names = Read-Value 'Reviewer names separated by commas (blank = all enabled)' ''
    $selected = if ($names) { @($names.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ }) } else { $null }
    $known = if ($null -ne $config.reviewers) { @($config.reviewers.name) } else { @('acceptance') }
    foreach ($reviewer in $selected) { if ($known -notcontains $reviewer) { throw "Unknown reviewer: $reviewer" } }
    Set-Setting $repo 'reviewers' $selected
}
if (Read-Yes 'Edit external dependencies? (otherwise preserve existing)' $false) {
    $dependencies = @()
    while (Read-Yes 'Add an external dependency?' $false) {
        $dependencyName = Read-Value 'Dependency name' ''
        if (-not $dependencyName) { throw 'Dependency name is required.' }
        $dependencies += [pscustomobject]@{ name = $dependencyName; description = (Read-Value 'Description' '') }
    }
    Set-Setting $repo 'externalDependencies' @($dependencies)
}
Set-Setting $config.repos $name $repo
if (Read-Yes 'Edit FACTORY-WIDE backend and models? Affects ALL repositories' $false) {
    Write-Host 'Backend changes require finishing/stopping unfinished runs on their original backend first.'
    $backendDefault = if ($config.agentBackend) { $config.agentBackend } else { 'claude-code' }
    $backend = Read-Choice 'Factory backend' @('claude-code', 'pi') $backendDefault
    Set-Setting $config 'agentBackend' $backend
    $choices = @(Get-ModelChoices $backend $config (Split-Path -Parent $ConfigPath))
    if ($backend -eq 'pi') {
        if (-not $config.pi) { Set-Setting $config 'pi' ([pscustomobject]@{}) }
        $defaultModel = Select-Value 'Default Pi OpenAI model (catalog does not guarantee account access)' $choices $config.pi.defaultModel
        if ($defaultModel -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$') { throw 'Use an OpenAI model ID without provider prefix or spaces.' }
        Set-Setting $config.pi 'defaultModel' $defaultModel
        $modelOwner = $config.pi
    } else { $modelOwner = $config; $defaultModel = 'sonnet' }
    if (-not $modelOwner.models) { Set-Setting $modelOwner 'models' ([pscustomobject]@{}) }
    foreach ($role in @('summarise', 'investigate', 'implement', 'review')) {
        $default = if ($modelOwner.models.$role) { $modelOwner.models.$role } else { $defaultModel }
        $model = Select-Value "Model for $role" $choices $default
        if ($model -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$') { throw 'Use a model ID without provider prefix or spaces.' }
        Set-Setting $modelOwner.models $role $model
    }
    Write-Host 'Existing per-reviewer model overrides are preserved and may override the review model.'
    Write-Host 'Backend installation and authentication are separate; see README.md.'
}
Write-Host "`nProposed repository settings:"
$repo | ConvertTo-Json -Depth 100 | Write-Host
Write-Host "`nFull line-by-line change preview (may contain private existing configuration; do not share):"
$proposed = $config | ConvertTo-Json -Depth 100
$before = if ($original) { $original } else { '{}' }
Compare-Object -ReferenceObject @($before -split '\r?\n') -DifferenceObject @($proposed -split '\r?\n') | Format-Table -AutoSize | Out-Host
if (-not (Read-Yes 'Save these changes?' $false)) { Write-Host 'Cancelled. Nothing saved.'; return }
Save-FactoryConfig $ConfigPath $config $original
Write-Host "Saved: $ConfigPath"
Write-Host 'Restart cFactory when safe to apply. Existing runs retain their original hosting/backend.'
