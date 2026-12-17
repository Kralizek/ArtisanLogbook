param([string]$PublishedExecutable)

$ErrorActionPreference = 'Stop'
$PSDefaultParameterValues = @{ '*:NoStartMenuShortcut' = $true }
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$temporary = Join-Path ([IO.Path]::GetTempPath()) "artisan-deploy-test-$([guid]::NewGuid())"
$install = Join-Path $temporary 'installation'
$deploy = Join-Path $root 'scripts/Deploy-Companion.ps1'
$originalPath = $env:PATH
$originalDevelopment = $env:CompanionWebDevelopment
New-Item -ItemType Directory -Path $temporary | Out-Null
Push-Location (Join-Path $root 'src/companion')
try {
    if ($PublishedExecutable) {
        $exe = (Resolve-Path -LiteralPath $PublishedExecutable).Path
    } else {
        $env:CompanionWebDevelopment = 'true'
        & $deploy -InstallDirectory $install -NoPathUpdate
        $exe = Join-Path $install 'artisanlogbook.exe'
        $originalHash = (Get-FileHash $exe).Hash
        $dotnetDirectory = Split-Path (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
        try {
            $env:PATH = $dotnetDirectory
            try {
                & $deploy -InstallDirectory $install -NoPathUpdate
                throw 'Deployment unexpectedly succeeded without Node/npm'
            } catch {
                if ($_.Exception.Message -notmatch "Required host tool 'node'") { throw }
            }
        } finally { $env:PATH = $originalPath }
        if ((Get-FileHash $exe).Hash -ne $originalHash) { throw 'Missing Node changed the installation' }

        $nodeOnly = Join-Path $temporary 'node-only'
        New-Item -ItemType Directory -Path $nodeOnly | Out-Null
        Copy-Item (Get-Command node -CommandType Application | Select-Object -First 1).Source (Join-Path $nodeOnly 'node.exe')
        try {
            $env:PATH = "$dotnetDirectory;$nodeOnly"
            try {
                & $deploy -InstallDirectory $install -NoPathUpdate
                throw 'Deployment unexpectedly succeeded without npm'
            } catch {
                if ($_.Exception.Message -notmatch "Required host tool 'npm.cmd'") { throw }
            }
        } finally { $env:PATH = $originalPath }
        if ((Get-FileHash $exe).Hash -ne $originalHash) { throw 'Missing npm changed the installation' }

        $codegen = (Resolve-Path 'web/codegen.ts').Path
        $originalCodegen = [IO.File]::ReadAllBytes($codegen)
        try {
            $failure = [Text.Encoding]::UTF8.GetBytes("throw new Error('forced codegen failure');`n")
            [IO.File]::WriteAllBytes($codegen, [byte[]]($failure + $originalCodegen))
            try {
                & $deploy -InstallDirectory $install -NoPathUpdate
                throw 'Deployment unexpectedly succeeded with broken codegen'
            } catch {
                if ($_.Exception.Message -notmatch 'dotnet publish failed') { throw }
            }
        } finally { [IO.File]::WriteAllBytes($codegen, $originalCodegen) }
        if ((Get-FileHash $exe).Hash -ne $originalHash) { throw 'Failed frontend build changed the installation' }

        Remove-Item 'web/node_modules/.companion-production-restore'
        $oldCache = $env:npm_config_cache
        $oldOffline = $env:npm_config_offline
        try {
            $env:npm_config_cache = Join-Path $temporary 'empty-npm-cache'
            $env:npm_config_offline = 'true'
            try {
                & $deploy -InstallDirectory $install -NoPathUpdate
                throw 'Deployment unexpectedly succeeded with an empty offline npm cache'
            } catch {
                if ($_.Exception.Message -notmatch 'dotnet publish failed') { throw }
            }
        } finally {
            $env:npm_config_cache = $oldCache
            $env:npm_config_offline = $oldOffline
        }
        if ((Get-FileHash $exe).Hash -ne $originalHash) { throw 'Failed dependency install changed the installation' }
    }

    # Remote deployments: GitHub is mocked; the deployment artifact is the pair built above.
    $desktopExe = Join-Path (Split-Path $exe) 'ArtisanLogbook.Desktop.exe'
    # The real package smoke runs in the local deployment above or in the preceding CI step.
    # Remote selection and rollback cases do not need to boot another runtime for each scenario.
    $successfulVerifier = {
        param($Info)
        [pscustomobject]@{ ExitCode = 0 } |
            Add-Member -MemberType ScriptMethod -Name WaitForExit -Value { $true } -PassThru |
            Add-Member -MemberType ScriptMethod -Name Dispose -Value {} -PassThru
    }
    $PSDefaultParameterValues['Test-CompanionDesktopPackage:StartVerifier'] = { $successfulVerifier }
    $remote = @{ sha = 'abc123'; runSha = 'master456'; runBranch = 'master'; runEvent = 'workflow_dispatch'; runTitle = $null; dispatchedArtifactSha = 'abc123'; requestId = $null; requestedSha = $null; dispatchError = $false; noRunUrl = $false; buildRuns = '[]'; artifact = $true; artifactSha = 'abc123'; expired = $false; crossRepo = $false; dispatches = 0; workflow = $null; ref = $null; downloads = 0; extra = $false; missingDesktop = $false; wrongDesktop = $false }
    function gh {
        $global:LASTEXITCODE = 0
        $a = @($args)
        if ($a[0] -eq 'pr' -and $a[1] -eq 'view') {
            if ($a[2] -ne '42') { $global:LASTEXITCODE = 1; return }
            return (@{ headRefName = 'feature/pr'; headRefOid = $remote.sha; isCrossRepository = $remote.crossRepo; state = 'OPEN' } | ConvertTo-Json)
        }
        if ($a[0] -eq 'api' -and $a[1] -match '/branches/feature%2Fremote$') { return $remote.sha }
        if ($a[0] -eq 'api' -and $a[1] -match '/branches/') { $global:LASTEXITCODE = 1; return }
        if ($a[0] -eq 'api' -and $a[1] -match '/artifacts') {
            if (-not $remote.artifact) { return '{"artifacts":[]}' }
            $artifactSha = if ($a[1] -match '/runs/7/') { $remote.artifactSha } else { $remote.dispatchedArtifactSha }
            $expired = $a[1] -match '/runs/7/' -and $remote.expired
            return (@{ artifacts = @(@{ name = "ArtisanLogbook-companion-win-x64-$artifactSha"; expired = $expired }) } | ConvertTo-Json -Depth 4)
        }
        if ($a[0] -eq 'api' -and $a[1] -match '/actions/runs/\d+$') {
            $title = if ($a[1] -match '/runs/7$') { "Build Companion $($remote.sha) (existing)" } else { $remote.runTitle }
            return (@{ status = 'completed'; headSha = $remote.runSha; headBranch = $remote.runBranch; event = $remote.runEvent; displayTitle = $title } | ConvertTo-Json)
        }
        if ($a[0] -eq 'run' -and $a[1] -eq 'list') {
            $workflowName = $a[[array]::IndexOf($a, '--workflow') + 1]
            $event = $a[[array]::IndexOf($a, '--event') + 1]
            $branchName = $a[[array]::IndexOf($a, '--branch') + 1]
            if ($workflowName -eq 'build-companion.yml' -and $event -eq 'workflow_dispatch' -and $branchName -eq 'master' -and '--commit' -notin $a) {
                if ($remote.noRunUrl -and $remote.requestId) {
                    return (@(@{ databaseId = 99; displayTitle = $remote.runTitle; headSha = $remote.runSha; createdAt = '2026-01-01T00:00:00Z'; status = 'completed' }) | ConvertTo-Json)
                }
                return $remote.buildRuns
            }
            throw "Unexpected workflow: $workflowName"
        }
        if ($a[0] -eq 'workflow' -and $a[1] -eq 'run') {
            $remote.dispatches++
            $remote.workflow = $a[2]
            $remote.ref = $a[[array]::IndexOf($a, '--ref') + 1]
            $remote.requestedSha = (@($a | Where-Object { $_ -like 'commit=*' })[0]) -replace '^commit=', ''
            $remote.requestId = (@($a | Where-Object { $_ -like 'request_id=*' })[0]) -replace '^request_id=', ''
            if ($remote.ref -ne 'master' -or $remote.requestedSha -ne $remote.sha -or $remote.requestId -notmatch '^[0-9a-f]{32}$') {
                throw 'Expected centralized dispatch with exact source SHA and unique request ID'
            }
            $remote.runTitle = "Build Companion $($remote.requestedSha) ($($remote.requestId))"
            if ($remote.dispatchError) { $global:LASTEXITCODE = 1; return 'HTTP 422: workflow input rejected' }
            if ($remote.noRunUrl) { return 'Dispatch accepted' }
            return 'https://github.com/Kralizek/ArtisanLogbook/actions/runs/99'
        }
        if ($a[0] -eq 'run' -and $a[1] -eq 'watch') { return 'Refreshing run status every 3 seconds.' }
        if ($a[0] -eq 'run' -and $a[1] -eq 'download' -and $a[2] -ne '99' -and $a[2] -ne '7') { throw "Corrupted run id: $($a[2])" }
        if ($a[0] -eq 'run' -and $a[1] -eq 'view') { return $remote.runSha }
        if ($a[0] -eq 'run' -and $a[1] -eq 'download') {
            if ($a[[array]::IndexOf($a, '--name') + 1] -ne "ArtisanLogbook-companion-win-x64-$($remote.sha)") { throw 'Incorrect artifact commit' }
            $remote.downloads++
            $directory = $a[[array]::IndexOf($a, '--dir') + 1]
            Copy-Item $exe (Join-Path $directory 'artisanlogbook.exe')
            if (-not $remote.missingDesktop) {
                $desktopSource = if ($remote.wrongDesktop) { $exe } else { $desktopExe }
                Copy-Item $desktopSource (Join-Path $directory 'ArtisanLogbook.Desktop.exe')
            }
            if ($remote.extra) { Set-Content (Join-Path $directory 'payload.dll') 'unexpected' }
            return
        }
        throw "Unexpected gh: $a"
    }
    function Assert-Rejected([scriptblock]$Body, [string]$Pattern) {
        try { & $Body; throw "Deployment unexpectedly succeeded (expected '$Pattern')" }
        catch { if ($_.Exception.Message -notmatch $Pattern) { throw } }
    }
    $remoteInstall = Join-Path $temporary 'remote-installation'
    $remoteExe = Join-Path $remoteInstall 'artisanlogbook.exe'
    $remoteDesktop = Join-Path $remoteInstall 'ArtisanLogbook.Desktop.exe'
    try {
        # Remote deployments need only gh: no .NET or Node on PATH.
        $env:PATH = Split-Path (Get-Command gh -CommandType Application | Select-Object -First 1).Source
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote
        if ($remote.dispatches -ne 1 -or $remote.workflow -ne 'build-companion.yml' -or $remote.ref -ne 'master' -or $remote.requestedSha -ne $remote.sha -or -not (Test-Path $remoteExe)) { throw 'Branch deployment failed' }

        $remote.buildRuns = '[{"databaseId":7,"headSha":"master456","displayTitle":"Build Companion abc123 (existing)","createdAt":"2026-01-01T00:00:00Z","status":"completed","conclusion":"failure"}]'
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 1 -or $remote.downloads -ne 2) { throw 'A completed run with a build was not reused' }
        # Reuse an uploaded artifact even while the deployment run is finalizing.
        $remote.buildRuns = $remote.buildRuns.Replace('"completed"', '"in_progress"')
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 1 -or $remote.downloads -ne 3) { throw 'Available deployment artifact was not reused' }

        # Run metadata alone is insufficient: reject a wrong-commit executable.
        $remote.artifactSha = 'merge456'
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 2 -or $remote.downloads -ne 4) { throw 'Wrong-commit deployment artifact was not rejected' }
        $remote.artifactSha = 'abc123'
        $remote.expired = $true
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 3 -or $remote.downloads -ne 5) { throw 'Expired deployment artifact was not rejected' }
        $remote.expired = $false
        $remote.buildRuns = $remote.buildRuns.Replace('"in_progress"', '"completed"')
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote
        if ($remote.dispatches -ne 3 -or $remote.downloads -ne 6) { throw 'Existing lightweight build was not reused' }
        $remote.buildRuns = '[]'

        # Older PRs do not contain the new workflow. Dispatch still targets master.
        $remote.requestId = $null
        $remote.noRunUrl = $true
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 4 -or $remote.downloads -ne 7 -or $remote.ref -ne 'master') { throw 'PR dispatch or request-ID fallback failed' }
        $remote.noRunUrl = $false
    } finally { $env:PATH = $originalPath }
    $remoteHash = (Get-FileHash $remoteExe).Hash
    $desktopHash = (Get-FileHash $remoteDesktop).Hash
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch master -PullRequest 1 } 'not both'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote -Configuration Debug } 'local builds'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch missing } 'Unable to find branch'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 7 } 'pull request #7'
    $remote.crossRepo = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42 } 'fork'
    $remote.crossRepo = $false
    $remote.runBranch = 'unexpected'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'does not match the requested deployment'
    $remote.runBranch = 'master'
    $remote.dispatchedArtifactSha = 'wrong456'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'without a Windows Companion build for abc123'
    $remote.dispatchedArtifactSha = $remote.sha
    $remote.dispatchError = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'HTTP 422: workflow input rejected'
    $remote.dispatchError = $false
    $remote.artifact = $false
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'without a Windows Companion build'
    $remote.artifact = $true; $remote.extra = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'Unexpected files'
    $remote.extra = $false
    $remote.missingDesktop = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42 } 'Missing published executable: ArtisanLogbook.Desktop.exe'
    $remote.missingDesktop = $false; $remote.wrongDesktop = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42 } 'Unexpected Windows subsystem'
    $remote.wrongDesktop = $false
    & {
        $probe = @{ Data = $null; Verifier = $null }
        $pwsh = (Get-Process -Id $PID).Path
        $PSDefaultParameterValues = $PSDefaultParameterValues.Clone()
        $PSDefaultParameterValues['Test-CompanionDesktopPackage:TimeoutMilliseconds'] = 1
        $startProbe = {
            param($Info)
            $probe.Data = $Info.EnvironmentVariables['ARTISAN_LOGBOOK_DATA_DIRECTORY']
            if ((Split-Path $Info.FileName) -ne (Split-Path $probe.Data) -or
                (Get-FileHash -LiteralPath $Info.FileName).Hash -ne $desktopHash) {
                throw 'Verification must run a byte-identical copy outside the install staging directory'
            }
            New-Item -ItemType Directory -Path $probe.Data | Out-Null
            Set-Content -LiteralPath (Join-Path $probe.Data 'probe.log') 'isolated verifier diagnostics'
            $Info.FileName = $pwsh
            $Info.Arguments = '-NoProfile -NonInteractive -Command "Start-Sleep -Seconds 30"'
            $child = [Diagnostics.Process]::Start($Info)
            $probe.Verifier = [Diagnostics.Process]::GetProcessById($child.Id)
            $null = $probe.Verifier.Handle
            return $child
        }
        $PSDefaultParameterValues['Test-CompanionDesktopPackage:StartVerifier'] = { $startProbe }
        try {
            Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42 } 'Desktop package smoke timed out. Isolated diagnostics:'
            if (-not $probe.Verifier.HasExited) { throw 'The timed-out verifier remains running' }
            if (-not (Test-Path -LiteralPath (Join-Path $probe.Data 'probe.log'))) { throw 'Timed-out verifier diagnostics were removed' }
        } finally {
            if ($probe.Verifier) {
                if (-not $probe.Verifier.HasExited) { $probe.Verifier.Kill(); $null = $probe.Verifier.WaitForExit(5000) }
                $probe.Verifier.Dispose()
            }
            if ($probe.Data) {
                Remove-Item -LiteralPath (Split-Path $probe.Data) -Recurse -Force
            }
        }
    }
    & {
        function Get-Process {
            [pscustomobject]@{ Path = $remoteDesktop } | Add-Member -MemberType ScriptMethod -Name Dispose -Value {} -PassThru
        }
        Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42 } 'Exit using the tray menu'
    }
    if ((Get-FileHash $remoteExe).Hash -ne $remoteHash -or (Get-FileHash $remoteDesktop).Hash -ne $desktopHash -or
        @(Get-ChildItem $remoteInstall -Force).Count -ne 4 -or
        @(Get-ChildItem $temporary -Force -Filter '.artisanlogbook-*').Count) {
        throw 'A rejected remote deployment changed the installation or left staging behind'
    }
    & {
        $sharing = @{ Lock = $null; Retries = 0; Permanent = $false }
        function Move-Item($LiteralPath, $Destination, $ErrorAction) {
            Microsoft.PowerShell.Management\Move-Item -LiteralPath $LiteralPath -Destination $Destination -ErrorAction $ErrorAction
            if ($LiteralPath -eq $remoteInstall) {
                $stage = Get-ChildItem -LiteralPath $temporary -Force -Directory -Filter '.artisanlogbook-stage-*' | Select-Object -First 1
                $sharing.Lock = [IO.File]::Open((Join-Path $stage.FullName 'ArtisanLogbook.Desktop.exe'), 'Open', 'Read', 'Read')
            }
        }
        function Start-Sleep($Milliseconds, $Seconds) {
            if ($Milliseconds -eq 250) {
                $sharing.Retries++
                if (-not $sharing.Permanent) { $sharing.Lock.Dispose(); $sharing.Lock = $null }
            } else {
                Microsoft.PowerShell.Utility\Start-Sleep -Seconds $Seconds
            }
        }
        try {
            & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
            if ($sharing.Retries -lt 1) { throw 'A transient staged sharing violation was not retried' }
            if ((Get-FileHash $remoteExe).Hash -ne $remoteHash -or (Get-FileHash $remoteDesktop).Hash -ne $desktopHash -or
                @(Get-ChildItem $temporary -Force -Filter '.artisanlogbook-*').Count) {
                throw 'The successful retry did not install a complete pair and remove staging'
            }
            $sharing.Retries = 0
            $sharing.Permanent = $true
            try {
                & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
                throw 'Deployment unexpectedly succeeded with a locked staged executable'
            } catch {
                $cause = $_.Exception.InnerException ?? $_.Exception
                if ($cause.HResult -notin -2147024891, -2147024864 -or $sharing.Retries -ne 10) { throw }
            }
            if ((Get-FileHash $remoteExe).Hash -ne $remoteHash -or (Get-FileHash $remoteDesktop).Hash -ne $desktopHash) {
                throw 'An exhausted sharing violation changed the installation'
            }
        } finally {
            if ($sharing.Lock) { $sharing.Lock.Dispose() }
        }
    }
    Write-Host 'Deployment prerequisite, failed-publication and remote-build checks passed.'
} finally {
    $env:PATH = $originalPath
    $env:CompanionWebDevelopment = $originalDevelopment
    Pop-Location
    Remove-Item -LiteralPath $temporary -Recurse -Force
}
