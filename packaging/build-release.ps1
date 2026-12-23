# Builds publish\DisplayLabs-v<version>-setup.exe: runs the checks, publishes Display Labs self-contained, then runs
# Inno Setup.
#
#   packaging\build-release.ps1
#
# Display Labs' check runs here with --quick (the updater); its resolution test is not run here, because it really
# changes the screen resolution for a few seconds. Run it by hand before a release:  dotnet run --project tests\DisplayLabs.Check
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
# Signs with the studio's certificate; a checkout without the tools folder beside it builds unsigned.
$sign = "$(Split-Path $root)\tools\sign.ps1"; if (Test-Path $sign) { . $sign } else { $innoSign = @(); function Set-Signature { } }
$version = ([xml](Get-Content "$root\src\DisplayLabs\DisplayLabs.csproj")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in DisplayLabs.csproj' }
"Display Labs $version"

dotnet run --project "$root\tests\DisplayLabs.Check" -- --quick | Select-Object -Last 1
if ($LASTEXITCODE -ne 0) { throw 'the checks failed: nothing is built from a failing tree' }

$stage = "$root\publish\stage"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish "$root\src\DisplayLabs" -c Release -r win-x64 --self-contained true -o $stage -p:DebugType=none --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'ISCC.exe not found - install Inno Setup 6' }
Set-Signature "$stage\DisplayLabs.*"
& $iscc /Q @innoSign "/DAppVersion=$version" "$PSScriptRoot\DisplayLabs.iss"
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

$exe = "$root\publish\DisplayLabs-v$version-setup.exe"
"$exe  $([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB  sha256 $((Get-FileHash $exe -Algorithm SHA256).Hash)"
