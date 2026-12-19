#Requires -Version 7.4
param(
    [Alias('Profile')]
    [ValidateSet('Native', 'LiveImport')]
    [string] $TestProfile = 'Native',
    [string] $ArtifactDirectory = 'artifacts/windows',
    [string] $Dotnet = 'dotnet',
    [string] $Python = 'python',
    [string] $PostgresBin,
    [string] $Tesseract = $env:MINGHUO_TEST_TESSERACT,
    [string] $Tessdata = $env:MINGHUO_TEST_TESSDATA,
    [string] $Font = "$env:WINDIR/Fonts/msyh.ttc"
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 is required.' }
Push-Location (Split-Path $PSScriptRoot)
$previousOcr = $env:MINGHUO_TEST_TESSERACT
$previousData = $env:MINGHUO_TEST_TESSDATA
try {
    $Dotnet = (Get-Command $Dotnet -CommandType Application).Source
    if (!$Tesseract -or !$Tessdata) { throw 'Specify -Tesseract and -Tessdata for real OCR.' }
    $env:MINGHUO_TEST_TESSERACT = (Resolve-Path -LiteralPath $Tesseract).Path
    $env:MINGHUO_TEST_TESSDATA = (Resolve-Path -LiteralPath $Tessdata).Path
    foreach ($language in 'chi_sim', 'eng') {
        if (!(Test-Path -LiteralPath (Join-Path $Tessdata "$language.traineddata") -PathType Leaf)) {
            throw "Missing OCR language data for $language."
        }
    }
    $output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($ArtifactDirectory, $PWD.Path)).FullName
    & $Dotnet build Minghuo.sln -c Release --no-restore
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    $smoke = 'desktop/tests/InstallationSmoke'
    if ($TestProfile -eq 'Native') {
        & $Dotnet run --project $smoke -c Release --no-build -- $output
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
        & $Dotnet run --project $smoke -c Release --no-build -- --wgc
        exit $LASTEXITCODE
    }

    if (!$PostgresBin) { throw 'Specify -PostgresBin for the temporary PostgreSQL 16 cluster.' }
    $PostgresBin = (Resolve-Path -LiteralPath $PostgresBin).Path
    $Font = (Resolve-Path -LiteralPath $Font).Path
    $run = [IO.Directory]::CreateDirectory((Join-Path $output ([guid]::NewGuid().ToString('N')))).FullName
    $keyPath = Join-Path $run 'loopback.key'
    $certPath = Join-Path $run 'loopback.pem'
    $cert = $null
    $key = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=127.0.0.1', $key, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $san.AddIpAddress([Net.IPAddress]::Loopback)
        $request.CertificateExtensions.Add($san.Build())
        $now = [DateTimeOffset]::UtcNow
        $cert = $request.CreateSelfSigned($now.AddMinutes(-1), $now.AddHours(1))
        [IO.File]::WriteAllText($certPath, $cert.ExportCertificatePem())
        [IO.File]::WriteAllText($keyPath, $key.ExportPkcs8PrivateKeyPem())
        & $Python backend/tests/run_live_import.py $run $Dotnet $PostgresBin $Font
        exit $LASTEXITCODE
    } finally {
        $key.Dispose()
        if ($cert) { $cert.Dispose() }
        if (Test-Path -LiteralPath $keyPath) { Remove-Item -LiteralPath $keyPath }
        if (Test-Path -LiteralPath $certPath) { Remove-Item -LiteralPath $certPath }
    }
} finally {
    $env:MINGHUO_TEST_TESSERACT = $previousOcr
    $env:MINGHUO_TEST_TESSDATA = $previousData
    Pop-Location
}
