param([string]$PublishedExecutable)

$ErrorActionPreference = 'Stop'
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
        $dotnetDirectory = Split-Path (Get-Command dotnet -CommandType Application).Source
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
        Copy-Item (Get-Command node -CommandType Application).Source (Join-Path $nodeOnly 'node.exe')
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

    # Remote deployments: GitHub is mocked; the "CI artifact" is the executable built above.
    $remote = @{ sha = 'abc123'; runSha = 'abc123'; ciRuns = '[]'; buildRuns = '[]'; artifact = $true; artifactSha = 'abc123'; expired = $false; crossRepo = $false; dispatches = 0; workflow = $null; ref = $null; downloads = 0; extra = $false }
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
            $artifactSha = if ($a[1] -match '/runs/7/') { $remote.artifactSha } else { $remote.sha }
            $expired = $a[1] -match '/runs/7/' -and $remote.expired
            return (@{ artifacts = @(@{ name = "ArtisanLogbook-companion-win-x64-$artifactSha"; expired = $expired }) } | ConvertTo-Json -Depth 4)
        }
        if ($a[0] -eq 'api' -and $a[1] -match '/actions/runs/\d+
        if ($a[0] -eq 'workflow' -and $a[1] -eq 'run') {
            $remote.dispatches++
            $remote.workflow = $a[2]
            $remote.ref = $a[[array]::IndexOf($a, '--ref') + 1]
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
    try {
        # Remote deployments need only gh: no .NET or Node on PATH.
        $env:PATH = Split-Path (Get-Command gh -CommandType Application).Source
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote
        if ($remote.dispatches -ne 1 -or $remote.workflow -ne 'build-companion.yml' -or $remote.ref -ne 'feature/remote' -or -not (Test-Path $remoteExe)) { throw 'Branch deployment failed' }

        $remote.ciRuns = '[{"databaseId":7,"headSha":"abc123","createdAt":"2026-01-01T00:00:00Z","status":"completed","conclusion":"failure"}]'
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 1 -or $remote.downloads -ne 2) { throw 'A completed run with a build was not reused' }
        # Reuse a CI artifact even if the Linux job is still running.
        $remote.ciRuns = $remote.ciRuns.Replace('"completed"', '"in_progress"')
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 1 -or $remote.downloads -ne 3) { throw 'Available CI artifact was not reused' }

        # PR run metadata alone is insufficient: reject a merge-commit executable.
        $remote.artifactSha = 'merge456'
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 2 -or $remote.downloads -ne 4) { throw 'Wrong-commit CI artifact was not rejected' }
        $remote.artifactSha = 'abc123'
        $remote.expired = $true
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 3 -or $remote.downloads -ne 5) { throw 'Expired CI artifact was not rejected' }
        $remote.expired = $false
        $remote.buildRuns = $remote.ciRuns.Replace('"in_progress"', '"completed"')
        $remote.ciRuns = '[]'
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote
        if ($remote.dispatches -ne 3 -or $remote.downloads -ne 6) { throw 'Existing lightweight build was not reused' }
        $remote.buildRuns = '[]'
    } finally { $env:PATH = $originalPath }
    $remoteHash = (Get-FileHash $remoteExe).Hash
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch master -PullRequest 1 } 'not both'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote -Configuration Debug } 'local builds'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch missing } 'Unable to find branch'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 7 } 'pull request #7'
    $remote.crossRepo = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42 } 'fork'
    $remote.crossRepo = $false
    $remote.runSha = 'moved'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'instead of abc123'
    $remote.runSha = 'abc123'; $remote.artifact = $false
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'without a Windows Companion build'
    $remote.artifact = $true; $remote.extra = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'Unexpected files'
    $remote.extra = $false
    if ((Get-FileHash $remoteExe).Hash -ne $remoteHash -or @(Get-ChildItem $remoteInstall -Force).Count -ne 3 -or
        @(Get-ChildItem $temporary -Force -Filter '.artisanlogbook-*').Count) {
        throw 'A rejected remote deployment changed the installation or left staging behind'
    }
    Write-Host 'Deployment prerequisite, failed-publication and remote-build checks passed.'
} finally {
    $env:PATH = $originalPath
    $env:CompanionWebDevelopment = $originalDevelopment
    Pop-Location
    Remove-Item -LiteralPath $temporary -Recurse -Force
}
) {
            return (@{ status = 'completed'; headSha = $remote.runSha } | ConvertTo-Json)
        }
        if ($a[0] -eq 'run' -and $a[1] -eq 'list') {
            $workflowName = $a[[array]::IndexOf($a, '--workflow') + 1]
            if ($workflowName -eq 'ci-companion.yml') { return $remote.ciRuns }
            if ($workflowName -eq 'build-companion.yml') { return $remote.buildRuns }
            throw "Unexpected workflow: $workflowName"
        }
        if ($a[0] -eq 'workflow' -and $a[1] -eq 'run') {
            $remote.dispatches++
            $remote.ref = $a[[array]::IndexOf($a, '--ref') + 1]
            return 'https://github.com/Kralizek/ArtisanLogbook/actions/runs/99'
        }
        if ($a[0] -eq 'run' -and $a[1] -eq 'watch') { return 'Refreshing run status every 3 seconds.' }
        if ($a[0] -eq 'run' -and $a[1] -eq 'download' -and $a[2] -ne '99' -and $a[2] -ne '7') { throw "Corrupted run id: $($a[2])" }
        if ($a[0] -eq 'run' -and $a[1] -eq 'view') { return $remote.runSha }
        if ($a[0] -eq 'run' -and $a[1] -eq 'download') {
            $remote.downloads++
            $directory = $a[[array]::IndexOf($a, '--dir') + 1]
            Copy-Item $exe (Join-Path $directory 'artisanlogbook.exe')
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
    try {
        # Remote deployments need only gh: no .NET or Node on PATH.
        $env:PATH = Split-Path (Get-Command gh -CommandType Application).Source
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote
        if ($remote.dispatches -ne 1 -or $remote.ref -ne 'feature/remote' -or -not (Test-Path $remoteExe)) { throw 'Branch deployment failed' }

        $remote.runs = '[{"databaseId":7,"headSha":"abc123","createdAt":"2026-01-01T00:00:00Z","status":"completed","conclusion":"failure"}]'
        & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42
        if ($remote.dispatches -ne 1 -or $remote.downloads -ne 2) { throw 'A completed run with a build was not reused' }
        $remote.runs = '[]'
    } finally { $env:PATH = $originalPath }
    $remoteHash = (Get-FileHash $remoteExe).Hash
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch master -PullRequest 1 } 'not both'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote -Configuration Debug } 'local builds'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch missing } 'Unable to find branch'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 7 } 'pull request #7'
    $remote.crossRepo = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -PullRequest 42 } 'fork'
    $remote.crossRepo = $false
    $remote.runSha = 'moved'
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'instead of abc123'
    $remote.runSha = 'abc123'; $remote.artifact = $false
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'without a Windows Companion build'
    $remote.artifact = $true; $remote.extra = $true
    Assert-Rejected { & $deploy -InstallDirectory $remoteInstall -NoPathUpdate -Branch feature/remote } 'Unexpected files'
    $remote.extra = $false
    if ((Get-FileHash $remoteExe).Hash -ne $remoteHash -or @(Get-ChildItem $remoteInstall -Force).Count -ne 3 -or
        @(Get-ChildItem $temporary -Force -Filter '.artisanlogbook-*').Count) {
        throw 'A rejected remote deployment changed the installation or left staging behind'
    }
    Write-Host 'Deployment prerequisite, failed-publication and remote-build checks passed.'
} finally {
    $env:PATH = $originalPath
    $env:CompanionWebDevelopment = $originalDevelopment
    Pop-Location
    Remove-Item -LiteralPath $temporary -Recurse -Force
}
