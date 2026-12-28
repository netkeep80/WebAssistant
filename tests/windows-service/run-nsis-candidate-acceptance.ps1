[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ArtifactPath,
    [Parameter(Mandatory = $true)][string]$ExpectedSourceSha,
    [Parameter(Mandatory = $true)][string]$ExpectedVersion,
    [Parameter(Mandatory = $true)][switch]$IsolatedTestMachine,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedPreservedConfigSha256,
    [string]$ExpectedEffectiveMetadataPath,
    [string]$PreviousArtifactPath,
    [string]$PreviousSourceSha = 'b50476fbd4483396ae397cafe0b1e52a472e6ad5',
    [string]$PreviousVersion = '0.3.121',
    # This must be an older EXE containing the NEW downgrade decision, not 0.3.121.
    [string]$DowngradeArtifactPath,
    [string]$DowngradeSourceSha,
    [string]$DowngradeVersion,
    [string]$ResultPath = (Join-Path $env:TEMP ('wa-nsis-acceptance-' + [Guid]::NewGuid().ToString('N') + '.txt')),
    [ValidateRange(1024, 65535)][int]$Port = 17654
)

$ErrorActionPreference = 'Stop'
Start-Transcript -Path $ResultPath -NoClobber | Out-Null
try {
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
# Reproduce the actual ordinary-uninstall residue, plus an unknown user file.
# These fixtures are created only after Assert-FreeInstall on the isolated VM.
$residual = @{
    '_win32\twaindsm.dll' = [byte[]]@(0x4D, 0x5A, 0x01)
    'err.txt' = [byte[]]@(0x01, 0x02, 0x03)
    'unknown.bin' = [byte[]]@(0xFF, 0x00, 0xAB)
}
$beforeBackups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' | ForEach-Object FullName)
New-Item -ItemType Directory -Path (Join-Path $install '_win32') -Force | Out-Null
$residualHashes = @{}
foreach ($relative in $residual.Keys) {
    $file = Join-Path $install $relative
    [IO.File]::WriteAllBytes($file, $residual[$relative])
    $residualHashes[$relative] = Hash-File $file
}
function Assert-ResidualUnchanged {
    foreach ($relative in $residualHashes.Keys) {
        if ((Hash-File (Join-Path $install $relative)) -cne $residualHashes[$relative]) {
            throw 'Остатки изменены при отказе.'
        }
    }
    if ((Get-Service -Name WebAssistant -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $arp)) {
        throw 'Установка изменила SCM/ARP при отказе.'
    }
}
function Assert-InstallerRefuses {
    $process = Start-Process -FilePath $artifact.FullName -ArgumentList '/S' -Wait -PassThru
    if ($process.ExitCode -eq 0) { throw 'Установщик принял запрещённое состояние.' }
}
# Synthetic Burn registration with the exact stable upgrade identity, independent of branding.
$blockedOwner = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WebAssistant.NSIS.Acceptance.' + [Guid]::NewGuid().ToString('N')
try {
    New-Item -Path $blockedOwner | Out-Null
    New-ItemProperty -LiteralPath $blockedOwner -Name BundleUpgradeCode -PropertyType MultiString -Value @('{4A3A85DA-5079-5751-BEA4-EB726EC30D60}') | Out-Null
    Assert-InstallerRefuses
    Assert-ResidualUnchanged
}
finally {
    if (Test-Path -LiteralPath $blockedOwner) { Remove-Item -LiteralPath $blockedOwner }
}
# A registered service must be refused even if it is stopped.
$testServicePath = Join-Path $env:SystemRoot 'System32\cmd.exe'
& sc.exe create WebAssistant binPath= $testServicePath start= demand | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось создать тестовую остановленную службу.' }
try {
    Assert-InstallerRefuses
    $registered = Get-CimInstance Win32_Service -Filter "Name='WebAssistant'"
    if ($registered.PathName -ne $testServicePath -or $registered.State -ne 'Stopped') {
        throw 'Установщик изменил существующую службу.'
    }
}
finally {
    & sc.exe delete WebAssistant | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось убрать тестовую службу.' }
}
Assert-ResidualUnchanged
# A nested junction may never be traversed or moved into a fresh payload.
$outside = Join-Path $env:TEMP ('wa-nsis-outside-' + [Guid]::NewGuid().ToString('N'))
$link = Join-Path $install 'outside-link'
New-Item -ItemType Directory -Path $outside | Out-Null
$outsideSentinel = Join-Path $outside 'sentinel.txt'
[IO.File]::WriteAllText($outsideSentinel, 'outside')
try {
    New-Item -ItemType Junction -Path $link -Target $outside | Out-Null
    Assert-InstallerRefuses
    Assert-ResidualUnchanged
    if ([IO.File]::ReadAllText($outsideSentinel) -cne 'outside') { throw 'Изменена цель junction.' }
}
finally {
    if (Test-Path -LiteralPath $link) { [IO.Directory]::Delete($link) }
    Remove-Item -LiteralPath $outsideSentinel
    Remove-Item -LiteralPath $outside
}

Invoke-ExactInstaller
$backups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' | Where-Object { $_.FullName -notin $beforeBackups })
if ($backups.Count -ne 1) { throw 'Ожидался один новый резервный каталог.' }
$backup = $backups[0].FullName
foreach ($relative in $residualHashes.Keys) {
    if ((Hash-File (Join-Path $backup $relative)) -cne $residualHashes[$relative]) {
        throw 'Не сохранены точные байты остаточного дерева.'
    }
}
if (Test-Path -LiteralPath (Join-Path $install 'unknown.bin')) { throw 'Старый файл попал в новый payload.' }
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

# Same-version repair with the installation still registered and running.
[IO.File]::WriteAllText($example, 'stale example for NSIS repair')
Invoke-ExactInstaller
Assert-PreservedState
if ((Hash-File $example) -cne $exampleHash) { throw 'Прямой repair не обновил example.' }
Invoke-CandidateUninstall
Assert-PreservedState
foreach ($relative in $residualHashes.Keys) {
    if ((Hash-File (Join-Path $backup $relative)) -cne $residualHashes[$relative]) { throw "Резервная копия изменена при uninstall." }
}
# Доказываем, что reinstall обновляет только example, не active config.
[IO.File]::WriteAllText($example, 'stale example for NSIS acceptance')
Invoke-ExactInstaller
Assert-PreservedState
if ((Hash-File $example) -cne $exampleHash) { throw 'Example не восстановлен из того же EXE.' }
Invoke-CandidateUninstall
Assert-PreservedState
foreach ($file in $sentinels.Keys) { Remove-Item -LiteralPath $file }
Write-Host "NSIS_A2A_NATIVE=PASS version=$ExpectedVersion source=$ExpectedSourceSha sha256=$sha existing_config=$([bool]$previousHash)"

function Assert-CompanionArtifact([string]$Path, [string]$Source, [string]$Version) {
    if ($Source -notmatch '^[a-f0-9]{40}$' -or $Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Нужны точные SHA и VERSION дополнительного EXE.' }
    $item = Get-Item -LiteralPath $Path
    $hash = (Hash-File $item.FullName).ToLowerInvariant()
    $meta = Get-Content -LiteralPath "$($item.FullName).provenance.json" -Raw | ConvertFrom-Json
    $checksum = (Get-Content -LiteralPath "$($item.FullName).sha256" -Raw).Trim()
    if ($checksum -cne "$hash  $($item.Name)" -or $meta.sha256 -cne $hash -or $meta.artifact -cne $item.Name -or
        $meta.sourceSha -cne $Source -or $meta.version -cne $Version -or $meta.rid -cne 'win-x64' -or
        [int64]$meta.size -ne $item.Length -or $item.VersionInfo.ProductVersion -cne $Version -or
        $item.Name -cne "$($meta.installerBaseName)-win-x64-nsis-$Version.exe") { throw 'Неверное происхождение дополнительного EXE.' }
    return $item.FullName
}

if ($PreviousArtifactPath) {
    if ([version]$PreviousVersion -ge [version]$ExpectedVersion) { throw 'Предыдущая версия должна быть ниже кандидата.' }
    $previousExe = Assert-CompanionArtifact $PreviousArtifactPath $PreviousSourceSha $PreviousVersion
    Assert-FreeInstall
    [IO.File]::AppendAllText($config, "`r`n ") # корректный JSON, изменённые пользовательские байты
    $activeHash = Hash-File $config
    $p = Start-Process -FilePath $previousExe -ArgumentList '/S' -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw 'Не удалось установить точный прежний NSIS.' }
    & (Join-Path $PSScriptRoot 'run-service-acceptance.ps1') -InstallDirectory $install -Port $Port -ExpectedVersion $PreviousVersion
    $unknown = Join-Path $install 'nsis-unknown-witness.bin'
    [IO.File]::WriteAllBytes($unknown, [byte[]]@(1, 200, 3))
    $unknownHash = Hash-File $unknown
    $extra = Join-Path (Split-Path -Parent $config) ('appsettings.NsisWitness-' + [Guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($extra, '{"witness":true}')
    $sentinels = @{}
    $sentinels[$extra] = Hash-File $extra
    foreach ($directory in @('logs', 'data')) {
        $file = Join-Path (Join-Path $state $directory) ('nsis-upgrade-' + [Guid]::NewGuid().ToString('N') + '.txt')
        [IO.File]::WriteAllText($file, 'upgrade witness')
        $sentinels[$file] = Hash-File $file
    }
    $oldExampleHash = Hash-File $example
    $oldAppHash = Hash-File (Join-Path $install 'WebAssistant.exe')
    # Lock a prior file to force failure after stopping but before replacement.
    $locked = [IO.File]::Open($unknown, 'Open', 'Read', 'None')
    try { Assert-InstallerRefuses } finally { $locked.Dispose() }
    if ((Hash-File (Join-Path $install 'WebAssistant.exe')) -cne $oldAppHash -or
        (Hash-File $example) -cne $oldExampleHash -or (Get-ItemProperty $arp).DisplayVersion -cne $PreviousVersion -or
        (Get-Service WebAssistant).Status -ne 'Running') { throw 'Не восстановлена прежняя установка после блокировки.' }
    Assert-PreservedState
    Invoke-WebRequest -Uri "http://127.0.0.1:$Port/v1/scanners" -TimeoutSec 15 | Out-Null
    $oldPid = [int](Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
    $oldProcesses = @(Get-CimInstance Win32_Process | Where-Object {
        $_.ProcessId -eq $oldPid -or ($_.ParentProcessId -eq $oldPid -and $_.Name -eq 'NAPS2.Worker.exe' -and $_.ExecutablePath -like "$install\*")
    })
    Write-Host "nsis_live_workers=$(@($oldProcesses | Where-Object Name -eq 'NAPS2.Worker.exe').Count)"
    $beforeUpgradeBackups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' | ForEach-Object FullName)
    Invoke-ExactInstaller
    foreach ($old in $oldProcesses) {
        $current = Get-CimInstance Win32_Process -Filter "ProcessId=$($old.ProcessId)"
        if ($current -and $current.CreationDate -eq $old.CreationDate) { throw 'Прежний процесс остался жив.' }
    }
    Assert-PreservedState
    $newBackups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' | Where-Object FullName -notin $beforeUpgradeBackups)
    if ($newBackups.Count -ne 1 -or (Hash-File (Join-Path $newBackups[0].FullName 'nsis-unknown-witness.bin')) -cne $unknownHash -or
        (Test-Path -LiteralPath $unknown)) { throw 'Не сохранён неизвестный файл прежнего комплекта.' }
    # Occupied configured port: restore the previous stopped state and retry after release.
    Stop-Service WebAssistant
    (Get-Service WebAssistant).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
    $listener.Start()
    try { Assert-InstallerRefuses } finally { $listener.Stop() }
    if ((Get-Service WebAssistant).Status -ne 'Stopped' -or (Get-ItemProperty $arp).DisplayVersion -cne $ExpectedVersion) { throw 'Не восстановлено остановленное состояние после ошибки запуска.' }
    Assert-PreservedState
    Invoke-ExactInstaller
    Assert-PreservedState
    if ($DowngradeArtifactPath) {
        if ([version]$DowngradeVersion -ge [version]$ExpectedVersion) { throw 'Downgrade EXE должен быть ниже установленного.' }
        $lower = Assert-CompanionArtifact $DowngradeArtifactPath $DowngradeSourceSha $DowngradeVersion
        $beforePid = (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
        $p = Start-Process -FilePath $lower -ArgumentList '/S' -Wait -PassThru
        if ($p.ExitCode -eq 0 -or (Get-ItemProperty $arp).DisplayVersion -cne $ExpectedVersion -or
            (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId -ne $beforePid) { throw 'Downgrade не блокирован до остановки.' }
        Write-Host 'NSIS_DOWNGRADE_NATIVE=PASS'
    } else { Write-Host 'NSIS_DOWNGRADE_NATIVE=NOT_RUN (нужен EXE с новой логикой)' }
    Invoke-CandidateUninstall
    Assert-PreservedState
    foreach ($file in $sentinels.Keys) { Remove-Item -LiteralPath $file }
    Write-Host "NSIS_UPGRADE_NATIVE=PASS from=$PreviousVersion to=$ExpectedVersion"
} else { Write-Host 'NSIS_UPGRADE_NATIVE=NOT_RUN (не предоставлен старый точный EXE)' }
} finally {
    Stop-Transcript | Out-Null
    Write-Host "Отчёт: $ResultPath"
}
