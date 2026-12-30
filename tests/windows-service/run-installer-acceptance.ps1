[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ArtifactPath,
    [Parameter(Mandatory = $true)][string]$ExpectedSourceSha,
    [Parameter(Mandatory = $true)][string]$ExpectedVersion,
    [Parameter(Mandatory = $true)][switch]$IsolatedTestMachine,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedPreservedConfigSha256,
    [string]$ExpectedEffectiveMetadataPath,
    [switch]$TestLegacyOwner,
    [switch]$RequireLiveWorker,
    [string]$PreviousArtifactPath,
    [string]$PreviousSourceSha = 'b50476fbd4483396ae397cafe0b1e52a472e6ad5',
    [string]$PreviousVersion = '0.3.121',
    # Must contain the downgrade decision (0.3.122 or later).
    [string]$DowngradeArtifactPath,
    [string]$DowngradeSourceSha,
    [string]$DowngradeVersion,
    [string]$NextArtifactPath,
    [string]$NextSourceSha,
    [string]$NextVersion,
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
if ($NextArtifactPath -and ($PreviousArtifactPath -or [version]$NextVersion -le [version]$ExpectedVersion)) {
    throw 'Испытание следующего EXE — отдельно от старого EXE, версия строго выше кандидата.'
}
# 0.3.121 refuses every in-place NSIS install, not specifically a downgrade.
if ($DowngradeArtifactPath) {
    if ($DowngradeVersion -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$' -or
        [version]$DowngradeVersion -lt [version]'0.3.122' -or [version]$DowngradeVersion -ge [version]$ExpectedVersion) {
        throw 'Для проверки понижения нужен EXE версии не ниже 0.3.122 и строго ниже кандидата.'
    }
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
    throw 'Данные о сборке не совпадают с установщиком NSIS.'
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
function Assert-CompanionArtifact([string]$Path, [string]$Source, [string]$Version) {
    if ($Source -notmatch '^[a-f0-9]{40}$' -or $Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Нужны точные SHA и VERSION дополнительного EXE.' }
    $item = Get-Item -LiteralPath $Path
    $hash = (Hash-File $item.FullName).ToLowerInvariant()
    $meta = Get-Content -LiteralPath "$($item.FullName).provenance.json" -Raw | ConvertFrom-Json
    $checksum = (Get-Content -LiteralPath "$($item.FullName).sha256" -Raw).Trim()
    if ($checksum -cne "$hash  $($item.Name)" -or $meta.sha256 -cne $hash -or $meta.artifact -cne $item.Name -or
        $meta.sourceSha -cne $Source -or $meta.version -cne $Version -or $meta.rid -cne 'win-x64' -or
        $meta.packageEntrypoint -cnotin @('build/windows/nsis/package.sh', 'build/windows/nsis/package.bat') -or
        [int64]$meta.size -ne $item.Length -or $item.VersionInfo.ProductVersion -cne $Version -or
        $item.Name -cne "$($meta.installerBaseName)-win-x64-nsis-$Version.exe") { throw 'Неверное происхождение дополнительного EXE.' }
    Write-Host "companion version=$Version source=$Source sha256=$hash"
    return [pscustomobject]@{ Path = $item.FullName; Sha256 = $hash }
}

# Track the exact service instance and its own workers across upgrade, repair and uninstall.
function Get-UpgradeProcesses {
    Invoke-RestMethod -Uri "http://127.0.0.1:$Port/v1/scanners" -TimeoutSec 30 | Out-Null
    $servicePid = [int](Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
    $process = Get-CimInstance Win32_Process -Filter "ProcessId=$servicePid"
    if (-not $process -or $process.ExecutablePath -ne (Join-Path $install 'WebAssistant.exe')) {
        throw 'Не подтверждён исходный процесс SCM.'
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $workers = @(Get-CimInstance Win32_Process -Filter "Name='NAPS2.Worker.exe'" | Where-Object {
            $_.ParentProcessId -eq $servicePid -and $_.CreationDate -ge $process.CreationDate -and
            $_.ExecutablePath -and $_.ExecutablePath.StartsWith($install + '\', [StringComparison]::OrdinalIgnoreCase)
        })
        if ($workers.Count -or -not $RequireLiveWorker) { return @($process) + $workers }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Не обнаружен работающий NAPS2.Worker службы перед проверкой.'
}
function Assert-ProcessIdentityGone($Identity) {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        $current = Get-CimInstance Win32_Process -Filter "ProcessId=$($Identity.ProcessId)"
        if (-not $current -or $current.CreationDate -ne $Identity.CreationDate) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Не завершён процесс $($Identity.ProcessId) $($Identity.ExecutablePath)."
}
function Invoke-ExactInstaller {
    param([switch]$SkipServiceAcceptance)
    if ((Hash-File $artifact.FullName).ToLowerInvariant() -cne $sha) {
        throw 'EXE изменился после проверки.'
    }
    $process = Start-Process -FilePath $artifact.FullName -ArgumentList '/S' -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "NSIS install exit=$($process.ExitCode)" }
    Assert-InstalledNaps2SdkMatchesCandidate -InstallDirectory $install -ExpectedSha256 $sdk.Sha256 -Stage "NSIS $ExpectedVersion"
    $entry = Get-ItemProperty -LiteralPath $arp
    if ($entry.DisplayVersion -cne $ExpectedVersion -or
        $entry.DisplayName -cne $provenance.applicationName -or
        $entry.Publisher -cne $versionInfo.CompanyName -or
        $entry.InstallLocation -ne $install -or
        $entry.DisplayIcon -ne ($uninstaller + ',0') -or
        $entry.UninstallString -ne ('"' + $uninstaller + '"')) {
        throw 'Неверная регистрация NSIS ARP.'
    }
    $service = Get-CimInstance Win32_Service -Filter "Name='WebAssistant'"
    if ($service.PathName -ne ('"' + (Join-Path $install 'WebAssistant.exe') + '"') -or
        $service.DisplayName -cne $versionInfo.ProductName -or
        $service.Description -cne $versionInfo.FileDescription) {
        throw 'Неверная идентичность SCM ImagePath/display name/description.'
    }
    if (-not $SkipServiceAcceptance) {
        Assert-RunningVersion $ExpectedVersion
        & (Join-Path $PSScriptRoot 'run-service-acceptance.ps1') -InstallDirectory $install -Port $Port -ExpectedVersion $ExpectedVersion
    }
}
function Invoke-CandidateUninstall {
    $prior = @(Get-UpgradeProcesses)
    $process = Start-Process -FilePath $uninstaller -ArgumentList '/S' -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "NSIS uninstall exit=$($process.ExitCode)" }
    Assert-FreeInstall
    foreach ($old in $prior) { Assert-ProcessIdentityGone $old }
}

Assert-FreeInstall
. (Join-Path $PSScriptRoot 'naps2-runtime-integrity.ps1')
$sdk = Get-CandidateNaps2SdkEvidence -RepositoryRoot (Resolve-Path "$PSScriptRoot/../..").Path
$previousHash = if (Test-Path -LiteralPath $config -PathType Leaf) { Hash-File $config } else { $null }
if ($ExpectedPreservedConfigSha256 -and
    (-not $previousHash -or $previousHash -ine $ExpectedPreservedConfigSha256)) {
    throw 'Конфигурация изменилась уже при штатном удалении MSI; NSIS не запускается.'
}
function Assert-InstallerRefuses([string]$Path = $artifact.FullName, [string]$ExpectedSha = $sha) {
    if ((Hash-File $Path).ToLowerInvariant() -cne $ExpectedSha) { throw 'EXE изменился после проверки.' }
    $process = Start-Process -FilePath $Path -ArgumentList '/S' -Wait -PassThru
    if ($process.ExitCode -eq 0) { throw 'Установщик принял запрещённое состояние.' }
}
# Each apply/recovery helper has its own attempt ID. Only accept new log records.
$upgradeLog = Join-Path $env:TEMP 'WebAssistant-UpgradePreflight.log'
$work = "$install.nsis-update"
function Read-UpgradeLog {
    if (Test-Path -LiteralPath $upgradeLog) { return @(Get-Content -LiteralPath $upgradeLog -Encoding UTF8) }
    return @()
}
function Invoke-RefusalEvidence([string]$Path = $artifact.FullName, [string]$ExpectedSha = $sha) {
    $before = @(Read-UpgradeLog)
    Assert-InstallerRefuses $Path $ExpectedSha
    $after = @(Read-UpgradeLog)
    if ($after.Count -lt $before.Count) { throw 'Журнал заменён во время испытания.' }
    for ($i = 0; $i -lt $before.Count; $i++) {
        if ($before[$i] -cne $after[$i]) { throw 'Прежний журнал изменён во время испытания.' }
    }
    $new = @($after | Select-Object -Skip $before.Count)
    foreach ($line in $new) { Write-Host $line }
    return $new
}
function Assert-AttemptStages($Lines, [string[]]$Required, [string[]]$Forbidden = @(), [string]$FirstStage = 'preflight version=') {
    $starts = @($Lines | Where-Object { $_ -match "nsis-attempt id=[a-f0-9]{32} $FirstStage" })
    if ($starts.Count -ne 1) { throw 'Нет единственной новой попытки обновления.' }
    $id = [regex]::Match($starts[0], 'nsis-attempt id=([a-f0-9]{32}) ').Groups[1].Value
    if (-not $id) { throw 'Нет идентификатора попытки.' }
    $stages = @($Lines | Where-Object { $_ -match "nsis-attempt id=$id " })
    $last = -1
    foreach ($pattern in $Required) {
        $found = -1
        for ($i = $last + 1; $i -lt $stages.Count; $i++) {
            if ($stages[$i] -match $pattern) { $found = $i; break }
        }
        if ($found -lt 0) { throw "Нет этапа $pattern в попытке $id." }
        $last = $found
    }
    foreach ($pattern in $Forbidden) {
        if (@($stages | Where-Object { $_ -match $pattern }).Count) { throw "Неожиданный этап $pattern в попытке $id." }
    }
}
function Get-StateAcls {
    $acl = [ordered]@{}
    foreach ($path in @($state, (Split-Path -Parent $config), $config, $example, (Join-Path $state 'logs'), (Join-Path $state 'data'))) {
        $acl[$path] = (Get-Acl -LiteralPath $path).Sddl
    }
    return $acl
}
function Assert-StateAcls($Expected, [string]$Stage) {
    $actual = Get-StateAcls
    foreach ($path in $Expected.Keys) {
        if ($actual[$path] -cne $Expected[$path]) {
            throw "$Stage изменил ACL $path. Было $($Expected[$path]), стало $($actual[$path])."
        }
    }
}
function Get-InstallSnapshot {
    $files = @(Get-ChildItem -LiteralPath $install -Recurse -File -Force |
        Sort-Object FullName | ForEach-Object { [ordered]@{ path = $_.FullName.Substring($install.Length); sha = Hash-File $_.FullName } })
    $entry = Get-ItemProperty -LiteralPath $arp
    $svc = Get-CimInstance Win32_Service -Filter "Name='WebAssistant'"
    $registration = [ordered]@{}
    foreach ($key in @('DisplayVersion', 'DisplayName', 'Publisher', 'InstallLocation', 'UninstallString',
        'QuietUninstallString', 'DisplayIcon', 'NoModify', 'NoRepair', 'NsisManagedInventory')) {
        $registration[$key] = $entry.$key
    }
    $acl = Get-StateAcls
    $snapshot = [ordered]@{ files = $files; config = (Hash-File $config); example = (Hash-File $example);
        registry = $registration; acl = $acl; service = [ordered]@{ path = $svc.PathName; display = $svc.DisplayName;
            description = $svc.Description; account = $svc.StartName; start = $svc.StartMode; status = $svc.State } }
    return ($snapshot | ConvertTo-Json -Depth 10 -Compress)
}
function Assert-Snapshot([string]$Before) {
    if ((Get-InstallSnapshot) -cne $Before) { throw 'Изменилось исходное состояние установки (хеши, ACL, SCM или ARP).' }
}
function Assert-RunningVersion([string]$Version) {
    if ((Get-Service WebAssistant).Status -ne 'Running') { throw 'Служба не Running.' }
    $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/v1/health" -TimeoutSec 5
    $diag = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/v1/diag/info" -TimeoutSec 5
    if ($health.status -cne 'ok' -or $diag.version -cne $Version) { throw 'Не подтверждены health и runtime VERSION.' }
}
function Assert-NoWork { if (Test-Path -LiteralPath $work) { throw "Осталась рабочая область $work" } }
function New-TestWork {
    Assert-NoWork
    New-Item -ItemType Directory -Path $work | Out-Null
    # Controlled VM fixture, ordinary directory with the trusted installed root ACL.
    Set-Acl -LiteralPath $work -AclObject (Get-Acl -LiteralPath $install)
}
function Invoke-RecoveryInspection {
    # Installed candidate helper is exact, clean and used only on the isolated VM.
    for ($i = 0; $i -lt 2; $i++) {
        $p = Start-Process -FilePath (Join-Path $install 'WebAssistant.UpgradePreflight.exe') -ArgumentList @('--inspect-nsis', $ExpectedVersion) -Wait -PassThru
        if ($p.ExitCode -ne 3) { throw "Повторная проверка восстановления exit=$($p.ExitCode)." }
        Assert-NoWork
    }
}
# Disposable legacy job. Do not execute UninstallString or remove the old product.
if ($TestLegacyOwner) {
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        throw 'Испытание старого пакета разрешено только на одноразовой машине GitHub.'
    }
    $legacy = Join-Path $env:RUNNER_TEMP 'WebAssistant-win-x64-0.3.21.exe'
    Invoke-WebRequest 'https://github.com/netkeep80/WebAssistant/releases/download/v0.3.21/WebAssistant-win-x64-0.3.21.exe' -OutFile $legacy
    if ((Hash-File $legacy) -ine '68fe8a0145721c13f14dad4a4d3fea333c9ccb240b036d8869aa2152af7b7271') {
        throw 'Неверный SHA-256 исторического установщика.'
    }
    $old = Start-Process $legacy -ArgumentList '/quiet /norestart' -Wait -PassThru
    if ($old.ExitCode -ne 0) { throw "Ошибка установки старой версии $($old.ExitCode)" }
    (Get-Service WebAssistant).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    $oldPid = (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
    $legacyConfig = Join-Path $install 'appsettings.json'
    $saved = Hash-File $legacyConfig
    $lines = @(Invoke-RefusalEvidence)
    if (-not ($lines -match ' nsis-manual-removal-required$') -or (Test-Path $arp) -or
        (Hash-File $legacyConfig) -cne $saved -or
        (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId -ne $oldPid) {
        throw 'Не подтверждён безопасный отказ при наличии старой установки.'
    }
    Assert-NoWork
    Write-Host 'NSIS_LEGACY_OWNER_REFUSAL=PASS'
    return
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


# #381: an existing state directory with real write rights must not be
# accepted by clean install (before the residual program tree is moved).
$stateWasAbsent = -not (Test-Path -LiteralPath $state)
if ($stateWasAbsent) {
    New-Item -ItemType Directory -Path $state | Out-Null
    $fixtureAcl = [Security.AccessControl.DirectorySecurity]::new()
    $fixtureAcl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
    Set-Acl -LiteralPath $state -AclObject $fixtureAcl
}
$beforeStateAcl = Get-Acl -LiteralPath $state
$unsafeAcl = Get-Acl -LiteralPath $state
$usersSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
$unsafeAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
    $usersSid, 'Write', 'None', 'None', 'Allow'))
try {
    Set-Acl -LiteralPath $state -AclObject $unsafeAcl
    $changedAcl = (Get-Acl -LiteralPath $state).Sddl
    for ($i = 0; $i -lt 2; $i++) {
        $lines = @(Invoke-RefusalEvidence)
        if (-not ($lines -match 'state-acl.*dangerous-allow')) { throw 'Нет точной диагностики опасного ACL.' }
        Assert-ResidualUnchanged
        Assert-NoWork
        if ((Get-Acl -LiteralPath $state).Sddl -cne $changedAcl) { throw 'ACL изменён при отказе.' }
    }
} finally {
    Set-Acl -LiteralPath $state -AclObject $beforeStateAcl
    if ($stateWasAbsent -and -not @(Get-ChildItem -LiteralPath $state -Force).Count) { [IO.Directory]::Delete($state) }
}
Write-Host 'NSIS_ACL_CLEAN_REFUSAL_NATIVE=PASS'

# Simulate a clean seed interrupted before publication. No prior journal proves ownership.
if ($stateWasAbsent) {
    $configDir = Split-Path -Parent $config
    New-Item -ItemType Directory -Path $state | Out-Null
    Set-Acl -LiteralPath $state -AclObject $beforeStateAcl
    New-Item -ItemType Directory -Path $configDir | Out-Null
    foreach ($target in @($config, $example)) {
        $pending = "$target.nsis-update.tmp"
        $stream = [IO.File]::Open($pending, 'CreateNew', 'Write', 'None')
        try { $stream.WriteByte(42) } finally { $stream.Dispose() }
        $pendingHash = Hash-File $pending
        for ($i = 0; $i -lt 2; $i++) {
            $lines = @(Invoke-RefusalEvidence)
            if (-not ($lines -match 'nsis-config-temp') -or (Hash-File $pending) -cne $pendingHash) {
                throw 'Отказ не подтверждён или изменился временный файл.'
            }
            Assert-ResidualUnchanged
            Assert-NoWork
        }
        [IO.File]::Delete($pending)
    }
    [IO.Directory]::Delete($configDir)
    [IO.Directory]::Delete($state)
    Write-Host 'NSIS_INTERRUPTED_SEED_FIXTURE=PASS'
} else { Write-Host 'NSIS_INTERRUPTED_SEED_FIXTURE=NOT_RUN' }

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
# Fresh default install: actual LocalSystem writers, no ACL fixup.
if ($stateWasAbsent -and $provenance.configMode -eq 'generated-default') {
    $settings = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
    $settings.WebAssistant.LogDirectory = Join-Path $state 'acceptance-logs'
    $settings.WebAssistant.FileSystem = [pscustomobject]@{ Witness = (Join-Path $state 'data') }
    [IO.File]::WriteAllText($config, ($settings | ConvertTo-Json -Depth 20))
    $activeHash = Hash-File $config
    Restart-Service WebAssistant
    & (Join-Path $PSScriptRoot 'run-service-acceptance.ps1') -InstallDirectory $install -Port $Port -ExpectedVersion $ExpectedVersion
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/v1/filesystem/directory" -ContentType 'application/json' -Body '{"path":"Witness/fixture"}' | Out-Null
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/v1/filesystem/file?path=Witness/fixture/witness.txt" -ContentType 'application/octet-stream' -Body 'runtime witness' | Out-Null
    $file = Join-Path $state 'data\fixture\witness.txt'
    $sentinels[$file] = Hash-File $file
    if (-not (Get-ChildItem -LiteralPath $settings.WebAssistant.LogDirectory -Filter 'webassistant-safe-v1-*.log' -File) -or
        -not (Test-Path -LiteralPath (Join-Path $state 'config\.persistent-config-v1'))) { throw 'Нет runtime-журнала или маркера.' }
    Write-Host 'NSIS_RUNTIME_STATE_NATIVE=PASS'
} else { Write-Host 'NSIS_RUNTIME_STATE_NATIVE=NOT_RUN (нужна чистая установка с default seed)' }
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


# Safe read-only inheritance is allowed; write inheritance at the root
# would be unsafe for a configured, newly created log directory.
$rootAcl = Get-Acl -LiteralPath $state
$inheritOnly = Get-Acl -LiteralPath $state
$inheritOnly.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
    $usersSid, 'ReadAndExecute', 'ObjectInherit', 'InheritOnly, NoPropagateInherit', 'Allow'))
try {
    Set-Acl -LiteralPath $state -AclObject $inheritOnly
    $expectedAcl = Get-StateAcls
    Invoke-ExactInstaller
    Assert-NoWork
    Assert-PreservedState
    Assert-StateAcls $expectedAcl 'Repair с наследованием'
} finally { Set-Acl -LiteralPath $state -AclObject $rootAcl }

# Set-Acl itself can change inheritance flags. Compare the next operations
# with the restored fixture, never across an intentional root ACL change.
$stateAcls = Get-StateAcls
# Environment-specific config is a runtime input, not just appsettings.json.
$extraAclFile = Join-Path (Split-Path -Parent $config) ('appsettings.Acl-' + [Guid]::NewGuid().ToString('N') + '.json')
[IO.File]::WriteAllText($extraAclFile, '{}')
$extraAcl = Get-Acl -LiteralPath $extraAclFile
$extraAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
    $usersSid, 'Modify', 'Allow'))
try {
    Set-Acl -LiteralPath $extraAclFile -AclObject $extraAcl
    $original = Get-InstallSnapshot
    $extraBefore = (Get-Acl -LiteralPath $extraAclFile).Sddl
    $extraHash = Hash-File $extraAclFile
    $pidBefore = (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
    $startBefore = (Get-Process -Id $pidBefore).StartTime
    foreach ($marker in @('.nsis-work', '.nsis-work-v2')) {
        New-TestWork
        if ($marker -eq '.nsis-work') {
            [IO.File]::WriteAllText((Join-Path $work $marker), 'WebAssistant.NSIS.Update.v1', [Text.Encoding]::ASCII)
        } else { New-Item -ItemType Directory -Path (Join-Path $work $marker) | Out-Null }
        New-Item -ItemType Directory -Path (Join-Path $work 'payload') | Out-Null
        [IO.File]::WriteAllText((Join-Path $work 'payload\fixture'), 'prepared')
        $lines = @(Invoke-RefusalEvidence)
        if (-not ($lines -match 'state-acl.*dangerous-allow')) { throw 'Нет диагностики ACL дополнительного файла.' }
        Assert-NoWork
        Assert-Snapshot $original
        if ((Get-Acl -LiteralPath $extraAclFile).Sddl -cne $extraBefore -or
            (Hash-File $extraAclFile) -cne $extraHash) { throw 'Изменён дополнительный конфиг или его ACL.' }
        if ((Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId -ne $pidBefore -or
            (Get-Process -Id $pidBefore).StartTime -ne $startBefore) { throw 'Служба перезапущена при раннем отказе.' }
    }
} finally { Remove-Item -LiteralPath $extraAclFile }

# A directory with only inherit-only write permissions can still make a
# future file mutable. There is no existing child to discover with a scan.
$future = Join-Path (Split-Path -Parent $config) ('acl-future-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $future | Out-Null
try {
    $futureAcl = Get-Acl -LiteralPath $future
    $futureAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $usersSid, 'Write', 'ObjectInherit', 'InheritOnly', 'Allow'))
    Set-Acl -LiteralPath $future -AclObject $futureAcl
    $lines = @(Invoke-RefusalEvidence)
    if (-not ($lines -match 'state-acl.*dangerous-allow')) { throw 'Не проверено наследование будущего файла.' }
    Assert-NoWork
} finally { [IO.Directory]::Delete($future) }
Invoke-ExactInstaller
Assert-NoWork
Assert-PreservedState
Assert-StateAcls $stateAcls 'Repair после отказа'
Write-Host 'NSIS_ACL_REPAIR_AND_RETRY_NATIVE=PASS'

# F02: empty work, interrupted v1 marker, valid v2 staging, unknown state.
$cleanSnapshot = Get-InstallSnapshot
New-TestWork
Invoke-RecoveryInspection
Assert-Snapshot $cleanSnapshot
New-TestWork
$beforePartialBackups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' | ForEach-Object FullName)
[IO.File]::WriteAllText((Join-Path $work '.nsis-work'), 'WebAssistant.NSIS.', [Text.Encoding]::ASCII)
$partialHash = Hash-File (Join-Path $work '.nsis-work')
Invoke-RecoveryInspection
$partialBackups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' |
    Where-Object FullName -notin $beforePartialBackups)
if ($partialBackups.Count -ne 1 -or (Hash-File (Join-Path $partialBackups[0].FullName '.nsis-work')) -cne $partialHash) {
    throw 'Частичный маркер 0.3.122 не сохранён.'
}
Assert-Snapshot $cleanSnapshot
New-TestWork
New-Item -ItemType Directory -Path (Join-Path $work '.nsis-work-v2'), (Join-Path $work 'payload') | Out-Null
[IO.File]::WriteAllText((Join-Path $work 'payload\partial-file'), 'incomplete staging')
Invoke-RecoveryInspection
Assert-Snapshot $cleanSnapshot
New-TestWork
New-Item -ItemType Directory -Path (Join-Path $work '.nsis-work-v2') | Out-Null
[IO.File]::WriteAllText((Join-Path $work 'unknown.bin'), 'foreign')
$foreignHash = Hash-File (Join-Path $work 'unknown.bin')
Assert-InstallerRefuses
if ((Hash-File (Join-Path $work 'unknown.bin')) -cne $foreignHash) { throw 'Уничтожен неизвестный рабочий объект.' }
Assert-Snapshot $cleanSnapshot
# Only remove this exact synthetic fixture, not an operator's recovery directory.
Remove-Item -LiteralPath (Join-Path $work 'unknown.bin')
Remove-Item -LiteralPath (Join-Path $work '.nsis-work-v2')
Remove-Item -LiteralPath $work
Write-Host 'NSIS_STAGING_NATIVE=PASS'

# F01: deterministic interrupted-rollback fixture (not a killed installer).
# Candidate tree is already restored; the saved example differs from the
# locked current file. Verify that a real sharing violation does NOT keep the
# old service stopped, and that the incomplete journal is retained for retry.
New-TestWork
New-Item -ItemType Directory -Path (Join-Path $work '.nsis-work-v2'), (Join-Path $work 'payload') | Out-Null
Copy-Item -LiteralPath $example -Destination (Join-Path $work 'previous-example')
$entry = Get-ItemProperty -LiteralPath $arp
$svc = Get-CimInstance Win32_Service -Filter "Name='WebAssistant'"
$fields = @($ExpectedVersion, $entry.DisplayName, $entry.Publisher, $svc.DisplayName, $svc.Description,
    '1', '1', $ExpectedVersion, $entry.NsisManagedInventory, $entry.NsisManagedInventory)
$encoded = @($fields | ForEach-Object { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$_)) })
[IO.File]::WriteAllLines((Join-Path $work 'journal'), [string[]]$encoded, [Text.UTF8Encoding]::new($false))
Stop-Service WebAssistant
(Get-Service WebAssistant).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
[IO.File]::WriteAllText($example, 'different example in interrupted transaction')
$locked = [IO.File]::Open($example, 'Open', 'Read', 'Read')
try { $lines = @(Invoke-RefusalEvidence) } finally { $locked.Dispose() }
Assert-AttemptStages $lines @('rollback-tree ', 'rollback-example-fail$', 'rollback-state .*running=True$', 'rollback-service-pass$') @('rollback-complete ') 'rollback-tree '
if (-not (Test-Path -LiteralPath (Join-Path $work 'journal')) -or (Test-Path -LiteralPath (Join-Path $work 'restored'))) {
    throw 'Неполное восстановление ошибочно отмечено завершённым.'
}
Assert-RunningVersion $ExpectedVersion
Assert-PreservedState
Invoke-RecoveryInspection
Assert-Snapshot $cleanSnapshot
Write-Host 'NSIS_LOCKED_EXAMPLE_ROLLBACK_FIXTURE_NATIVE=PASS'

# Same-version repair with the installation still registered and running.
[IO.File]::WriteAllText($example, 'stale example for NSIS repair')
Invoke-ExactInstaller
Assert-PreservedState
if ((Hash-File $example) -cne $exampleHash) { throw 'Прямой repair не обновил example.' }
Assert-StateAcls $stateAcls 'Repair с заменой образца'
# _?= runs the uninstaller in place so the exit code belongs to the failing check.
foreach ($folder in @($install, (Split-Path -Parent (Get-ChildItem -LiteralPath $install -Recurse -File |
    Where-Object { $_.DirectoryName -ne $install } | Select-Object -First 1).FullName))) {
    $extra = Join-Path $folder ('unmanaged-' + [Guid]::NewGuid().ToString('N') + '.bin')
    [IO.File]::WriteAllText($extra, 'keep')
    $before = Get-InstallSnapshot
    $servicePid = (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
    $refusal = Start-Process -FilePath $uninstaller -ArgumentList "/S _?=$install" -Wait -PassThru
    if ($refusal.ExitCode -ne 1 -or $servicePid -ne (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId) {
        throw 'Ожидался отказ удаления без остановки службы.'
    }
    Assert-Snapshot $before
    Assert-RunningVersion $ExpectedVersion
    Remove-Item -LiteralPath $extra
}
Invoke-CandidateUninstall
Assert-PreservedState
Assert-StateAcls $stateAcls 'Uninstall'
foreach ($relative in $residualHashes.Keys) {
    if ((Hash-File (Join-Path $backup $relative)) -cne $residualHashes[$relative]) { throw "Резервная копия изменена при uninstall." }
}
# Доказываем, что reinstall обновляет только example, не active config.
[IO.File]::WriteAllText($example, 'stale example for NSIS acceptance')
Invoke-ExactInstaller
Assert-PreservedState
Assert-StateAcls $stateAcls 'Reinstall'
if ((Hash-File $example) -cne $exampleHash) { throw 'Reinstall не восстановил example.' }
# Direct forward transition after clean install, operation, repair, uninstall/reinstall.
if ($NextArtifactPath) {
    $next = Assert-CompanionArtifact $NextArtifactPath $NextSourceSha $NextVersion
    $p = Start-Process -FilePath $next.Path -ArgumentList '/S' -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Обновление на следующую версию exit=$($p.ExitCode)" }
    Assert-RunningVersion $NextVersion
    Assert-PreservedState
    Assert-StateAcls $stateAcls 'Следующий установщик'
    Assert-NoWork
    Write-Host 'NSIS_FORWARD_LIFECYCLE_NATIVE=PASS'
} else { Write-Host 'NSIS_FORWARD_LIFECYCLE_NATIVE=NOT_RUN (нужен следующий точный EXE)' }
Invoke-CandidateUninstall
Assert-PreservedState
foreach ($file in $sentinels.Keys) { Remove-Item -LiteralPath $file }
Write-Host "NSIS_CLEAN_LIFECYCLE_NATIVE=PASS version=$ExpectedVersion source=$ExpectedSourceSha sha256=$sha existing_config=$([bool]$previousHash)"


if ($PreviousArtifactPath) {
    if ([version]$PreviousVersion -ge [version]$ExpectedVersion) { throw 'Предыдущая версия должна быть ниже кандидата.' }
    $previousExe = Assert-CompanionArtifact $PreviousArtifactPath $PreviousSourceSha $PreviousVersion
    Assert-FreeInstall
    [IO.File]::AppendAllText($config, "`r`n ") # корректный JSON, изменённые пользовательские байты
    $activeHash = Hash-File $config
    if ((Hash-File $previousExe.Path).ToLowerInvariant() -cne $previousExe.Sha256) { throw 'Прежний EXE изменился после проверки.' }
    $p = Start-Process -FilePath $previousExe.Path -ArgumentList '/S' -Wait -PassThru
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
    # F01: read/share-read only blocks replacement of a DIFFERENT example.
    [IO.File]::WriteAllText($example, 'stale example for F01')
    $before = Get-InstallSnapshot
    $beforePid = (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
    $locked = [IO.File]::Open($example, 'Open', 'Read', 'Read')
    try { $lines = @(Invoke-RefusalEvidence) } finally { $locked.Dispose() }
    Assert-AttemptStages $lines @('preflight version=', 'preflight-example-fail type=IOException ') @(' begin ', ' activated ', ' start-attempt ')
    Assert-Snapshot $before
    if ((Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId -ne $beforePid) { throw 'Служба остановлена при предсказуемом отказе example.' }
    Assert-RunningVersion $PreviousVersion
    Assert-PreservedState
    Write-Host 'NSIS_EXAMPLE_LOCK_PREFLIGHT_NATIVE=PASS'

    # Negative control: failure after stop but before activation must not be
    # accepted as a post-activation rollback. The old service must run again.
    $before = Get-InstallSnapshot
    $locked = [IO.File]::Open($unknown, 'Open', 'Read', 'None')
    try { $lines = @(Invoke-RefusalEvidence) } finally { $locked.Dispose() }
    Assert-AttemptStages $lines @(' begin ', ' stopped$', 'failure stage=activate ', 'rollback-tree ', 'rollback-state .*running=True', 'rollback-complete ') @(' activated ', ' start-attempt ')
    Assert-Snapshot $before
    Assert-RunningVersion $PreviousVersion
    Assert-PreservedState
    Assert-NoWork
    Write-Host 'NSIS_PRE_ACTIVATION_FAILURE_NATIVE=PASS'

    # F04: occupied configured port while still on the DIFFERENT old version.
    Stop-Service WebAssistant
    (Get-Service WebAssistant).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    $before = Get-InstallSnapshot
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
    $listener.ExclusiveAddressUse = $true
    $listener.Start()
    try { $lines = @(Invoke-RefusalEvidence) } finally { $listener.Stop() }
    $currentPattern = [regex]::Escape($ExpectedVersion)
    $oldPattern = [regex]::Escape($PreviousVersion)
    Assert-AttemptStages $lines @("activated version=$currentPattern$", "start-attempt version=$currentPattern$", 'failure stage=start ',
        "rollback-tree version=$oldPattern$", "rollback-state version=$oldPattern running=False$", "rollback-complete version=$oldPattern$")
    Assert-Snapshot $before
    Assert-PreservedState
    Assert-NoWork
    Start-Service WebAssistant
    for ($i = 0; $i -lt 60; $i++) {
        try { Assert-RunningVersion $PreviousVersion; break } catch { if ($i -eq 59) { throw }; Start-Sleep -Milliseconds 500 }
    }
    Write-Host 'NSIS_POST_ACTIVATION_ROLLBACK_NATIVE=PASS'

    # A modified old managed helper must be retained, but is never executed in
    # an upgrade (the installer extracts its own helper).
    $modified = Join-Path $install 'WebAssistant.UpgradePreflight.exe'
    $oldManifest = Join-Path $install '.nsis-managed-files'
    $oldManaged = @()
    if (Test-Path -LiteralPath $oldManifest) {
        $oldManaged = @(Get-Content -LiteralPath $oldManifest | ForEach-Object { ($_ -split ' ', 2)[1] })
        if ($PreviousVersion -eq '0.3.121') { throw 'Ожидался точный старый комплект без описи.' }
        if ((Hash-File $oldManifest) -ine (Get-ItemProperty $arp).NsisManagedInventory) { throw 'Не подтверждена прежняя опись.' }
    } elseif ($PreviousVersion -ne '0.3.121') { throw 'Отсутствует ожидаемая прежняя опись.' }
    $stream = [IO.File]::Open($modified, 'Append', 'Write', 'None')
    try { $stream.WriteByte(0xA7) } finally { $stream.Dispose() }
    $modifiedHash = Hash-File $modified
    $oldProcesses = @(Get-UpgradeProcesses)
    $workerCount = @($oldProcesses | Where-Object Name -eq 'NAPS2.Worker.exe').Count
    Write-Host "nsis_live_workers=$workerCount"
    $beforeUpgradeBackups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' | ForEach-Object FullName)
    # F06: the stale example must differ before upgrading; compare the exact
    # candidate bytes from the clean install before any repair or reinstall.
    if ((Hash-File $example) -ceq $exampleHash) { throw 'Не подготовлен отличающийся прежний образец для проверки обновления.' }
    Invoke-ExactInstaller -SkipServiceAcceptance
    if ((Hash-File $example) -cne $exampleHash) { throw 'Обновление между версиями не установило образец кандидата.' }
    Assert-StateAcls $stateAcls 'Обновление'
    Write-Host 'NSIS_UPGRADE_EXAMPLE_NATIVE=PASS'
    # Observe the upgrade itself before the service harness stops/restarts anything.
    Assert-RunningVersion $ExpectedVersion
    foreach ($old in $oldProcesses) { Assert-ProcessIdentityGone $old }
    Assert-PreservedState
    $newBackups = @(Get-ChildItem -LiteralPath (Split-Path -Parent $install) -Directory -Filter 'WebAssistant.residual-*' | Where-Object FullName -notin $beforeUpgradeBackups)
    if ($newBackups.Count -ne 1 -or (Hash-File (Join-Path $newBackups[0].FullName 'nsis-unknown-witness.bin')) -cne $unknownHash -or
        (Test-Path -LiteralPath $unknown)) { throw 'Не сохранён неизвестный файл прежнего комплекта.' }
    if ((Hash-File (Join-Path $newBackups[0].FullName 'WebAssistant.UpgradePreflight.exe')) -cne $modifiedHash) {
        throw 'Изменённый управляемый файл не сохранён.'
    }
    if ($oldManaged.Count) {
        foreach ($relative in $oldManaged) {
            if ($relative -ne 'WebAssistant.UpgradePreflight.exe' -and
                (Test-Path -LiteralPath (Join-Path $newBackups[0].FullName $relative))) {
                throw "Не удалён неизменённый управляемый файл $relative."
            }
        }
    } elseif (-not (Test-Path -LiteralPath (Join-Path $newBackups[0].FullName 'WebAssistant.exe'))) {
        throw 'Не сохранён прежний комплект без описи.'
    }
    Assert-NoWork
    & (Join-Path $PSScriptRoot 'run-service-acceptance.ps1') -InstallDirectory $install -Port $Port -ExpectedVersion $ExpectedVersion
    $repairProcesses = @(Get-UpgradeProcesses)
    Invoke-ExactInstaller -SkipServiceAcceptance
    foreach ($old in $repairProcesses) { Assert-ProcessIdentityGone $old }
    Assert-RunningVersion $ExpectedVersion
    Assert-PreservedState
    Assert-NoWork
    if ($DowngradeArtifactPath) {
        $lower = Assert-CompanionArtifact $DowngradeArtifactPath $DowngradeSourceSha $DowngradeVersion
        $beforePid = (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId
        $beforeDowngrade = Get-InstallSnapshot
        $lines = @(Invoke-RefusalEvidence $lower.Path $lower.Sha256)
        # F05: nonzero exit is insufficient. Require the exact new diagnostic
        # from the tested lower installer, not an earlier log or unrelated error.
        $reason = "nsis-upgrade-fail type=UpgradePreflightException message=Понижение версии запрещено: $ExpectedVersion → $DowngradeVersion."
        $failures = @($lines | Where-Object { $_ -match ' nsis-upgrade-fail ' })
        if ($failures.Count -ne 1 -or -not $failures[0].EndsWith($reason, [StringComparison]::Ordinal)) {
            throw 'Не подтверждена точная причина отказа: понижение версии.'
        }
        if ((Get-ItemProperty $arp).DisplayVersion -cne $ExpectedVersion -or
            (Get-CimInstance Win32_Service -Filter "Name='WebAssistant'").ProcessId -ne $beforePid) { throw 'Downgrade не блокирован до остановки.' }
        Assert-Snapshot $beforeDowngrade
        Assert-RunningVersion $ExpectedVersion
        Write-Host 'NSIS_DOWNGRADE_NATIVE=PASS'
    } else { Write-Host 'NSIS_DOWNGRADE_NATIVE=NOT_RUN (нужен EXE с новой логикой)' }
    Invoke-CandidateUninstall
    Assert-PreservedState
    foreach ($file in $sentinels.Keys) { Remove-Item -LiteralPath $file }
    Write-Host "NSIS_UPGRADE_NATIVE=PASS from=$PreviousVersion to=$ExpectedVersion"
    if ($workerCount -eq 0) { Write-Host 'NSIS_LIVE_WORKER_NATIVE=NOT_RUN (не наблюдался живой worker)' }
    else { Write-Host 'NSIS_LIVE_WORKER_NATIVE=PASS' }
} else {
    Write-Host 'NSIS_UPGRADE_NATIVE=NOT_RUN (не предоставлен старый точный EXE)'
    Write-Host 'NSIS_UPGRADE_EXAMPLE_NATIVE=NOT_RUN (нет перехода между версиями)'
    Write-Host 'NSIS_LIVE_WORKER_NATIVE=NOT_RUN (нет перехода между версиями)'
    Write-Host 'NSIS_DOWNGRADE_NATIVE=NOT_RUN (нет перехода между версиями)'
}
# No unconditional overall PASS: skipped companions/live workers remain NOT_RUN.
} finally {
    Stop-Transcript | Out-Null
    Write-Host "Отчёт: $ResultPath"
}
