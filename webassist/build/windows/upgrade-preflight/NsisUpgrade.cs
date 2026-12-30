using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace WebAssistant.UpgradePreflight;

// Service, file and registration changes share one recoverable update transaction.
[SupportedOSPlatform("windows")]
internal sealed class NsisUpgrade
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Arp = Uninstall + @"\WebAssistant.NSIS";
    private const string Service = @"SYSTEM\CurrentControlSet\Services\WebAssistant";
    private const string Manifest = ".nsis-managed-files";
    private const string InventoryMarker = "NsisManagedInventory";
    private readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WebAssistant");
    private readonly string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WebAssistant");
    private string Work => root + ".nsis-update";
    private string Payload => Path.Combine(Work, "payload");
    private string Previous => Path.Combine(Work, "previous");
    private string Config => Path.Combine(state, "config", "appsettings.json");
    private string Example => Path.Combine(state, "config", "appsettings.example.json");
    private string Journal => Path.Combine(Work, "journal");
    private string WorkMarker => Path.Combine(Work, NsisPayloadSwap.Marker);
    private string LegacyWorkMarker => Path.Combine(Work, NsisPayloadSwap.LegacyMarker);
    private string PreviousExample => Path.Combine(Work, "previous-example");
    private readonly string attempt = Guid.NewGuid().ToString("N");
    private string Committed => Path.Combine(Work, "committed");
    private string Restored => Path.Combine(Work, "restored");
    private string QuotedExe => $"\"{Path.Combine(root, "WebAssistant.exe")}\"";
    private string QuotedUninstall => $"\"{Path.Combine(root, "uninstall.exe")}\"";
    private readonly RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
    private readonly WindowsUpgradeEnvironment environment = new();

    internal static async Task<int> RunAsync(string command, string version)
    {
        Require(Environment.Is64BitProcess && NsisUpgradeDecision.ParseVersion(version) is not null, "Требуются x64 и корректный VERSION.");
        // The helper may outlive a terminated NSIS parent. Keep a second object alive
        // for its entire async lifetime (no thread-affine mutex ownership).
        using var guard = new Mutex(false, @"Global\WebAssistant.NSIS.Helper", out var created);
        Require(created, "Выполняется другой UpgradePreflight NSIS.");
        var self = new NsisUpgrade();
        using (self.machine)
        {
            if (command == "--inspect-nsis") await self.RecoverAsync();
            var mode = self.Inspect(version);
            switch (command)
            {
                case "--inspect-nsis":
                    if (mode is NsisInstallMode.Clean or NsisInstallMode.Upgrade)
                        self.CheckBeforeInstall(allowMissingDirectories: mode == NsisInstallMode.Clean);
                    if (mode == NsisInstallMode.RemoveMsi) Program.TryWriteDiagnostic("nsis-manual-removal-required");
                    return (int)mode;
                case "--prepare-nsis-install":
                    Require(mode == NsisInstallMode.Clean, "Владелец изменился перед подготовкой.");
                    self.CheckBeforeInstall(allowMissingDirectories: true);
                    NsisResidualInstall.AssertNoProductProcesses(self.root);
                    var backup = NsisResidualInstall.PreserveRoot(self.root, Path.GetDirectoryName(self.Config)!);
                    Program.TryWriteDiagnostic(backup is null ? "nsis-prepare-pass root=absent" : $"nsis-prepare-pass preserved={backup}");
                    return 0;
                case "--seed-nsis":
                    Require(mode == NsisInstallMode.Clean, "Владелец изменился перед установкой.");
                    self.CheckBeforeInstall();
                    self.PublishSettings(AppContext.BaseDirectory);
                    return 0;
                case "--verify-nsis":
                    Require(mode == NsisInstallMode.Upgrade && Equal(self.InstalledVersion(), version),
                        "Не удалось подтвердить установленную версию.");
                    await self.VerifyHealthAsync(version);
                    self.CheckState();
                    return 0;
                case "--upgrade-nsis":
                    Require(mode == NsisInstallMode.Upgrade, "Владелец изменился перед обновлением.");
                    break;
                default:
                    throw new UpgradePreflightException("Неизвестная операция установки.");
            }
            try
            {
                await self.ApplyAsync(version);
            }
            catch
            {
                // A proven preparation with no durable journal has not stopped
                // the service. Never remove ambiguous or transactional work.
                try { self.CleanupUnstarted(); }
                catch (Exception error) { self.Trace($"preflight-cleanup-fail reason={error.Message}"); }
                throw;
            }
            return 0;
        }
    }

    private NsisInstallMode Inspect(string incoming, bool recovering = false)
    {
        CheckPath(Path.GetDirectoryName(root)!, directory: true);
        CheckPath(root, directory: true, missing: true);
        using var entry = machine.OpenSubKey(Arp);
        var nsis = entry is not null;
        var msiProducts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (uint index = 0; ; index++)
        {
            var code = new StringBuilder(39);
            var result = NsisResidualInstall.MsiEnumRelatedProductsW(NsisResidualInstall.MsiUpgradeCode, 0, index, code);
            if (result == 259) break;
            Require(result == 0, $"Ошибка определения MSI: {result}.");
            msiProducts.Add(code.ToString());
        }
        var msi = msiProducts.Count > 0;
        var visibleNames = new List<string>();
        var conflict = false;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var uninstall = hive.OpenSubKey(Uninstall);
            if (uninstall is null) continue;
            foreach (var name in uninstall.GetSubKeyNames())
            {
                using var owner = uninstall.OpenSubKey(name);
                if (owner is null) continue;
                if (name.Equals("WebAssistant.NSIS", StringComparison.OrdinalIgnoreCase))
                {
                    conflict |= !nsis || view != RegistryView.Registry64;
                    continue;
                }
                if (NsisResidualInstall.IsBundleOwner(owner.GetValue("BundleUpgradeCode")) || msiProducts.Contains(name))
                {
                    msi = true;
                    if (owner.GetValue("SystemComponent") is not 1 && owner.GetValue("DisplayName") is string label)
                        visibleNames.Add(label);
                }
                else if (NsisResidualInstall.IsInstallRoot(owner.GetValue("InstallLocation") as string, root)) conflict = true;
            }
        }
        var service = environment.TryGetWebAssistantService(); // 1072 and query failures fail closed
        using var serviceKey = machine.OpenSubKey(Service);
        var expectedService = service is not null && serviceKey is not null &&
            Equal(serviceKey.GetValue("ImagePath") as string, QuotedExe) &&
            Equal(service.ExecutablePath, Path.Combine(root, "WebAssistant.exe")) &&
            Equal(serviceKey.GetValue("ObjectName") as string, "LocalSystem") &&
            serviceKey.GetValue("Type") is int type && type == 16;
        // #191: service.Process identity uses SCM's configured path + PID + creation time.
        // Its ImagePath is not a second, independent query of the service process image.
        conflict |= service is not null && !expectedService;
        conflict |= service is null && serviceKey is not null;
        var installed = entry?.GetValue("DisplayVersion") as string;
        if (nsis)
        {
            conflict |= !expectedService || !Equal(entry!.GetValue("InstallLocation") as string, root) ||
                !Equal(entry.GetValue("UninstallString") as string, QuotedUninstall) ||
                !Equal(entry.GetValue("QuietUninstallString") as string, QuotedUninstall + " /S");
            if (!recovering && !conflict && Directory.Exists(root))
            {
                CheckTree(root);
                var exe = Path.Combine(root, "WebAssistant.exe");
                if (File.Exists(exe)) conflict |= NsisUpgradeDecision.ParseVersion(FileVersionInfo.GetVersionInfo(exe).ProductVersion) != NsisUpgradeDecision.ParseVersion(installed);
            }
        }
        else if (!msi && service is not null) conflict = true;
        var mode = NsisUpgradeDecision.Decide(nsis, msi, conflict, installed, incoming);
        if (mode == NsisInstallMode.Blocked)
        {
            if (nsis && msi) throw new UpgradePreflightException("Обнаружены одновременно владельцы NSIS и MSI/Burn.");
            if (conflict) throw new UpgradePreflightException("Противоречивые признаки владельца: регистрация, путь, служба или версия файла.");
            if (NsisUpgradeDecision.ParseVersion(installed) is null) throw new UpgradePreflightException("Неизвестная установленная версия.");
            throw new UpgradePreflightException($"Понижение версии запрещено: {installed} → {incoming}.");
        }
        if (mode == NsisInstallMode.RemoveMsi && NsisResidualInstall.RemovalName(visibleNames) is { } displayName)
            Program.TryWriteNsisReason(displayName);
        return mode;
    }

    private void PublishSettings(string source)
    {
        if (!Exists(Config)) PublishFile(Path.Combine(source, "appsettings.json"), Config, replace: false);
        PublishFile(Path.Combine(source, "appsettings.example.json"), Example, replace: true);
        CheckState();
    }

    private async Task ApplyAsync(string version)
    {
        Trace($"preflight version={version}");
        CheckWork();
        Require(!File.Exists(Journal) && !Directory.Exists(Previous), "Обнаружена незавершённая транзакция.");
        CheckPath(Payload, directory: true); // CheckWork already checked the complete tree.
        Require(Directory.Exists(root), "Отсутствует прежний программный каталог; требуется диагностика.");
        var inventory = NsisPayloadSwap.ReadInventory(Payload, Manifest);
        var actualFiles = Directory.EnumerateFiles(Payload, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(Payload, path).Replace('\\', '/'))
            .Where(path => !Equal(path, Manifest) && !Equal(path, "uninstall.exe"));
        Require(inventory.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(actualFiles), "Неполная опись нового комплекта.");
        Require(inventory.ContainsKey("WebAssistant.exe") && inventory.ContainsKey("WebAssistant.UpgradePreflight.exe") &&
            inventory.Keys.Any(path => path.EndsWith("NAPS2.Worker.exe", StringComparison.OrdinalIgnoreCase)), "Неполный payload.");
        foreach (var (relative, hash) in inventory)
            Require(Hash(Path.Combine(Payload, relative)) == hash, $"Не совпадает SHA-256: {relative}.");
        CheckPath(Path.Combine(Payload, "uninstall.exe"), directory: false);
        Require(NsisUpgradeDecision.ParseVersion(FileVersionInfo.GetVersionInfo(Path.Combine(Payload, "WebAssistant.exe")).ProductVersion) ==
            NsisUpgradeDecision.ParseVersion(version), "Не совпадает версия нового payload.");
        var meta = NsisUpgradeJournal.ReadFields(Path.Combine(Work, "upgrade-metadata.txt"), 3);
        CheckState();
        Require(Inspect(version) == NsisInstallMode.Upgrade, "Владелец изменился перед остановкой службы.");
        var old = environment.TryGetWebAssistantService()!;
        Require(old.State is ServiceState.Running or ServiceState.Stopped, "Служба в переходном состоянии.");
        if (old.State == ServiceState.Running) VerifyRootVersion(InstalledVersion()!);
        using var arp = machine.OpenSubKey(Arp, writable: true)!;
        using var scm = machine.OpenSubKey(Service)!;
        var oldExample = Exists(Example);
        var seedExample = Path.Combine(Work, "appsettings.example.json");
        CheckPath(seedExample, directory: false);
        CheckPath(Path.Combine(Work, "appsettings.json"), directory: false);
        if (oldExample)
        {
            // Avoid stopping a healthy service for a predictable sharing failure.
            // A later lock is still possible; rollback independently restores the service.
            try
            {
                if (Hash(Example) != Hash(seedExample))
                    using (File.Open(Example, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                File.Copy(Example, PreviousExample);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace($"preflight-example-fail type={error.GetType().Name} reason={error.Message}");
                throw;
            }
        }
        var journal = NsisUpgradeJournal.Parse([
            StringValue(arp, "DisplayVersion"), StringValue(arp, "DisplayName"), StringValue(arp, "Publisher"),
            StringValue(scm, "DisplayName"), StringValue(scm, "Description"),
            old.State == ServiceState.Running ? "1" : "0", oldExample ? "1" : "0", version,
            arp.GetValue(InventoryMarker) as string ?? "", Hash(Path.Combine(Payload, Manifest))]);
        CheckBeforeInstall();
        // Flush the complete recovery record before any service/file/registry mutation.
        WriteFields(Journal, journal.ToFields());
        Trace($"begin from={journal.PreviousVersion} to={version} running={journal.WasRunning}");
        var stage = "stop";
        try
        {
            await StopAsync();
            Trace("stopped");
            stage = "activate";
            NsisResidualInstall.AssertNoProductProcesses(root);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
            NsisPayloadSwap.Activate(root, Payload, Previous);
            Trace($"activated version={version}");
            stage = "example";
            PublishSettings(Work);
            stage = "metadata";
            await SetServiceMetadataAsync(meta[0], meta[1]);
            stage = "start";
            Trace($"start-attempt version={version}");
            await StartAsync();
            await VerifyHealthAsync(version);
            stage = "state-acl";
            CheckState(); // Runtime may have created configuration or daily logs.
            stage = "registration";
            SetRegistration(arp, version, meta[0], meta[2], journal.IncomingInventory);
            WriteFields(Committed, [version]);
        }
        catch (Exception failure)
        {
            Trace($"failure stage={stage} type={failure.GetType().Name} reason={failure.Message}");
            try { await RecoverAsync(); }
            catch (Exception recovery)
            {
                throw new AggregateException($"Ошибка обновления ({stage}): {failure.Message}. " +
                    $"Восстановление не завершено: {recovery.Message}. Сохраните {Work} и журнал; устраните причину.", failure, recovery);
            }
            throw;
        }
        Trace($"committed version={version}");
        // After durable commit, cleanup errors must never roll back the new version.
        try { FinishCommitted(journal); }
        catch (Exception error)
        {
            Trace($"cleanup-fail type={error.GetType().Name}");
            throw new UpgradePreflightException($"Версия {version} установлена; очистка не завершена: {error.Message}. Повторите запуск после устранения причины.");
        }
        Program.TryWriteDiagnostic($"nsis-upgrade-pass version={version}");
    }

    private async Task RecoverAsync()
    {
        if (!Exists(Work)) return;
        CheckPath(Path.GetDirectoryName(root)!, directory: true);
        CheckTree(Work);
        switch (NsisPayloadSwap.IdentifyWork(Work))
        {
            case NsisPayloadSwap.WorkIdentity.Empty:
                Directory.Delete(Work);
                return;
            case NsisPayloadSwap.WorkIdentity.InterruptedLegacyMarker:
                // v0.3.122 writes this marker before anything else. Preserve the
                // exact partial bytes rather than deleting an unproven tree.
                var installed = InstalledVersion();
                Require(installed is not null && Inspect(installed) == NsisInstallMode.Upgrade,
                    $"Не подтверждён владелец прерванной подготовки: {Work}.");
                PreserveResidual(Work);
                return;
        }
        CheckWork();
        Require(!(Exists(Committed) && Exists(Restored)), $"Противоречивые маркеры: {Work}.");
        if (!Exists(Journal))
        {
            Require(!Exists(Previous) && (!(Exists(Committed) || Exists(Restored)) || !Exists(Payload)),
                $"Противоречивое состояние без журнала: {Work}.");
            if (Exists(Committed))
                Require(NsisUpgradeDecision.ParseVersion(NsisUpgradeJournal.ReadFields(Committed, 1)[0]) is not null,
                    "Повреждён маркер завершения.");
            if (Exists(Restored))
                Require(NsisUpgradeJournal.IsHash(NsisUpgradeJournal.ReadFields(Restored, 1)[0]),
                    "Повреждён маркер восстановления.");
            CleanupWork();
            return;
        }
        var old = NsisUpgradeJournal.Read(Journal);
        Require(Inspect(old.IncomingVersion, recovering: true) == NsisInstallMode.Upgrade &&
            (Equal(InstalledVersion(), old.PreviousVersion) || Equal(InstalledVersion(), old.IncomingVersion)),
            "Не подтверждён владелец незавершённого обновления.");
        if (Exists(Committed))
        {
            Require(NsisUpgradeJournal.ReadFields(Committed, 1)[0] == old.IncomingVersion &&
                Equal(InstalledVersion(), old.IncomingVersion) && !Exists(Payload),
                "Не подтверждена завершённая транзакция.");
            VerifyRootVersion(old.IncomingVersion);
            FinishCommitted(old);
            return;
        }
        if (Exists(Restored))
        {
            Require(NsisUpgradeJournal.ReadFields(Restored, 1)[0] == old.IncomingInventory &&
                Equal(InstalledVersion(), old.PreviousVersion) && !Exists(Previous),
                "Не подтверждено завершённое восстановление.");
            CheckTree(root);
            if (old.WasRunning || Exists(Path.Combine(root, "WebAssistant.exe")))
                VerifyRootVersion(old.PreviousVersion);
            FinishRestored(old);
            return;
        }

        // Verify the exact rename state before stopping anything. No start is
        // permitted unless the previous tree and owner have been established.
        var phase = NsisPayloadSwap.GetPhase(root, Payload, Previous);
        if (Exists(root)) CheckTree(root);
        var oldDirectory = phase == NsisPayloadSwap.Phase.BeforeOrRestored ? root : Previous;
        if (old.WasRunning || Exists(Path.Combine(oldDirectory, "WebAssistant.exe")))
            VerifyTreeVersion(oldDirectory, old.PreviousVersion);
        if (phase == NsisPayloadSwap.Phase.NewActive) VerifyRootVersion(old.IncomingVersion);
        if (phase != NsisPayloadSwap.Phase.BeforeOrRestored)
        {
            await StopAsync();
            NsisResidualInstall.AssertNoProductProcesses(root);
        }
        NsisPayloadSwap.Restore(root, Payload, Previous);
        CheckTree(root);
        if (old.WasRunning || Exists(Path.Combine(root, "WebAssistant.exe")))
            VerifyRootVersion(old.PreviousVersion);
        Trace($"rollback-tree version={old.PreviousVersion}");

        await NsisRecoverySteps.CompleteAsync(
            () => { CheckState(); RemoveConfigTemp(Config); },
            () =>
            {
                CheckState();
                RemoveConfigTemp(Example);
                if (old.HadExample) PublishFile(PreviousExample, Example, replace: true);
                else if (Exists(Example)) File.Delete(Example);
            },
            () => SetServiceMetadataAsync(old.ServiceName, old.ServiceDescription),
            () =>
            {
                using var arp = machine.OpenSubKey(Arp, writable: true)!;
                SetRegistration(arp, old.PreviousVersion, old.DisplayName, old.Publisher, old.PreviousInventory);
            },
            async () =>
            {
                // A failed ancillary step is not permission to start an
                // ambiguous executable or a foreign service.
                Require(Inspect(old.IncomingVersion, recovering: true) == NsisInstallMode.Upgrade,
                    "Изменилась идентичность службы.");
                if (old.WasRunning)
                {
                    CheckState();
                    VerifyRootVersion(old.PreviousVersion);
                    await StartAsync();
                    await VerifyHealthAsync(old.PreviousVersion);
                    CheckState();
                }
                else if (environment.TryGetWebAssistantService()?.State != ServiceState.Stopped)
                    await StopAsync();
                Trace($"rollback-state version={old.PreviousVersion} running={old.WasRunning}");
            },
            Trace);
        // Newly seeded active config is retained. Only after every required
        // step succeeds may the journal be retired and staged files pruned.
        WriteFields(Restored, [old.IncomingInventory]);
        Trace($"rollback-complete version={old.PreviousVersion}");
        FinishRestored(old);
    }

    private string? InstalledVersion()
    {
        using var key = machine.OpenSubKey(Arp);
        return key?.GetValue("DisplayVersion") as string;
    }

    private void VerifyRootVersion(string version) => VerifyTreeVersion(root, version);

    private static void VerifyTreeVersion(string directory, string version)
    {
        CheckTree(directory);
        var exe = Path.Combine(directory, "WebAssistant.exe");
        CheckPath(exe, directory: false);
        Require(NsisUpgradeDecision.ParseVersion(FileVersionInfo.GetVersionInfo(exe).ProductVersion) == NsisUpgradeDecision.ParseVersion(version),
            "Версия программного комплекта не совпадает с журналом.");
    }

    private static string StringValue(RegistryKey key, string name) =>
        key.GetValue(name) as string ?? throw new UpgradePreflightException($"Нет {name}.");

    private static void SetRegistration(RegistryKey arp, string version, string name, string publisher, string inventory)
    {
        Set("DisplayVersion", version);
        Set("DisplayName", name);
        Set("Publisher", publisher);
        if (inventory.Length != 0) Set(InventoryMarker, inventory);
        else if (arp.GetValue(InventoryMarker) is not null) arp.DeleteValue(InventoryMarker);
        arp.Flush();

        void Set(string key, string value)
        {
            if (arp.GetValue(key) as string != value) arp.SetValue(key, value);
        }
    }

    private void FinishRestored(NsisUpgradeJournal old)
    {
        PreserveUnmanaged(Payload, old.IncomingInventory);
        File.Delete(Journal);
        CleanupWork();
    }

    private void FinishCommitted(NsisUpgradeJournal old)
    {
        PreserveUnmanaged(Previous, old.PreviousInventory);
        // Previous tree is gone; cleanup without a journal never touches the installation.
        File.Delete(Journal);
        CleanupWork();
    }

    private void PreserveUnmanaged(string directory, string manifestHash)
    {
        if (!Directory.Exists(directory)) return;
        // v0.3.121 has no trustworthy installed inventory: preserve its entire tree once.
        // Later versions remove only exact, unchanged managed files. Unknown or modified bytes survive.
        var manifest = Path.Combine(directory, Manifest);
        if (File.Exists(manifest) && manifestHash.Length == 64 && Hash(manifest) == manifestHash)
        {
            NsisPayloadSwap.PruneUnchanged(directory, NsisPayloadSwap.ReadInventory(directory, Manifest));
            File.Delete(Path.Combine(directory, "uninstall.exe"));
            File.Delete(manifest);
        }
        if (Directory.EnumerateFileSystemEntries(directory).Any())
        {
            PreserveResidual(directory);
        }
        else Directory.Delete(directory);
    }

    private void PreserveResidual(string directory)
    {
        var backup = root + ".residual-" + Guid.NewGuid().ToString("N");
        Directory.Move(directory, backup);
        Program.TryWriteDiagnostic($"nsis-upgrade-preserved path={backup}");
        Console.WriteLine($"Сохранены прежние файлы: {backup}");
    }

    private void Trace(string message) => Program.TryWriteDiagnostic($"nsis-attempt id={attempt} {message}");

    private async Task StopAsync()
    {
        using var retained = new RetainedServiceProcessUpgradeEnvironment();
        var svc = retained.TryGetWebAssistantService();
        Require(svc is not null && Equal(svc.ExecutablePath, Path.Combine(root, "WebAssistant.exe")), "Изменилась идентичность службы.");
        await new UpgradePreflightOrchestrator(retained, new(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100))).RunAsync(CancellationToken.None);
    }

    private async Task StartAsync()
    {
        var status = environment.TryGetWebAssistantService()?.State;
        if (status == ServiceState.StopPending)
        {
            Require(await environment.WaitForServiceStoppedAsync(TimeSpan.FromSeconds(15), CancellationToken.None), "Служба не остановилась.");
            status = ServiceState.Stopped;
        }
        if (status == ServiceState.Stopped) await ScAsync("start", "WebAssistant");
        for (var i = 0; i < 100; i++)
        {
            if (environment.TryGetWebAssistantService()?.State == ServiceState.Running) return;
            await Task.Delay(200);
        }
        throw new UpgradePreflightException("Служба не достигла Running.");
    }

    private async Task SetServiceMetadataAsync(string name, string description)
    {
        using var key = machine.OpenSubKey(Service)!;
        if ((string?)key.GetValue("DisplayName") != name)
            await ScAsync("config", "WebAssistant", "DisplayName=", name);
        if ((string?)key.GetValue("Description") != description)
            await ScAsync("description", "WebAssistant", description);
        Require((string?)key.GetValue("DisplayName") == name && (string?)key.GetValue("Description") == description,
            "Не совпадают метаданные SCM.");
    }

    private static async Task ScAsync(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            throw;
        }
        Require(process.ExitCode == 0, $"SCM {args[0]}: {process.ExitCode}.");
    }

    // Find the actual loopback listener by SCM PID, not by guessing a port or parsing user configuration.
    private async Task VerifyHealthAsync(string version)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(2) };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        do
        {
            var svc = environment.TryGetWebAssistantService();
            if (svc?.State == ServiceState.Running && svc.Process is not null)
            {
                foreach (var port in ListenerPorts(svc.Process.ProcessId))
                {
                    if (limit.IsCancellationRequested) break;
                    try
                    {
                        using var health = JsonDocument.Parse(await client.GetStringAsync($"http://127.0.0.1:{port}/v1/health", limit.Token));
                        using var diag = JsonDocument.Parse(await client.GetStringAsync($"http://127.0.0.1:{port}/v1/diag/info", limit.Token));
                        if (health.RootElement.GetProperty("status").GetString() == "ok" &&
                            NsisUpgradeDecision.ParseVersion(diag.RootElement.GetProperty("version").GetString()) == NsisUpgradeDecision.ParseVersion(version) &&
                            environment.TryGetWebAssistantService()?.Process == svc.Process && ListenerPorts(svc.Process.ProcessId).Contains(port)) return;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { }
                }
            }
            await Task.Delay(250);
        } while (!limit.IsCancellationRequested);
        throw new UpgradePreflightException("Не подтверждены health и версия службы.");
    }

    private static int[] ListenerPorts(int pid)
    {
        int size = 0;
        Require(GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0) == 122 && size > 0, "Не удалось получить таблицу TCP.");
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0) != 0) return [];
            var ports = new List<int>();
            for (var i = 0; i < Marshal.ReadInt32(buffer); i++)
            {
                var row = buffer + 4 + i * 24;
                if (Marshal.ReadInt32(row, 20) != pid || Marshal.ReadInt32(row, 4) != 0x0100007f) continue;
                var p = Marshal.ReadInt32(row, 8);
                ports.Add(((p & 255) << 8) | ((p >> 8) & 255));
            }
            return ports.ToArray();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, uint family, int tableClass, uint reserved);

    private void CheckWork()
    {
        CheckTree(Work);
        Require(NsisPayloadSwap.IdentifyWork(Work) == NsisPayloadSwap.WorkIdentity.Identified,
            $"Не подтверждён рабочий каталог обновления: {Work}. Не удаляйте его; сохраните журнал и обратитесь к администратору.");
        var directories = new[] { "payload", "previous", NsisPayloadSwap.Marker };
        var files = new[] { NsisPayloadSwap.LegacyMarker, "appsettings.json", "appsettings.example.json",
            "upgrade-metadata.txt", "previous-example", "journal", "journal.new",
            "committed", "committed.new", "restored", "restored.new" };
        foreach (var entry in Directory.EnumerateFileSystemEntries(Work))
        {
            var name = Path.GetFileName(entry);
            if (directories.Contains(name, StringComparer.OrdinalIgnoreCase)) CheckPath(entry, directory: true);
            else if (files.Contains(name, StringComparer.OrdinalIgnoreCase)) CheckPath(entry, directory: false);
            else throw new UpgradePreflightException($"Неизвестный объект в рабочем каталоге: {entry}. Сохраните его для диагностики.");
        }
    }

    private void CleanupWork()
    {
        // Delete the identity marker last, so interrupted cleanup can be retried.
        CheckWork();
        foreach (var entry in Directory.EnumerateFileSystemEntries(Work))
        {
            if (Equal(entry, WorkMarker) || Equal(entry, LegacyWorkMarker)) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        if (Exists(WorkMarker)) Directory.Delete(WorkMarker);
        if (Exists(LegacyWorkMarker)) File.Delete(LegacyWorkMarker);
        Directory.Delete(Work);
    }

    private void CleanupUnstarted()
    {
        if (!Exists(Work)) return;
        CheckWork();
        if (!Exists(Journal) && !Exists(Previous) && !Exists(Committed) && !Exists(Restored))
            CleanupWork();
    }

    private void CheckBeforeInstall(bool allowMissingDirectories = false)
    {
        CheckState(allowMissingDirectories);
        EnsureNoPendingSettings(Config, Example);
    }

    private void CheckState(bool allowMissingDirectories = false)
    {
        Trace($"state-acl-check missing-directories={allowMissingDirectories} journal={Exists(Journal)}");
        try
        {
            NsisStateSecurity.Check(state, allowMissingDirectories);
        }
        catch (Exception error)
        {
            Trace($"state-acl-fail reason={error.Message}");
            throw;
        }
    }

    private static void CheckTree(string path)
    {
        CheckPath(path, directory: true);
        CheckTrustedDirectory(path);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var a = File.GetAttributes(entry);
            Require((a & FileAttributes.ReparsePoint) == 0, $"Недопустимый reparse point: {entry}.");
            if ((a & FileAttributes.Directory) != 0) CheckTree(entry);
        }
    }

    private static void CheckTrustedDirectory(string path)
    {
        var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        static bool Trusted(IdentityReference? sid) => sid?.Value is "S-1-5-18" or "S-1-5-32-544";
        using var identity = WindowsIdentity.GetCurrent();
        Require(Trusted(acl.GetOwner(typeof(SecurityIdentifier))) || acl.GetOwner(typeof(SecurityIdentifier))?.Equals(identity.User) == true, $"Неподтверждённый владелец каталога: {path}.");
        const FileSystemRights mutation = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            Require(rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & mutation) == 0 || Trusted(rule.IdentityReference),
                $"Небезопасный ACL каталога: {path}.");
    }

    private static void CheckPath(string path, bool directory, bool missing = false)
    {
        if (!Exists(path)) { Require(missing, $"Отсутствует путь: {path}."); return; }
        var attr = File.GetAttributes(path);
        Require((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) ==
            (directory ? FileAttributes.Directory : 0), $"Недопустимый путь: {path}.");
    }
    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
    // Only rollback with a validated journal may remove a previous attempt’s temporary files.
    private static string TempFor(string destination) => destination + ".nsis-update.tmp";

    internal static void EnsureNoPendingSettings(string config, string example)
    {
        foreach (var destination in new[] { config, example })
            if (Exists(TempFor(destination)))
                throw new UpgradePreflightException($"nsis-config-temp path={TempFor(destination)}")
                {
                    UserMessage = "Найдены незавершённые файлы настроек. Не удаляйте их. Передайте журнал администратору."
                };
    }

    internal static void PublishFile(string source, string destination, bool replace)
    {
        CheckPath(source, directory: false);
        CheckPath(destination, directory: false, missing: true);
        // The old example may be shared for reading without delete access.
        // If already correct, replacing it is both unnecessary and unsafe.
        if (replace && Exists(destination) && Hash(source) == Hash(destination)) return;
        var temp = TempFor(destination);
        // Open outside the cleanup block: a name collision never gives us ownership.
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            using (var input = File.OpenRead(source))
                input.CopyTo(output);
            if (replace && File.Exists(destination)) File.Replace(temp, destination, null);
            else File.Move(temp, destination);
        }
        catch
        {
            try { if (Exists(temp)) File.Delete(temp); }
            catch (Exception cleanup) { Program.TryWriteDiagnostic($"nsis-file-cleanup-fail path={temp} type={cleanup.GetType().Name}"); }
            throw;
        }
    }
    private static void RemoveConfigTemp(string destination)
    {
        var temp = TempFor(destination);
        CheckPath(temp, directory: false, missing: true);
        if (Exists(temp)) File.Delete(temp);
    }
    private static void WriteFields(string file, string[] fields)
    {
        var temp = file + ".new";
        CheckPath(temp, directory: false, missing: true);
        if (Exists(temp)) File.Delete(temp);
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', fields.Select(field => Convert.ToBase64String(Encoding.UTF8.GetBytes(field)))) + "\n");
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, file);
    }
    private static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static void Require(bool condition, string message) { if (!condition) throw new UpgradePreflightException(message); }
}
