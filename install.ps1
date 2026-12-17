<#
.SYNOPSIS
  Installs or upgrades cFactory for the current user. Needs no admin rights.

.DESCRIPTION
  Checks prerequisites for the selected backend, publishes cfactory.exe to <state dir>\bin, adds that folder to the user PATH,
  builds the dashboard image, installs the selected backend's skills, and writes config.json if none exists.
  Existing factory.db and config.json are never touched.
  The state dir is %LOCALAPPDATA%\cFactory, or the folder named by the CFACTORY_HOME environment variable.

.PARAMETER CheckOnly
  Check prerequisites and change nothing. Exit code 1 if a required prerequisite is missing.

.PARAMETER SkipImage
  Do not build the dashboard image (and do not need podman).

.PARAMETER SkipPrereqChecks
  Do not run the prerequisite checks (used by tests; it avoids a real model call).

.PARAMETER SkillsDir
  Where Claude Code skills live. Default: $HOME\.claude\skills

.PARAMETER Backend
  Prepares claude-code or pi. Defaults to agentBackend in config.json, or claude-code for a new install.
  This switch does not change an existing config.json.

.PARAMETER PiModel
  OpenAI model ID for a new Pi config. Required for a fresh Pi install, not for upgrades or CheckOnly.

.PARAMETER PiSkillsDir
  Where interactive Pi skills live. Defaults to PI_CODING_AGENT_DIR\skills or $HOME\.pi\agent\skills.

.PARAMETER NoPathUpdate
  Do not change the user PATH.
#>
[CmdletBinding()]
param(
    [switch]$CheckOnly,
    [switch]$SkipImage,
    [switch]$SkipPrereqChecks,
    [string]$SkillsDir = (Join-Path $HOME '.claude\skills'),
    [ValidateSet('claude-code', 'pi')][string]$Backend,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$')][string]$PiModel,
    [string]$PiSkillsDir,
    [switch]$NoPathUpdate
)

$ErrorActionPreference = 'Stop'

$RepoRoot = $PSScriptRoot
$ImageName = 'cfactory-dashboard:local'
$ContainerName = 'cfactory-dashboard'
$StateDir = $env:CFACTORY_HOME
if ([string]::IsNullOrEmpty($StateDir)) {
    $StateDir = Join-Path $env:LOCALAPPDATA 'cFactory'
}
$BinDir = Join-Path $StateDir 'bin'
$ConfigPath = Join-Path $StateDir 'config.json'
$PiWorkerDir = Join-Path $StateDir 'pi\worker'
$PiAgentDir = Join-Path $StateDir 'pi\agent'
$ExistingConfig = $null
if (Test-Path -LiteralPath $ConfigPath) {
    try { $ExistingConfig = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json }
    catch {
        Write-Host "[failed] Invalid config.json at $ConfigPath. Fix it before installing."
        exit 1
    }
}
if (-not $Backend) {
    $Backend = if ($ExistingConfig -and $null -ne $ExistingConfig.agentBackend) { $ExistingConfig.agentBackend } else { 'claude-code' }
}
if ($Backend -cnotin 'claude-code', 'pi') {
    Write-Host '[failed] agentBackend must be "claude-code" or "pi".'
    exit 1
}
if ($Backend -eq 'pi' -and -not (Test-Path -LiteralPath $ConfigPath) -and -not $CheckOnly -and -not $PiModel) {
    Write-Host '[failed] Provide -PiModel <openai-model-id> for a new Pi install.'
    exit 1
}
if (-not $PiSkillsDir) {
    $InteractivePiDir = if ($env:PI_CODING_AGENT_DIR) { $env:PI_CODING_AGENT_DIR } else { Join-Path $HOME '.pi\agent' }
    $PiSkillsDir = Join-Path $InteractivePiDir 'skills'
}

$script:RequiredMissing = $false

. (Join-Path $RepoRoot 'scripts\PathMerge.ps1')

function Write-Check {
    param([string]$Status, [string]$Name, [string]$Detail)
    Write-Host ('[{0}] {1}: {2}' -f $Status, $Name, $Detail)
}

function Write-Missing {
    param([string]$Name, [string]$Detail, [string]$Hint, [switch]$WarningOnly)
    $status = 'missing'
    if ($WarningOnly) { $status = 'warn' }
    Write-Check $status $Name $Detail
    Write-Host ('        Fix: {0}' -f $Hint)
    if (-not $WarningOnly) { $script:RequiredMissing = $true }
}

function Test-Dotnet {
    try {
        $sdks = & dotnet --list-sdks
        if ($LASTEXITCODE -eq 0 -and ($sdks | Where-Object { $_ -match '^10\.' })) {
            Write-Check 'ok' 'dotnet' '.NET SDK 10 found'
            return
        }
    } catch {
        # fall through to the missing report
    }
    Write-Missing 'dotnet' '.NET SDK 10 not found' 'Install the .NET 10 SDK from https://dotnet.microsoft.com/download'
}

function Test-Git {
    $found = $false
    try {
        & git --version | Out-Null
        $found = ($LASTEXITCODE -eq 0)
    } catch {
        $found = $false
    }
    if ($found) {
        Write-Check 'ok' 'git' 'git found'
    } else {
        Write-Missing 'git' 'git not found on PATH' 'Install Git for Windows (https://git-scm.com)'
    }
}

function Test-Podman {
    $found = $false
    try {
        & podman --version | Out-Null
        $found = ($LASTEXITCODE -eq 0)
    } catch {
        $found = $false
    }
    if (-not $found) {
        Write-Missing 'podman' 'podman not found on PATH' 'Install Podman (https://podman.io) and run: podman machine init'
        return
    }
    $running = $false
    try {
        & podman info 2>$null | Out-Null
        $running = ($LASTEXITCODE -eq 0)
    } catch {
        $running = $false
    }
    if ($running) {
        Write-Check 'ok' 'podman' 'podman found and the podman machine is running'
    } else {
        Write-Missing 'podman' 'podman found but the podman machine is not running' 'Run: podman machine start'
    }
}

function Test-Claude {
    $command = Get-Command 'claude' -ErrorAction SilentlyContinue
    if (-not $command) {
        Write-Missing 'claude' 'claude not found on PATH' 'Install Claude Code (https://claude.com/claude-code) and make sure claude is on PATH'
        return
    }
    # One-word prompt, cheapest model, same isolation as the factory's agents. Empty strings are real arguments,
    # so the command line is built by hand: Windows PowerShell 5.1 drops empty-string arguments.
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $command.Source
    $startInfo.Arguments = '-p --model haiku --safe-mode --setting-sources "" --tools "" --strict-mcp-config --disable-slash-commands --no-session-persistence'
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.CreateNoWindow = $true
    $ok = $false
    try {
        $process = [System.Diagnostics.Process]::Start($startInfo)
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Write('Reply with the single word: ready')
        $process.StandardInput.Close()
        if ($process.WaitForExit(120000)) {
            $process.WaitForExit()
            $ok = ($process.ExitCode -eq 0 -and $stdout.Result.Trim().Length -gt 0)
        } else {
            $process.Kill()
        }
    } catch {
        $ok = $false
    }
    if ($ok) {
        Write-Check 'ok' 'claude' 'claude found and logged in'
    } else {
        Write-Missing 'claude' 'claude found but a test call failed (not logged in?)' 'Run claude once interactively and log in with /login'
    }
}

function Get-NpmCommand {
    $command = Get-Command 'npm.cmd' -CommandType Application -ErrorAction SilentlyContinue
    if (-not $command) { $command = Get-Command 'npm' -CommandType Application -ErrorAction SilentlyContinue }
    return $command | Select-Object -First 1
}

function Test-PiRuntime {
    $node = 'node'
    if ($ExistingConfig -and $ExistingConfig.pi -and $ExistingConfig.pi.nodePath) { $node = $ExistingConfig.pi.nodePath }
    $version = $null
    try {
        $rawVersion = & $node --version 2>$null
        if ($LASTEXITCODE -eq 0 -and "$rawVersion" -match '^v(\d+\.\d+\.\d+)') { $version = [version]$Matches[1] }
    } catch {}
    if ($version -and $version -ge [version]'22.19.0') {
        Write-Check 'ok' 'node' "Node.js $version found"
    } else {
        Write-Missing 'node' 'Node.js 22.19 or newer was not found' 'Install Node.js (https://nodejs.org) and add it to PATH or set pi.nodePath'
    }
    if (Get-NpmCommand) {
        Write-Check 'ok' 'npm' 'npm found (installs the pinned Pi SDK)'
    } else {
        Write-Missing 'npm' 'npm not found' 'Install Node.js with npm and add it to PATH'
    }
}

function Test-AzureCli {
    $extension = $null
    try {
        $extension = & az extension list --query "[?name=='azure-devops'].name" --output tsv 2>$null
        if ($LASTEXITCODE -ne 0) { $extension = $null }
    } catch {
        $extension = $null
    }
    if ($extension) {
        Write-Check 'ok' 'az' 'az found with the azure-devops extension'
    } else {
        Write-Missing 'az' 'az or its azure-devops extension not found (needed for Azure DevOps work items and PRs)' 'Install the Azure CLI, then run: az extension add --name azure-devops' -WarningOnly
    }
}

function Test-GitHubCli {
    if (Get-Command 'gh' -CommandType Application -ErrorAction SilentlyContinue) {
        Write-Check 'ok' 'gh' 'GitHub CLI found'
    } else {
        Write-Missing 'gh' 'GitHub CLI not found (needed for GitHub issues and PRs)' 'Install GitHub CLI (https://cli.github.com), then run: gh auth login --hostname github.com' -WarningOnly
    }
}

function Get-HostingProviders {
    $default = if ($ExistingConfig -and $ExistingConfig.hostingProvider) { $ExistingConfig.hostingProvider } else { 'azure-devops' }
    $default
    if ($ExistingConfig -and $ExistingConfig.repos) {
        foreach ($entry in $ExistingConfig.repos.PSObject.Properties) {
            if ($entry.Value.hostingProvider) { $entry.Value.hostingProvider }
        }
    }
}

function Invoke-PrereqChecks {
    $providers = @(Get-HostingProviders)
    if ($SkipPrereqChecks) {
        $agentChecks = if ($Backend -eq 'pi') { @('node', 'npm') } else { @('claude') }
        $hostingChecks = @()
        if ($providers -contains 'azure-devops') { $hostingChecks += 'az' }
        if ($providers -contains 'github') { $hostingChecks += 'gh' }
        foreach ($name in (@('dotnet', 'git', 'podman') + $hostingChecks + $agentChecks)) {
            Write-Check 'skipped' $name 'prerequisite check skipped (-SkipPrereqChecks)'
        }
        return
    }
    Test-Dotnet
    Test-Git
    if ($SkipImage) {
        Write-Check 'skipped' 'podman' 'not needed with -SkipImage'
    } else {
        Test-Podman
    }
    if ($Backend -eq 'pi') { Test-PiRuntime } else { Test-Claude }
    if ($providers -contains 'azure-devops') { Test-AzureCli }
    if ($providers -contains 'github') { Test-GitHubCli }
}

function Send-EnvironmentChange {
    # Tell running programs (Explorer, new terminals) that the environment changed.
    if (-not ('CFactory.NativeMethods' -as [type])) {
        Add-Type -Namespace CFactory -Name NativeMethods -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern System.IntPtr SendMessageTimeout(System.IntPtr hWnd, uint Msg, System.UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out System.UIntPtr lpdwResult);
'@
    }
    $result = [System.UIntPtr]::Zero
    [void][CFactory.NativeMethods]::SendMessageTimeout([System.IntPtr]0xffff, 0x1A, [System.UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$result)
}

function Update-UserPath {
    # Read and write the raw registry value: the .NET environment API would expand %VAR% entries into literal paths.
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
    try {
        $raw = $key.GetValue('Path', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $kind = [Microsoft.Win32.RegistryValueKind]::ExpandString
        if ($null -ne $raw) { $kind = $key.GetValueKind('Path') }
        $merged = Merge-PathEntry -RawPath $raw -BinDir $BinDir
        if ($null -eq $merged) {
            Write-Host "[ok] $BinDir is already on the user PATH"
        } else {
            $key.SetValue('Path', $merged, $kind)
            try {
                Send-EnvironmentChange
            } catch {
                Write-Host "[warn] Could not notify running programs of the PATH change ($($_.Exception.Message)); open a new terminal or sign out and in."
            }
            Write-Host "[ok] Added $BinDir to the user PATH (open a new terminal to use cfactory)"
        }
    } finally {
        $key.Close()
    }
    $wanted = $BinDir.TrimEnd('\')
    if (-not (($env:Path).Split(';') | Where-Object { $_.TrimEnd('\') -ieq $wanted })) {
        $env:Path = $env:Path + ';' + $BinDir
    }
}

function Install-DashboardImage {
    $dashboardOut = Join-Path $RepoRoot 'artifacts\dashboard'
    Write-Host 'Publishing the dashboard...'
    & dotnet publish (Join-Path $RepoRoot 'src\CFactory.Dashboard') -c Release -o $dashboardOut --nologo -v minimal -nodeReuse:false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) {
        Write-Host '[failed] dotnet publish of the dashboard failed (see the output above).'
        exit 1
    }

    Write-Host "Building image $ImageName..."
    & podman build -t $ImageName -f (Join-Path $RepoRoot 'src\CFactory.Dashboard\Containerfile') $RepoRoot
    if ($LASTEXITCODE -ne 0) {
        Write-Host "[failed] podman build failed. The likely cause: the base image mcr.microsoft.com/dotnet/aspnet:10.0 could not be pulled. Check that the podman machine has network access (podman machine ssh -- curl -sI https://mcr.microsoft.com), or pull the image once on a network that works."
        exit 1
    }

    # The next 'cfactory start' recreates the container from the new image.
    & podman rm -f --ignore $ContainerName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Host "[failed] could not remove the old container $ContainerName."
        exit 1
    }
    Write-Host "[ok] Image $ImageName built; old container removed"
}

function Install-Skill {
    param([string]$Name)
    $source = Join-Path (Join-Path $RepoRoot 'skills') $Name
    $target = Join-Path $SkillsDir $Name
    if (Test-Path -LiteralPath $target) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
    New-Item -ItemType Directory -Path $SkillsDir -Force | Out-Null
    Copy-Item -LiteralPath $source -Destination $target -Recurse
    Write-Host "[ok] Skill installed to $target"
}

function Install-PiWorker {
    $npm = Get-NpmCommand
    if (-not $npm) { throw 'npm is required to install the Pi worker.' }
    $source = Join-Path $RepoRoot 'src\CFactory.Agents\pi-worker'
    New-Item -ItemType Directory -Path $PiWorkerDir -Force | Out-Null
    foreach ($file in 'worker.mjs', 'session.mjs', 'workspace.mjs', 'events.mjs', 'activity.mjs', 'package.json', 'package-lock.json') {
        Copy-Item -LiteralPath (Join-Path $source $file) -Destination $PiWorkerDir -Force
    }
    Push-Location -LiteralPath $PiWorkerDir
    try {
        & $npm.Source ci --omit=dev --ignore-scripts --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'npm ci failed while installing the pinned Pi worker.' }
    } finally {
        Pop-Location
    }
    Write-Host "[ok] Pi worker installed to $PiWorkerDir"
}

function Install-PiSkill {
    $source = Join-Path $RepoRoot 'skills\factory-submit'
    $target = Join-Path $PiSkillsDir 'factory-submit'
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    foreach ($file in 'submit-pbi.ps1', 'pbi-snapshot.ps1') {
        Copy-Item -LiteralPath (Join-Path $source $file) -Destination $target -Force
    }
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'skills\pi\factory-submit\SKILL.md') -Destination $target -Force
    Write-Host "[ok] Pi skill installed to $target"
}

function Write-DefaultConfig {
    if (Test-Path -LiteralPath $ConfigPath) {
        Write-Host "[ok] Kept existing $ConfigPath"
        return
    }
    if ($Backend -eq 'pi') {
        $json = [ordered]@{ agentBackend = 'pi'; pi = @{ defaultModel = $PiModel; models = @{} } } | ConvertTo-Json -Depth 5
    } else {
        $json = @'
{
  "apiPort": 5080,
  "dashboardPort": 8080,
  "maxActiveRuns": 1,
  "claudePath": "claude",
  "models": {
    "summarise": "haiku"
  }
}
'@
    }
    [System.IO.File]::WriteAllText($ConfigPath, $json, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "[ok] Wrote default $ConfigPath"
}

function Initialize-RulesFolder {
    $rulesDir = Join-Path $StateDir 'rules'
    if (Test-Path -LiteralPath $rulesDir) { return }
    New-Item -ItemType Directory -Path $rulesDir -Force | Out-Null
    Write-Host "[ok] Created $rulesDir"
}

# ---- main ----

Invoke-PrereqChecks
if ($script:RequiredMissing) {
    Write-Host 'A required prerequisite is missing. Fix it and run install.ps1 again.'
    exit 1
}
if ($CheckOnly) {
    Write-Host 'Check only: nothing was changed.'
    exit 0
}

New-Item -ItemType Directory -Path $BinDir -Force | Out-Null

Write-Host "Publishing cfactory to $BinDir..."
& dotnet publish (Join-Path $RepoRoot 'src\CFactory.Host') -c Release -r win-x64 --self-contained false -o $BinDir --nologo -v minimal -nodeReuse:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) {
    Write-Host '[failed] dotnet publish of cfactory failed. If the factory is running, run "cfactory shutdown" and try again.'
    exit 1
}
Write-Host "[ok] cfactory published to $BinDir"

if ($NoPathUpdate) {
    Write-Host '[skipped] PATH update (-NoPathUpdate)'
} else {
    Update-UserPath
}

# Skills and config first: they need no podman, so a failed image build does not leave them out.
if ($Backend -eq 'pi') {
    Install-PiWorker
    Install-PiSkill
    Write-Host ('Sign in using: & "{0}" --agent-dir "{1}" auth login openai' -f (Join-Path $PiWorkerDir 'node_modules\.bin\pi.cmd'), $PiAgentDir)
} else {
    # factory-update-pbi uses the snapshot code in factory-submit.
    Install-Skill 'factory-submit'
    Install-Skill 'factory-update-pbi'
}
Write-DefaultConfig
Initialize-RulesFolder

if ($SkipImage) {
    Write-Host '[skipped] dashboard image (-SkipImage)'
} else {
    Install-DashboardImage
}

Write-Host ''
Write-Host 'cFactory is installed. Open a new terminal and run: cfactory start'
exit 0
