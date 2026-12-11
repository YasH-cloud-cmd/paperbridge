[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('PaperBridge-' + [guid]::NewGuid().ToString('N')))
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (Test-Path -LiteralPath $OutputDirectory) {
    throw 'Choose a new output directory.'
}
$output = (New-Item -Path $OutputDirectory -ItemType Directory).FullName
$build = Join-Path $output 'build'
& $DotNet publish (Join-Path $root 'PaperBridge.csproj') -c Release -r win-x64 --self-contained -p:RestoreLockedMode=true --artifacts-path $build
if ($LASTEXITCODE) { throw "PaperBridge publish failed ($LASTEXITCODE)." }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$published = Join-Path $build 'publish/PaperBridge/release_win-x64'
$folder = Join-Path $output 'PaperBridge-win-x64'
$archive = "$folder.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($published, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
[IO.Compression.ZipFile]::ExtractToDirectory($archive, $folder)
foreach ($file in 'PaperBridge.exe', 'PaperBridge.dll', 'coreclr.dll') {
    $expected = (Get-FileHash -LiteralPath (Join-Path $published $file)).Hash
    $actual = (Get-FileHash -LiteralPath (Join-Path $folder $file)).Hash
    if ($actual -ne $expected) { throw "Extracted payload mismatch for $file." }
}

$setup = Join-Path $output 'PaperBridge-Setup.exe'
$compiler = Join-Path $env:windir 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$icon = Join-Path $root 'assets/paperbridge.ico'
$launcher = Join-Path $PSScriptRoot 'SetupLauncher.cs'
& $compiler '/nologo' '/target:winexe' '/platform:x64' '/optimize+' "/out:$setup" "/win32icon:$icon" "/resource:$archive,PaperPrint.Payload" '/reference:System.IO.Compression.FileSystem.dll' '/reference:System.Windows.Forms.dll' $launcher
if ($LASTEXITCODE) { throw "Installer compilation failed ($LASTEXITCODE)." }

$report = Join-Path $output 'self-test.txt'
$verification = Start-Process -FilePath $setup -ArgumentList '--verify', ('"' + $report + '"') -WindowStyle Hidden -Wait -PassThru
if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
if ($verification.ExitCode -ne 0) { throw "Installer self-test failed ($($verification.ExitCode))." }
Get-FileHash -LiteralPath $setup
