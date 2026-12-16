[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ArtifactPath,
    [Parameter(Mandatory = $true)][string]$ExpectedSourceSha,
    [Parameter(Mandatory = $true)][string]$ExpectedVersion,
    [Parameter(Mandatory = $true)][switch]$IsolatedTestMachine,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedPreservedConfigSha256,
    [string]$ExpectedEffectiveMetadataPath,
    [ValidateRange(1024, 65535)][int]$Port = 17654
)

$ErrorActionPreference = 'Stop'
if (-not $IsolatedTestMachine -or -not [Environment]::Is64BitProcess) {
    throw 'Используйте только выделенную x64 Windows VM и 64-bit PowerShell.'
}
if ($ExpectedSourceSha -notmatch '^[a-f0-9]{40}$' -or
    $ExpectedVersion -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') {
    throw 'Требуются точные source SHA и VERSION.'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Требуется elevated PowerShell.'
}

$artifact = Get-Item -LiteralPath $ArtifactPath
$sha = (Get-FileHash -LiteralPath $artifact.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$sidecar = (Get-Content -LiteralPath "$($artifact.FullName).sha256" -Raw).Trim()
if ($sidecar -cne "$sha  $($artifact.Name)") {
    throw 'Несоответствие exact-byte SHA-256 sidecar.'
}
$provenance = Get-Content -LiteralPath "$($artifact.FullName).provenance.json" -Raw | ConvertFrom-Json
$expectedName = "$($provenance.installerBaseName)-win-x64-nsis-$ExpectedVersion.exe"
if ($artifact.Name -cne $expectedName -or $provenance.artifact -cne $artifact.Name -or
    $provenance.version -cne $ExpectedVersion -or $provenance.sourceSha -cne $ExpectedSourceSha -or
    $provenance.rid -cne 'win-x64' -or $provenance.sha256 -cne $sha -or
    [int64]$provenance.size -ne $artifact.Length -or
    $provenance.packageEntrypoint -cnotin @('build/windows/nsis/package.sh', 'build/windows/nsis/package.bat')) {
    throw 'Не совпадает provenance NSIS candidate.'
}
$versionInfo = $artifact.VersionInfo
if ($versionInfo.ProductName -cne $provenance.applicationName -or
    $versionInfo.ProductVersion -cne $ExpectedVersion -or $versionInfo.FileVersion -cne $ExpectedVersion) {
    throw 'PE version resources не совпадают с provenance.'
}
if ($ExpectedEffectiveMetadataPath) {
    $expected = Get-Content -LiteralPath $ExpectedEffectiveMetadataPath -Raw | ConvertFrom-Json
    if ($expected.applicationName -cne $versionInfo.ProductName -or
        $expected.fileDescription -cne $versionInfo.FileDescription -or
        $expected.companyName -cne $versionInfo.CompanyName -or
        $expected.copyright -cne $versionInfo.LegalCopyright -or
        $expected.installerBaseName -cne $provenance.installerBaseName) {
        throw 'PE metadata отличается от ожидаемых эффективных данных.'
    }
}
$install = Join-Path $env:ProgramFiles 'WebAssistant'
$state = Join-Path $env:ProgramData 'WebAssistant'
$config = Join-Path $state 'config\appsettings.json'
$example = Join-Path $state 'config\appsettings.example.json'
$arp = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WebAssistant.NSIS'
$uninstaller = Join-Path $install 'uninstall.exe'

function Assert-FreeInstall {
    if ((Get-Service -Name WebAssistant -ErrorAction SilentlyContinue) -or
        (Test-Path -LiteralPath $install) -or (Test-Path -LiteralPath $arp)) {
        throw 'Служба, каталог или NSIS registration не освобождены.'
    }
}
function Hash-File([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}
function Invoke-ExactInstaller {
    if ((Hash-File $artifact.FullName).ToLowerInvariant() -cne $sha) {
        throw 'EXE изменился после проверки.'
    }
    $process = Start-Process -FilePath $artifact.FullName -ArgumentList '/S' -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "NSIS install exit=$($process.ExitCode)" }
    $entry = Get-ItemProperty -LiteralPath $arp
    if ($entry.DisplayVersion -cne $ExpectedVersion -or
        $entry.DisplayName -cne $provenance.applicationName -or
        $entry.Publisher -cne $versionInfo.CompanyName -or
        $entry.InstallLocation -ne $install -or
        $entry.UninstallString -ne ('"' + $uninstaller + '"')) {
        throw 'Неверная регистрация NSIS ARP.'
    }
    $service = Get-CimInstance Win32_Service -Filter "Name='WebAssistant'"
    if ($service.PathName -ne ('"' + (Join-Path $install 'WebAssistant.exe') + '"') -or
        $service.DisplayName -cne $versionInfo.ProductName -or
        $service.Description -cne $versionInfo.FileDescription) {
        throw 'Неверная идентичность SCM ImagePath/display name/description.'
    }
    & (Join-Path $PSScriptRoot 'run-service-acceptance.ps1') -InstallDirectory $install -Port $Port -ExpectedVersion $ExpectedVersion
}
function Invoke-CandidateUninstall {
    $process = Start-Process -FilePath $uninstaller -ArgumentList '/S' -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "NSIS uninstall exit=$($process.ExitCode)" }
    Assert-FreeInstall
}

# Оператор предварительно проверяет, что прежние MSI/Burn registrations удалены
# штатно и legacy config перенесён; тест не удаляет чужие установленные пакеты.
Assert-FreeInstall
$previousHash = if (Test-Path -LiteralPath $config -PathType Leaf) { Hash-File $config } else { $null }
if ($ExpectedPreservedConfigSha256 -and
    (-not $previousHash -or $previousHash -ine $ExpectedPreservedConfigSha256)) {
    throw 'Конфигурация изменилась уже при штатном удалении MSI; NSIS не запускается.'
}
Invoke-ExactInstaller
$activeHash = Hash-File $config
if ($previousHash -and $activeHash -cne $previousHash) {
    throw 'Утрачена конфигурация после ручного удаления MSI.'
}
$exampleHash = Hash-File $example
# Уникальные test sentinels, не изменяем существующие пользовательские файлы.
$sentinels = @{}
foreach ($directory in @('logs', 'data')) {
    $file = Join-Path (Join-Path $state $directory) ("nsis-acceptance-" + [Guid]::NewGuid().ToString('N') + '.txt')
    [IO.File]::WriteAllText($file, 'NSIS acceptance sentinel')
    $sentinels[$file] = Hash-File $file
}
function Assert-PreservedState {
    if ((Hash-File $config) -cne $activeHash) { throw 'Изменился active config.' }
    foreach ($file in $sentinels.Keys) {
        if ((Hash-File $file) -cne $sentinels[$file]) { throw "Утрачен sentinel $file" }
    }
}

Invoke-CandidateUninstall
Assert-PreservedState
# Доказываем, что reinstall обновляет только example, не active config.
[IO.File]::WriteAllText($example, 'stale example for NSIS acceptance')
Invoke-ExactInstaller
Assert-PreservedState
if ((Hash-File $example) -cne $exampleHash) { throw 'Example не восстановлен из того же EXE.' }
Invoke-CandidateUninstall
Assert-PreservedState
foreach ($file in $sentinels.Keys) { Remove-Item -LiteralPath $file }
Write-Host "NSIS_A2A_NATIVE=PASS version=$ExpectedVersion source=$ExpectedSourceSha sha256=$sha existing_config=$([bool]$previousHash)"
