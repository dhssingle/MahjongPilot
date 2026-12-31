#requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Native AOT for win-x64 requires a Windows build host.' }

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/MahjongPilot/MahjongPilot.csproj'
$build = Join-Path $root 'artifacts/native'
$publish = Join-Path $build 'win-x64'
$release = Join-Path $root 'artifacts/release'
$archive = Join-Path $release 'MahjongPilot-win-x64.zip'

dotnet publish $project -c Release -r win-x64 -p:PublishAot=true --artifacts-path $build -o $publish
if ($LASTEXITCODE -ne 0) { throw "Native AOT publish failed ($LASTEXITCODE)." }

$exe = Join-Path $publish 'MahjongPilot.exe'
New-Item -ItemType Directory -Path $release -Force | Out-Null
Compress-Archive -LiteralPath $exe, (Join-Path $root 'README.md'), (Join-Path $root 'LICENSE') `
    -DestinationPath $archive -Force

# Run the exact packaged binary in an empty directory, away from build dependencies.
$check = [System.IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) "MahjongPilot-$([guid]::NewGuid())"))
try {
    Expand-Archive -LiteralPath $archive -DestinationPath $check.FullName
    $app = Join-Path $check.FullName 'MahjongPilot.exe'
    $help = & $app --help
    if ($LASTEXITCODE -ne 0 -or -not ($help -match 'MahjongPilot')) {
        throw 'The packaged executable did not print its help.'
    }
    $layouts = @(& $app classic --layout butterfly turtle ray classic_dragon --repeat 2 --list)
    if ($LASTEXITCODE -ne 0 -or $layouts.Count -ne 8) { throw 'Classic preview failed.' }
    $keys = $layouts | ForEach-Object { ($_ -split '\s+')[2] }
    if (($keys -join ',') -ne 'butterfly,turtle,ray,classic_dragon,butterfly,turtle,ray,classic_dragon') {
        throw 'Classic preview returned an unexpected order.'
    }
}
finally {
    $check.Delete($true)
}

$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
"$hash  $(Split-Path -Leaf $archive)`n" | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii -NoNewline
Write-Output "Verified $archive"
