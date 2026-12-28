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

// NSIS-only transaction. The canonical WiX preflight/migration is unchanged.
[SupportedOSPlatform("windows")]
internal sealed class NsisUpgrade
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Arp = Uninstall + @"\WebAssistant.NSIS";
    private const string Service = @"SYSTEM\CurrentControlSet\Services\WebAssistant";
    private const string Manifest = ".nsis-managed-files";
    private const string InventoryMarker = "NsisManagedInventory";
    private static readonly string[] ArpFields = ["DisplayVersion", "DisplayName", "Publisher"];
    private readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WebAssistant");
    private readonly string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WebAssistant");
    private string Work => root + ".nsis-update";
    private string Payload => Path.Combine(Work, "payload");
    private string Previous => Path.Combine(Work, "previous");
    private string Config => Path.Combine(state, "config", "appsettings.json");
    private string Example => Path.Combine(state, "config", "appsettings.example.json");
    private string Journal => Path.Combine(Work, "journal");
    private string WorkMarker => Path.Combine(Work, ".nsis-work");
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
            if (command == "--inspect-nsis")
            {
                await self.RecoverAsync();
                return (int)self.Inspect(version);
            }
            Require(self.Inspect(version) == NsisInstallMode.Upgrade, "Владелец изменился перед обновлением.");
            await self.ApplyAsync(version);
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
                    conflict |= view != RegistryView.Registry64;
                    continue;
                }
                if (NsisResidualInstall.IsBundleOwner(owner.GetValue("BundleUpgradeCode"))) msi = true;
                else if (!msiProducts.Contains(name) && NsisResidualInstall.IsInstallRoot(owner.GetValue("InstallLocation") as string, root)) conflict = true;
            }
        }
        var service = environment.TryGetWebAssistantService(); // 1072 and query failures fail closed
        using var serviceKey = machine.OpenSubKey(Service);
        var expectedService = service is not null && serviceKey is not null &&
            Equal(serviceKey.GetValue("ImagePath") as string, QuotedExe) &&
            Equal(service.ExecutablePath, Path.Combine(root, "WebAssistant.exe")) &&
            Equal(serviceKey.GetValue("ObjectName") as string, "LocalSystem") &&
            serviceKey.GetValue("Type") is int type && type == 16 &&
            (service.Process is null || Equal(service.Process.ImagePath, Path.Combine(root, "WebAssistant.exe")));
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
        return mode;
    }

    private async Task ApplyAsync(string version)
    {
        CheckWork();
        Require(!File.Exists(Journal) && !Directory.Exists(Previous), "Обнаружена незавершённая транзакция.");
        CheckTree(Payload);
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
        var meta = ReadFields(Path.Combine(Work, "upgrade-metadata.txt"), 3);
        CheckState();
        Require(Inspect(version) == NsisInstallMode.Upgrade, "Владелец изменился перед остановкой службы.");
        var old = environment.TryGetWebAssistantService()!;
        Require(old.State is ServiceState.Running or ServiceState.Stopped, "Служба в переходном состоянии.");
        using var arp = machine.OpenSubKey(Arp, writable: true)!;
        using var scm = machine.OpenSubKey(Service)!;
        var before = ArpFields.Select(key => arp.GetValue(key) as string ?? throw new UpgradePreflightException($"Нет {key}.")).ToArray();
        Require(!Exists(Config + ".nsis-update.tmp") && !Exists(Example + ".nsis-update.tmp"), "Занято имя временного файла конфигурации.");
        var oldExample = File.Exists(Example);
        if (oldExample) File.Copy(Example, Path.Combine(Work, "previous-example"));
        // Flush the complete recovery record before any service/file/registry mutation.
        WriteFields(Journal, [.. before, (string)scm.GetValue("DisplayName")!, (string)scm.GetValue("Description")!,
            old.State == ServiceState.Running ? "1" : "0", oldExample ? "1" : "0", version,
            arp.GetValue(InventoryMarker) as string ?? "", Hash(Path.Combine(Payload, Manifest))]);
        try
        {
            await StopAsync();
            NsisResidualInstall.AssertNoProductProcesses(root);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
            NsisPayloadSwap.Activate(root, Payload, Previous);
            if (!File.Exists(Config)) PublishFile(Path.Combine(Work, "appsettings.json"), Config, replace: false);
            PublishFile(Path.Combine(Work, "appsettings.example.json"), Example, replace: true);
            await SetServiceMetadataAsync(meta[0], meta[1]);
            await StartAsync();
            await VerifyHealthAsync(version);
            arp.SetValue("DisplayVersion", version);
            arp.SetValue("DisplayName", meta[0]);
            arp.SetValue("Publisher", meta[2]);
            arp.SetValue(InventoryMarker, Hash(Path.Combine(root, Manifest)));
            arp.Flush();
            WriteFields(Committed, [version]);
        }
        catch
        {
            await RecoverAsync();
            throw;
        }
        // Commit is durable; failed cleanup is recoverable on the next launch, not rollback.
        FinishCommitted();
        Program.TryWriteDiagnostic($"nsis-upgrade-pass version={version}");
    }

    private async Task RecoverAsync()
    {
        if (!Exists(Work)) return;
        CheckPath(Work, directory: true);
        CheckTrustedDirectory(Work);
        if (!Directory.EnumerateFileSystemEntries(Work).Any()) { Directory.Delete(Work); return; }
        CheckWork();
        if (!File.Exists(Journal))
        {
            Require(!Directory.Exists(Previous), "Неизвестное состояние резервной копии.");
            CleanupWork(); // only our protected, identified staging tree
            return;
        }
        var old = ReadFields(Journal, 10);
        Require(Inspect(old[7], recovering: true) == NsisInstallMode.Upgrade, "Не подтверждён владелец незавершённого обновления.");
        CheckState();
        if (File.Exists(Committed)) { FinishCommitted(); return; }
        if (File.Exists(Restored)) { FinishRestored(); return; }
        RemoveConfigTemp(Config);
        RemoveConfigTemp(Example);
        if (Directory.Exists(Previous))
        {
            await StopAsync();
            NsisResidualInstall.AssertNoProductProcesses(root);
            NsisPayloadSwap.Restore(root, Payload, Previous);
        }
        Require(Directory.Exists(root) && Directory.Exists(Payload), "Не удалось определить прежний комплект.");
        if (old[6] == "1") PublishFile(Path.Combine(Work, "previous-example"), Example, replace: true);
        else if (File.Exists(Example)) File.Delete(Example);
        // Newly seeded active config is deliberately retained; never delete active configuration.
        await SetServiceMetadataAsync(old[3], old[4]);
        using var arp = machine.OpenSubKey(Arp, writable: true)!;
        for (var i = 0; i < ArpFields.Length; i++) arp.SetValue(ArpFields[i], old[i]);
        if (old[8].Length != 0) arp.SetValue(InventoryMarker, old[8]);
        else arp.DeleteValue(InventoryMarker, throwOnMissingValue: false);
        arp.Flush();
        if (old[5] == "1") await StartAsync();
        else await StopAsync();
        // Remove journal first only after restoration. A retry then discards staging, never old payload.
        // The staged tree can have acquired unknown files during the failed start.
        WriteFields(Restored, [old[9]]);
        FinishRestored();
    }

    private void FinishRestored()
    {
        PreserveUnmanaged(Payload, ReadFields(Restored, 1)[0]);
        File.Delete(Journal);
        CleanupWork();
    }

    private void FinishCommitted()
    {
        PreserveUnmanaged(Previous, ReadFields(Journal, 10)[8]);
        // No previous tree remains; retire the journal first. Recovery of a partly
        // deleted staging directory with no journal never touches the installation.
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
            var backup = root + ".residual-" + Guid.NewGuid().ToString("N");
            Directory.Move(directory, backup);
            Program.TryWriteDiagnostic($"nsis-upgrade-preserved path={backup}");
            Console.WriteLine($"Сохранены прежние файлы: {backup}");
        }
        else Directory.Delete(directory);
    }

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
        await ScAsync("config", "WebAssistant", "DisplayName=", name);
        await ScAsync("description", "WebAssistant", description);
        using var key = machine.OpenSubKey(Service)!;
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
        CheckPath(WorkMarker, directory: false);
        Require(File.ReadAllText(WorkMarker) == "WebAssistant.NSIS.Update.v1", "Не подтверждён рабочий каталог обновления.");
    }
    private void CleanupWork()
    {
        // Delete the identity marker last, so interrupted cleanup can be retried.
        foreach (var entry in Directory.EnumerateFileSystemEntries(Work))
        {
            if (Equal(entry, WorkMarker)) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        File.Delete(WorkMarker);
        Directory.Delete(Work);
    }
    private void CheckState()
    {
        CheckPath(Path.GetDirectoryName(state)!, directory: true);
        foreach (var path in new[] { state, Path.Combine(state, "config"), Path.Combine(state, "logs"), Path.Combine(state, "data") })
            CheckPath(path, directory: true);
        CheckTrustedDirectory(state);
        CheckTrustedDirectory(Path.GetDirectoryName(Config)!);
        CheckPath(Config, directory: false, missing: true);
        CheckPath(Example, directory: false, missing: true);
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
    private static void PublishFile(string source, string destination, bool replace)
    {
        CheckPath(source, directory: false);
        CheckPath(destination, directory: false, missing: true);
        var temp = destination + ".nsis-update.tmp";
        Require(!Exists(temp), "Занято имя временного файла конфигурации.");
        try
        {
            File.Copy(source, temp, overwrite: false);
            if (replace && File.Exists(destination)) File.Replace(temp, destination, null);
            else File.Move(temp, destination);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static void RemoveConfigTemp(string destination)
    {
        var temp = destination + ".nsis-update.tmp";
        CheckPath(temp, directory: false, missing: true);
        if (Exists(temp)) File.Delete(temp);
    }
    private static string[] ReadFields(string file, int count)
    {
        var fields = File.ReadAllLines(file).Select(line => Encoding.UTF8.GetString(Convert.FromBase64String(line))).ToArray();
        Require(fields.Length == count, $"Неполная запись: {file}.");
        return fields;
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
