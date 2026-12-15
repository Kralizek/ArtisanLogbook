# Self-contained Windows Companion local deployment.
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$InstallDirectory = (Join-Path $env:LOCALAPPDATA 'Programs\ArtisanLogbook\Companion'),
    [switch]$NoPathUpdate,
    # Deploy the CI build of this remote branch's head instead of building the local checkout.
    [string]$Branch,
    # Deploy the CI build of this pull request's head instead of building the local checkout.
    [int]$PullRequest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Repository = 'Kralizek/ArtisanLogbook'
$CiWorkflow = 'ci-companion.yml'
$Workflow = 'build-companion.yml'
$ArtifactPrefix = 'ArtisanLogbook-companion-win-x64'

function ConvertTo-RunTime {
    param($Value)
    if ($Value -is [DateTime]) { return [DateTimeOffset]$Value }
    return [DateTimeOffset]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal)
}

function Resolve-RemoteSource {
    if ($PullRequest) {
        $json = & gh pr view $PullRequest --repo $Repository --json headRefName,headRefOid,isCrossRepository,state
        if ($LASTEXITCODE -ne 0) { throw "Unable to find pull request #$PullRequest in $Repository." }
        $pr = ($json -join "`n") | ConvertFrom-Json
        if ($pr.isCrossRepository) {
            # Deployment accepts only trusted branches in this repository.
            throw "Pull request #$PullRequest comes from a fork; only branches in $Repository can be deployed."
        }
        if ($pr.state -ne 'OPEN') { Write-Warning "Pull request #$PullRequest is $($pr.state.ToLowerInvariant())." }
        return [pscustomobject]@{ Branch = $pr.headRefName; Sha = $pr.headRefOid; Label = "PR #$PullRequest ($($pr.headRefName))" }
    }
    $sha = (& gh api "repos/$Repository/branches/$([uri]::EscapeDataString($Branch))" --jq '.commit.sha' | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $sha) { throw "Unable to find branch '$Branch' in $Repository. Push it before deploying." }
    return [pscustomobject]@{ Branch = $Branch; Sha = $sha; Label = $Branch }
}

# GitHub's API is eventually consistent: a run URL returned by a dispatch can 404 for a while,
# and transient errors happen. Retry a gh invocation until it succeeds or the attempts run out.
function Invoke-GhWithRetry {
    param([Parameter(Mandatory)][scriptblock]$Command, [int]$Attempts = 10, [int]$DelaySeconds = 3)
    for ($attempt = 1; ; $attempt++) {
        $output = & $Command 2>$null
        if ($LASTEXITCODE -eq 0) { return $output }
        if ($attempt -ge $Attempts) { return $null }
        Start-Sleep -Seconds $DelaySeconds
    }
}

function Get-CompanionRuns {
    param([string]$Sha, [string]$WorkflowName, [switch]$DispatchedOnly)
    $arguments = @('run', 'list', '--repo', $Repository, '--workflow', $WorkflowName, '--commit', $Sha,
        '--limit', '20', '--json', 'databaseId,headSha,createdAt,status,conclusion')
    if ($DispatchedOnly) { $arguments += @('--event', 'workflow_dispatch') }
    $json = Invoke-GhWithRetry { gh @arguments }
    if ($null -eq $json) { throw "Unable to list $WorkflowName runs for $Sha." }
    return @(($json -join "`n") | ConvertFrom-Json | Where-Object { $_.headSha -eq $Sha } |
        Sort-Object { ConvertTo-RunTime $_.createdAt } -Descending)
}

function Test-RunArtifact {
    param($RunId, [string]$Sha)
    $json = Invoke-GhWithRetry { gh api "repos/$Repository/actions/runs/$RunId/artifacts?per_page=100" }
    if ($null -eq $json) { throw "Unable to inspect artifacts for workflow run $RunId." }
    $artifacts = @((($json -join "`n") | ConvertFrom-Json).artifacts)
    # The upload name is derived from git rev-parse HEAD, not PR run metadata.
    return (@($artifacts | Where-Object { $_.name -eq "$ArtifactPrefix-$Sha" -and -not $_.expired }).Count -gt 0)
}

function Find-CompanionRun {
    param([Parameter(Mandatory)]$Source)

    # A verified executable may already be available while unrelated CI jobs are running.
    # A legacy, expired or merge-commit artifact cannot satisfy the exact-head request.
    foreach ($workflowName in @($CiWorkflow, $Workflow)) {
        foreach ($run in Get-CompanionRuns -Sha $Source.Sha -WorkflowName $workflowName) {
            if ($run.status -in @('completed', 'in_progress') -and (Test-RunArtifact $run.databaseId $Source.Sha)) {
                return $run.databaseId
            }
        }
    }
    return $null
}

function Start-CompanionRun {
    param([Parameter(Mandatory)]$Source)

    Write-Host "No reusable Companion build found. Dispatching $Workflow for $($Source.Branch) ($($Source.Sha))..."
    $dispatchTime = [DateTimeOffset]::UtcNow
    $output = & gh workflow run $Workflow --repo $Repository --ref $Source.Branch 2>&1
    if ($LASTEXITCODE -ne 0) { throw "gh workflow run failed with exit code $LASTEXITCODE." }
    $output | ForEach-Object { Write-Host $_ }
    $runId = $null
    foreach ($line in $output) { if ([string]$line -match '/actions/runs/(?<id>\d+)') { $runId = $Matches.id; break } }
    $deadline = [DateTimeOffset]::UtcNow.AddMinutes(2)
    while (-not $runId) {
        if ([DateTimeOffset]::UtcNow -gt $deadline) { throw "Timed out waiting for the dispatched $Workflow run." }
        Start-Sleep -Seconds 2
        $run = Get-CompanionRuns -Sha $Source.Sha -WorkflowName $Workflow -DispatchedOnly | Where-Object {
            (ConvertTo-RunTime $_.createdAt) -ge $dispatchTime.AddSeconds(-5)
        } | Select-Object -First 1
        if ($run) { $runId = $run.databaseId }
    }
    return $runId
}

function Get-RunStatus {
    param([Parameter(Mandatory)]$RunId)
    $json = Invoke-GhWithRetry { gh api "repos/$Repository/actions/runs/$RunId" --jq '{status: .status, headSha: .head_sha}' }
    if ($null -eq $json) { return $null }
    return ($json -join "`n") | ConvertFrom-Json
}

function Wait-CompanionRun {
    param([Parameter(Mandatory)]$RunId)

    # A freshly dispatched run may not be visible through the API yet.
    $deadline = [DateTimeOffset]::UtcNow.AddMinutes(3)
    while (-not (Get-RunStatus $RunId)) {
        if ([DateTimeOffset]::UtcNow -gt $deadline) { throw "Workflow run $RunId did not become visible through the GitHub API." }
        Start-Sleep -Seconds 5
    }
    # gh run watch can exit early on transient API errors; resume watching until the run completes.
    for ($attempt = 1; ; $attempt++) {
        # A top-level statement, so gh writes to the console and renders its live view
        # instead of reprinting the whole job list into captured output.
        & gh run watch $RunId --repo $Repository
        $run = Get-RunStatus $RunId
        if ($run -and $run.status -eq 'completed') { return }
        if ($attempt -ge 5) { throw "Lost track of workflow run $RunId before it completed. Existing installation is unchanged." }
        Write-Warning "Watching workflow run $RunId was interrupted; retrying..."
        Start-Sleep -Seconds 10
    }
}

function Confirm-CompanionRun {
    param([Parameter(Mandatory)]$Source, [Parameter(Mandatory)]$RunId)

    $runId = $RunId
    $run = Get-RunStatus $runId
    if (-not $run) { throw "Unable to inspect workflow run $runId. Existing installation is unchanged." }
    $runSha = $run.headSha
    if ($runSha -ne $Source.Sha) {
        throw "Workflow run $runId built $runSha instead of $($Source.Sha); did the branch move? Existing installation is unchanged."
    }
    if (-not (Test-RunArtifact $runId $Source.Sha)) {
        throw "Workflow run $runId finished without a Windows Companion build; see its failed jobs. Existing installation is unchanged."
    }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Companion local deployment currently supports Windows only.'
}
if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'A 64-bit Windows installation is required.'
}
if ([string]::IsNullOrWhiteSpace($InstallDirectory)) {
    throw 'InstallDirectory cannot be empty.'
}
if ($Branch -and $PullRequest) {
    throw 'Use either -Branch or -PullRequest, not both.'
}
$remoteSource = [bool]($Branch -or $PullRequest)
if ($remoteSource -and $PSBoundParameters.ContainsKey('Configuration')) {
    throw '-Configuration applies only to local builds; CI builds are Release.'
}
$requiredTools = if ($remoteSource) { @('gh') } else { @('dotnet', 'node', 'npm.cmd') }
foreach ($tool in $requiredTools) {
    if (-not (Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) {
        if ($tool -eq 'gh') { throw "Required host tool 'gh' not found. Install the GitHub CLI and run 'gh auth login'." }
        throw "Required host tool '$tool' not found. Install the .NET 10 SDK and Node.js 26.13.1 with npm 11, then open a new PowerShell terminal."
    }
}
$sourceLabel = 'local checkout'
$destination = [IO.Path]::GetFullPath($InstallDirectory)
$parent = Split-Path -Parent $destination
if (-not $parent) { throw 'InstallDirectory must have a parent directory.' }
$marker = '.artisanlogbook-companion-install'
$stage = Join-Path $parent ('.artisanlogbook-stage-' + [guid]::NewGuid().ToString('N'))
$backup = Join-Path $parent ('.artisanlogbook-backup-' + [guid]::NewGuid().ToString('N'))
$priorMoved = $false
$installed = $false

# Never replace an arbitrary pre-existing directory.
if ((Test-Path -LiteralPath $destination) -and
    -not (Test-Path -LiteralPath (Join-Path $destination $marker) -PathType Leaf)) {
    throw "Destination already exists but is not a Companion deployment: $destination"
}
[IO.Directory]::CreateDirectory($parent) | Out-Null

try {
    if ($remoteSource) {
        $source = Resolve-RemoteSource
        $sourceLabel = "$($source.Label) ($($source.Sha))"
        $runId = Find-CompanionRun -Source $source
        if ($runId) {
            Write-Host "Reusing workflow run $runId for $($source.Sha)."
        }
        else {
            $runId = Start-CompanionRun -Source $source
            Write-Host "Waiting for workflow run $runId..."
            Wait-CompanionRun -RunId $runId
        }
        Confirm-CompanionRun -Source $source -RunId $runId
        Write-Host "Downloading Companion build from workflow run $runId..."
        [IO.Directory]::CreateDirectory($stage) | Out-Null
        & gh run download $runId --repo $Repository --name "$ArtifactPrefix-$($source.Sha)" --dir $stage
        if ($LASTEXITCODE -ne 0) {
            throw "Unable to download the Companion build from run $runId. Existing installation is unchanged."
        }
        $unexpected = @(Get-ChildItem -LiteralPath $stage -Force | Where-Object { $_.Name -ne 'artisanlogbook.exe' })
        if ($unexpected.Count) {
            throw "Unexpected files in the Companion build: $(($unexpected | ForEach-Object Name) -join ', '). Existing installation is unchanged."
        }
    }
    else {
        $project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\companion\src\Cli\Cli.csproj'))
        $companionRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\companion'))
        $nugetConfig = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\companion\NuGet.Config'))
        if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
            throw "Companion project not found: $project"
        }
        if (-not (Test-Path -LiteralPath $nugetConfig -PathType Leaf)) {
            throw "Companion NuGet configuration not found: $nugetConfig"
        }
        $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
        Write-Host "Publishing Companion ($Configuration, win-x64, self-contained)..."
        $publishArguments = @(
            'publish', $project, '--configuration', $Configuration,
            '--runtime', 'win-x64', '--self-contained', 'true',
            '-p:CompanionWebDevelopment=false',
            '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
            '-p:PublishTrimmed=false', "-p:RestoreConfigFile=$nugetConfig", '--output', $stage
        )
        Push-Location $companionRoot
        try { & $dotnet @publishArguments }
        finally { Pop-Location }
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed (exit $LASTEXITCODE). Existing installation is unchanged."
        }
    }
    $stagedExe = Join-Path $stage 'artisanlogbook.exe'
    if (-not (Test-Path -LiteralPath $stagedExe -PathType Leaf)) {
        throw "Missing published executable: $stagedExe"
    }
    Write-Host 'Verifying staged executable...'
    & $stagedExe --version
    if ($LASTEXITCODE -ne 0) {
        throw "Published executable failed --version (exit $LASTEXITCODE). Existing installation is unchanged."
    }
    [IO.File]::WriteAllText((Join-Path $stage 'al.cmd'),
        ('@echo off' + [Environment]::NewLine +
         '"%~dp0artisanlogbook.exe" %*' + [Environment]::NewLine +
         'exit /b %ERRORLEVEL%' + [Environment]::NewLine),
        [Text.Encoding]::ASCII)
    [IO.File]::WriteAllText((Join-Path $stage $marker),
        'Artisan Logbook Companion local deployment', [Text.Encoding]::UTF8)

    # Staging and install directories are on the same volume. If the executable
    # is locked, keep the existing installation or restore it on failure.
    if (Test-Path -LiteralPath $destination) {
        Move-Item -LiteralPath $destination -Destination $backup -ErrorAction Stop
        $priorMoved = $true
    }
    try {
        Move-Item -LiteralPath $stage -Destination $destination -ErrorAction Stop
        $installed = $true
    }
    catch {
        if ($priorMoved -and -not (Test-Path -LiteralPath $destination)) {
            Move-Item -LiteralPath $backup -Destination $destination -ErrorAction Stop
            $priorMoved = $false
        }
        throw
    }
}
finally {
    if (-not $installed -and $priorMoved -and -not (Test-Path -LiteralPath $destination)) {
        Move-Item -LiteralPath $backup -Destination $destination -ErrorAction Stop
        $priorMoved = $false
    }
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}

if ($priorMoved) {
    try { Remove-Item -LiteralPath $backup -Recurse -Force }
    catch { Write-Warning "Previous binaries remain at $backup : $($_.Exception.Message)" }
}

if (-not $NoPathUpdate) {
    try {
        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        $entries = @($userPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $present = $false
        foreach ($entry in $entries) {
            $expanded = [Environment]::ExpandEnvironmentVariables($entry).TrimEnd('\')
            if ([string]::Equals($expanded, $destination.TrimEnd('\'),
                    [StringComparison]::OrdinalIgnoreCase)) { $present = $true; break }
        }
        if (-not $present) {
            [Environment]::SetEnvironmentVariable('Path', ((@($entries) + @($destination)) -join ';'), 'User')
            Write-Host 'Added install directory to user PATH.'
        }
        $inProcessPath = $env:Path -split ';' | Where-Object {
            [string]::Equals(([Environment]::ExpandEnvironmentVariables($_)).TrimEnd('\'),
                $destination.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)
        }
        if (-not $inProcessPath) { $env:Path = $env:Path.TrimEnd(';') + ';' + $destination }
    }
    catch {
        Write-Warning "Installed, but could not update user PATH: $($_.Exception.Message)"
        Write-Warning "Run '$destination\artisanlogbook.exe' directly."
    }
}
Write-Host "Companion installed from ${sourceLabel}: $destination"
Write-Host 'Run: artisanlogbook init | al import | al status'
Write-Host 'Open a new terminal to see PATH changes.'
Write-Host 'Existing settings.json and history.duckdb were not touched.'
