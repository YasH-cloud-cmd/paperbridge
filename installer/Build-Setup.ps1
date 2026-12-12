[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('PaperBridge-' + [guid]::NewGuid().ToString('N'))),
    [ValidatePattern('^[a-fA-F0-9]{40}$')]
    [string]$SigningCertificateThumbprint,
    [uri]$TimestampUrl,
    [string]$SignTool = 'signtool.exe'
)

$ErrorActionPreference = 'Stop'
$signingExecutable = $null
if ($TimestampUrl -and !$SigningCertificateThumbprint) { throw 'A timestamp URL requires a code-signing certificate thumbprint.' }
if ($SigningCertificateThumbprint) {
    if (!$TimestampUrl -or !$TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -ne 'https' -or $TimestampUrl.UserInfo) {
        throw 'Signed builds require an HTTPS RFC 3161 timestamp URL.'
    }
    $now = Get-Date
    $certificate = Get-ChildItem -Path Cert:/CurrentUser/My -CodeSigningCert |
        Where-Object { $_.Thumbprint -eq $SigningCertificateThumbprint -and $_.HasPrivateKey -and $_.NotBefore -le $now -and $_.NotAfter -gt $now }
    if (!$certificate) { throw 'No usable code-signing certificate with that thumbprint is available in the current user certificate store.' }
    $signingExecutable = (Get-Command -Name $SignTool -CommandType Application | Select-Object -First 1).Source
}

function Protect-ReleaseFile([string]$Path) {
    if (!$signingExecutable) { return }
    & $signingExecutable sign /s My /sha1 $SigningCertificateThumbprint /fd SHA256 /tr $TimestampUrl.AbsoluteUri /td SHA256 $Path
    if ($LASTEXITCODE) { throw "Authenticode signing failed for $Path." }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $SigningCertificateThumbprint -or
        !$signature.TimeStamperCertificate) { throw "Authenticode verification failed for $Path." }
}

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
$firstPartyFiles = 'PaperBridge.exe', 'PaperBridge.dll'
foreach ($file in $firstPartyFiles) { Protect-ReleaseFile (Join-Path $published $file) }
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
Protect-ReleaseFile $setup

$report = Join-Path $output 'self-test.txt'
$verification = Start-Process -FilePath $setup -ArgumentList '--verify', ('"' + $report + '"') -WindowStyle Hidden -Wait -PassThru
if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
if ($verification.ExitCode -ne 0) { throw "Installer self-test failed ($($verification.ExitCode))." }
$installerSignature = Get-AuthenticodeSignature -LiteralPath $setup
Write-Output "Installer Authenticode status $($installerSignature.Status)"
Get-FileHash -LiteralPath $setup
