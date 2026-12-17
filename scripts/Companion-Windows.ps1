function Publish-CompanionWindows {
    param([string]$CompanionRoot, [string]$Configuration, [string]$OutputDirectory)
    $intermediate = Join-Path $OutputDirectory ('.publish-' + [guid]::NewGuid().ToString('N'))
    Push-Location $CompanionRoot
    try {
        foreach ($project in 'src\Cli\Cli.csproj', 'src\Desktop\Desktop.csproj') {
            & dotnet publish $project -c $Configuration -r win-x64 --self-contained true `
                -p:CompanionWebDevelopment=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
                -p:PublishTrimmed=false -p:DebugType=embedded "-p:RestoreConfigFile=$(Join-Path $CompanionRoot 'NuGet.Config')" `
                -warnaserror -o $intermediate
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet publish failed for $project (exit $LASTEXITCODE). Existing installation is unchanged."
            }
        }
        # The executable embeds the API contract; the generated OpenAPI publish sidecar is not part of this distribution.
        foreach ($name in 'artisanlogbook.exe', 'ArtisanLogbook.Desktop.exe') {
            Move-Item -LiteralPath (Join-Path $intermediate $name) -Destination (Join-Path $OutputDirectory $name) -Force
        }
    } finally {
        Pop-Location
        if (Test-Path -LiteralPath $intermediate) { Remove-Item -LiteralPath $intermediate -Recurse -Force }
    }
}

function Confirm-CompanionWindowsPayload {
    param([string]$Directory)
    $files = @{
        'artisanlogbook.exe' = 3 # Windows console subsystem
        'ArtisanLogbook.Desktop.exe' = 2 # Windows GUI subsystem
    }
    $unexpected = @(Get-ChildItem -LiteralPath $Directory -Force | Where-Object { $_.PSIsContainer -or $_.Name -notin $files.Keys })
    if ($unexpected.Count) {
        throw "Unexpected files in the Companion build: $(($unexpected | ForEach-Object Name) -join ', '). Existing installation is unchanged."
    }
    foreach ($name in $files.Keys) {
        $path = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Missing published executable: $name. The build was produced by a workflow or source revision without the desktop shell; deploy a local build or a revision that includes it. Existing installation is unchanged."
        }
        $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($path))
        try {
            if ($reader.ReadUInt16() -ne 0x5A4D) { throw "Not a Windows executable: $name" }
            $reader.BaseStream.Position = 0x3c
            $header = $reader.ReadInt32()
            $reader.BaseStream.Position = $header
            if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
                throw "Not a Windows x64 executable: $name"
            }
            $reader.BaseStream.Position = $header + 24 + 68
            if ($reader.ReadUInt16() -ne $files[$name]) { throw "Unexpected Windows subsystem for $name" }
        } finally { $reader.Dispose() }
    }
}

function Test-CompanionDesktopPackage {
    [CmdletBinding()]
    param(
        [string]$Directory,
        [int]$TimeoutMilliseconds = 90000,
        [scriptblock]$StartVerifier = { param($Info) [Diagnostics.Process]::Start($Info) }
    )
    $scratch = Join-Path ([IO.Path]::GetTempPath()) "artisan-desktop-smoke-$([guid]::NewGuid().ToString('N'))"
    $data = Join-Path $scratch 'data'
    $name = 'ArtisanLogbook.Desktop.exe'
    $verifier = Join-Path $scratch $name
    $start = [Diagnostics.ProcessStartInfo]::new($verifier, '--verify-package')
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['ARTISAN_LOGBOOK_DATA_DIRECTORY'] = $data
    # Verify the bundled program independently of the SDK and Node on the build machine.
    $start.EnvironmentVariables['Path'] = Join-Path $env:SystemRoot 'System32'
    $process = $null
    $verified = $false
    try {
        # Windows can hold the executable image open even after the process exits.
        # Verify a byte-identical copy so that such a lock cannot block installation.
        New-Item -ItemType Directory -Path $scratch -ErrorAction Stop | Out-Null
        Copy-Item -LiteralPath (Join-Path $Directory $name) -Destination $verifier -ErrorAction Stop
        $process = & $StartVerifier $start
        if (-not $process.WaitForExit($TimeoutMilliseconds)) {
            $failure = "Desktop package smoke timed out. Isolated diagnostics: $data"
            try {
                if (-not $process.HasExited) {
                    try { $process.Kill() }
                    catch [InvalidOperationException] { if (-not $process.HasExited) { throw } }
                }
                if (-not $process.WaitForExit(5000)) { throw 'Verifier did not exit within the cleanup deadline.' }
            } catch {
                throw "$failure Verifier cleanup failed (PID $($process.Id)): $($_.Exception.Message)"
            }
            throw $failure
        }
        if ($process.ExitCode -ne 0) { throw "Desktop package smoke failed (exit $($process.ExitCode)). Isolated diagnostics: $data" }
        $verified = $true
    } finally {
        if ($process) { $process.Dispose() }
        try {
            if ($verified) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction Stop }
            elseif (Test-Path -LiteralPath $verifier) { Remove-Item -LiteralPath $verifier -Force -ErrorAction Stop }
        } catch {
            Write-Warning "Could not clean up the isolated verifier at '$scratch': $($_.Exception.Message)" -WarningAction Continue
        }
    }
}
