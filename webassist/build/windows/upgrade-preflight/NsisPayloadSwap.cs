using System.Security.Cryptography;

namespace WebAssistant.UpgradePreflight;

// The journal is durable before Activate. The three directory names describe
// every intermediate rename state, including interruption during Restore.
internal static class NsisPayloadSwap
{
    internal static void Activate(string root, string staged, string previous)
    {
        Directory.Move(root, previous);
        Directory.Move(staged, root);
    }

    internal static void Restore(string root, string staged, string previous)
    {
        if (Directory.Exists(previous))
        {
            if (Directory.Exists(root))
            {
                if (Directory.Exists(staged))
                    throw new UpgradePreflightException("Неоднозначное состояние программных каталогов.");
                Directory.Move(root, staged);
            }
            Directory.Move(previous, root);
        }
        if (!Directory.Exists(root) || !Directory.Exists(staged))
            throw new UpgradePreflightException("Не удалось определить прежний комплект.");
    }
    // Only the exact bytes named by the trusted old inventory are disposable.
    internal static void PruneUnchanged(string directory, IReadOnlyDictionary<string, string> inventory)
    {
        foreach (var (relative, hash) in inventory)
        {
            var file = Path.Combine(directory, relative);
            try
            {
                if (!File.Exists(file)) continue;
                string actual;
                using (var stream = File.OpenRead(file)) actual = Convert.ToHexStringLower(SHA256.HashData(stream));
                if (actual == hash) File.Delete(file);
            }
            catch (IOException) { /* preserve locked files with other residuals */ }
            catch (UnauthorizedAccessException) { /* preserve inaccessible bytes */ }
        }
        var managedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in inventory.Keys)
        {
            var parent = Path.GetDirectoryName(Path.Combine(directory, relative));
            while (parent is not null && !parent.Equals(directory, StringComparison.OrdinalIgnoreCase))
            {
                managedDirectories.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }
        foreach (var dir in managedDirectories.OrderByDescending(p => p.Length))
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    internal static Dictionary<string, string> ReadInventory(string directory, string manifest)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(Path.Combine(directory, manifest)))
        {
            var parts = line.Split(' ', 2);
            if (parts.Length != 2 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit) ||
                !parts[1].Split('/').All(AllowedSegment) ||
                parts[1].Equals(manifest, StringComparison.OrdinalIgnoreCase) || parts[1].Equals("uninstall.exe", StringComparison.OrdinalIgnoreCase) ||
                !entries.TryAdd(parts[1], parts[0])) throw new UpgradePreflightException("Недопустимая опись NSIS.");
        }
        return entries;
    }
    private static bool AllowedSegment(string part)
    {
        if (part.Length == 0 || part.EndsWith('.') || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        var name = part.Split('.')[0].ToUpperInvariant();
        return name is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) && name[3] is >= '1' and <= '9');
    }
}
