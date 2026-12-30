using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace WebAssistant.UpgradePreflight;

// Preserve residual files after ordinary uninstall. Never remove MSI registrations.
internal static class NsisResidualInstall
{
    // WiX v7 UpgradeCode namespace + UTF-16LE names: netkeep80.WebAssistant
    // and netkeep80.WebAssistant.Bundle. Same Ids in historical v0.3.21.
    internal const string MsiUpgradeCode = "{4E052CFF-105F-569B-BF3D-38CDC1578C02}";
    internal const string BundleUpgradeCode = "{4A3A85DA-5079-5751-BEA4-EB726EC30D60}";

    internal static bool IsBundleOwner(object? value)
    {
        var codes = value switch
        {
            string[] list => list,
            string text => new[] { text },
            _ => Array.Empty<string>()
        };
        return codes.Any(code => Guid.TryParse(code, out var guid) && guid == Guid.Parse(BundleUpgradeCode));
    }

    // A display name is a hint, never a proof of product identity.
    internal static string? RemovalName(IEnumerable<string> names)
    {
        var visible = names.Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return visible is [var name] && name.Length <= 200 && !string.IsNullOrWhiteSpace(name) &&
            !name.Any(char.IsControl) ? name.Trim() : null;
    }

    internal static bool IsInstallRoot(string? path, string root) =>
        !string.IsNullOrWhiteSpace(path) &&
        string.Equals(path.Trim().Trim('"').TrimEnd('\\', '/'), root.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    internal static void AssertNoProductProcesses(string root)
    {
        // Do not kill or run anything belonging to an old installation.
        // An unreadable identity is not evidence that the worker is unrelated.
        foreach (var name in new[] { "WebAssistant", "NAPS2.Worker" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (process.HasExited)
                        continue;
                    if (name == "WebAssistant")
                        throw new UpgradePreflightException("WebAssistant process still exists.");
                    var image = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(image) ||
                        Path.GetFullPath(image).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new UpgradePreflightException("Package-owned or unidentified scanner worker still exists.");
                }
            }
        }
    }

    // Move the entire ordinary directory without replacing or deleting any old byte.
    // Root is a fixed child of Program Files in production. No arbitrary path CLI.
    internal static string? PreserveRoot(string root, string stateConfigDirectory)
    {
        var attributes = GetAttributes(root);
        if (attributes is null)
            return null;
        RequireOrdinaryDirectory(root, attributes.Value);
        var parent = Path.GetDirectoryName(root) ?? throw new UpgradePreflightException("Invalid install root.");
        RequireOrdinaryDirectory(parent, File.GetAttributes(parent));

        // Do not follow junctions/symlinks. No old file is read or executed.
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var entryAttributes = File.GetAttributes(entry);
                if ((entryAttributes & FileAttributes.ReparsePoint) != 0)
                    throw new UpgradePreflightException("Residual tree contains a reparse point.");
                if ((entryAttributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
            }
        }

        // Historical configuration migration is not silently replaced by defaults.
        foreach (var legacy in Directory.EnumerateFiles(root, "appsettings*.json"))
        {
            var name = Path.GetFileName(legacy);
            if (name.Equals("appsettings.example.json", StringComparison.OrdinalIgnoreCase))
                continue;
            var active = GetAttributes(Path.Combine(stateConfigDirectory, name));
            if (active is null || (active.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new UpgradePreflightException("Legacy active configuration has not been preserved.");
        }

        var backup = root + ".residual-" + Guid.NewGuid().ToString("N");
        // Same parent/volume; Directory.Move refuses an existing destination.
        Directory.Move(root, backup);
        return backup;
    }

    private static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void RequireOrdinaryDirectory(string path, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new UpgradePreflightException($"Not an ordinary directory: {path}");
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern uint MsiEnumRelatedProductsW(string upgradeCode, uint reserved, uint index,
        StringBuilder productCode);
}
