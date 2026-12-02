# Dependency-free smoke tests. Run with powershell.exe or pwsh -NoProfile -File this-file.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '../Configure-Factory.ps1'
. $scriptPath -LibraryOnly
function Assert($Condition, $Message) { if (-not $Condition) { throw $Message } }
Assert ((Get-GitHubSlug 'https://github.com/owner/repo.git') -eq 'owner/repo') 'HTTPS slug'
Assert ((Get-GitHubSlug 'git@github.com:owner/repo.git') -eq 'owner/repo') 'SSH slug'
Assert ((Get-GitHubSlug 'https://github.com.evil/owner/repo') -eq '') 'Reject non-GitHub host'
$root = Join-Path ([IO.Path]::GetTempPath()) ('cfactory-wizard-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
try {
    $path = Join-Path $root 'config.json'
    $original = '{"unknown":{"keep":true},"repos":{"other":{"path":"C:/other"}}}'
    [IO.File]::WriteAllText($path, $original)
    $config = $original | ConvertFrom-Json
    Set-Setting $config 'agentBackend' 'pi'
    Save-FactoryConfig $path $config $original
    $saved = [IO.File]::ReadAllText($path) | ConvertFrom-Json
    Assert $saved.unknown.keep 'Unknown setting preserved'
    Assert ($saved.repos.other.path -eq 'C:/other') 'Other repository preserved'
    $backups = @(Get-ChildItem $root -Filter '*.bak-*')
    Assert ($backups.Count -eq 1) 'Backup created'
    Assert ([IO.File]::ReadAllText($backups[0].FullName) -ceq $original) 'Exact backup contents'
    $rejected = $false
    try { Save-FactoryConfig $path $config $original } catch { $rejected = $true }
    Assert $rejected 'Concurrent edit rejected'

    # Drive the real wizard against a disposable config and an actual Git clone.
    $clone = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
    function global:Read-Host { param($Prompt); if ($global:answers.Count -eq 0) { throw "Unexpected prompt: $Prompt" }; return $global:answers.Dequeue() }
    foreach ($confirm in @('n', 'y')) {
        $wizardPath = Join-Path $root "wizard-$confirm.json"
        [IO.File]::WriteAllText($wizardPath, $original)
        $global:answers = New-Object 'System.Collections.Generic.Queue[string]'
        foreach ($answer in @('example', $clone, 'github', 'owner/repo', 'main', 'y', 'y', 'y', 'n', 'n', 'n', 'n', $confirm)) { $global:answers.Enqueue($answer) }
        & $scriptPath -ConfigPath $wizardPath
        Assert ($global:answers.Count -eq 0) 'All prompts consumed'
        $text = [IO.File]::ReadAllText($wizardPath)
        if ($confirm -eq 'n') { Assert ($text -ceq $original) 'Cancellation changes nothing' }
        else {
            $result = $text | ConvertFrom-Json
            Assert ($result.repos.example.githubRepository -eq 'owner/repo') 'Wizard saved GitHub configuration'
            Assert $result.unknown.keep 'Wizard preserves unrelated settings'
        }
    }
    $rolePath = Join-Path $root 'roles.json'
    $global:answers = New-Object 'System.Collections.Generic.Queue[string]'
    foreach ($answer in @('example', $clone, 'github', 'owner/repo', 'main', 'y', 'y', 'y', 'n', 'n', 'n', 'y', 'pi', 'custom-default', 'custom-summary', 'custom-investigate', 'custom-implement', 'custom-review', 'y')) { $global:answers.Enqueue($answer) }
    & $scriptPath -ConfigPath $rolePath
    $roles = [IO.File]::ReadAllText($rolePath) | ConvertFrom-Json
    Assert ($roles.agentBackend -eq 'pi') 'Factory backend selected'
    Assert ($roles.pi.defaultModel -eq 'custom-default') 'Custom Pi default'
    foreach ($role in @('summarise', 'investigate', 'implement', 'review')) { Assert ([bool]$roles.pi.models.$role) "Role model saved: $role" }
    Assert ($global:answers.Count -eq 0) 'Role prompts consumed'
    Write-Host 'All configuration wizard tests passed.'
} finally {
    Remove-Item Function:\Read-Host -ErrorAction SilentlyContinue
    Remove-Variable answers -Scope Global -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $root -Recurse -Force
}
