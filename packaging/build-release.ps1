# Builds publish\DisplayLabs-v<version>-setup.exe: builds Spanwyse (its self-check runs first), publishes Display Labs
# self-contained beside it, then runs Inno Setup.
#
#   packaging\build-release.ps1
#
# Display Labs' check runs here with --quick (the updater); its resolution test is not run here, because it really
# changes the screen resolution for a few seconds. Run it by hand before a release:  dotnet run --project tests\DisplayLabs.Check
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = ([xml](Get-Content "$root\src\DisplayLabs\DisplayLabs.csproj")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in DisplayLabs.csproj' }
"Display Labs $version"

dotnet run --project "$root\tests\DisplayLabs.Check" -- --quick | Select-Object -Last 1
if ($LASTEXITCODE -ne 0) { throw 'the checks failed: nothing is built from a failing tree' }

# Spanwyse: build.cmd runs its --test first and stops on a failure.
# (2>&1 inside cmd: PyInstaller logs to stderr, which Windows PowerShell would take for an error.)
cmd /c "`"$root\src\Spanwyse\build.cmd`" 2>&1" | Select-Object -Last 3
if ($LASTEXITCODE -ne 0) { throw 'Spanwyse failed its checks or did not build' }

$stage = "$root\publish\stage"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish "$root\src\DisplayLabs" -c Release -r win-x64 --self-contained true -o $stage -p:DebugType=none --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
Copy-Item "$root\src\Spanwyse\dist\Spanwyse.exe" $stage

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'ISCC.exe not found - install Inno Setup 6' }
& $iscc /Q "/DAppVersion=$version" "$PSScriptRoot\DisplayLabs.iss"
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

$exe = "$root\publish\DisplayLabs-v$version-setup.exe"
"$exe  $([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB  sha256 $((Get-FileHash $exe -Algorithm SHA256).Hash)"
