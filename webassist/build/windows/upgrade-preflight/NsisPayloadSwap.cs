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

    internal enum Phase { BeforeOrRestored, OldMoved, NewActive }

    internal static Phase GetPhase(string root, string staged, string previous) =>
        (Directory.Exists(root), Directory.Exists(staged), Directory.Exists(previous)) switch
        {
            (true, true, false) => Phase.BeforeOrRestored,
            (false, true, true) => Phase.OldMoved,
            (true, false, true) => Phase.NewActive,
            _ => throw new UpgradePreflightException("Неоднозначное состояние программных каталогов.")
        };

    internal static void Restore(string root, string staged, string previous)
    {
        var phase = GetPhase(root, staged, previous); // validate before either rename
        if (phase == Phase.NewActive) Directory.Move(root, staged);
        if (phase != Phase.BeforeOrRestored) Directory.Move(previous, root);
    }

    // Called only for an ordinary, ACL-checked work tree. The v2 marker is an
    // empty directory created atomically, so it cannot contain a partial write.
    internal const string LegacyMarker = ".nsis-work";
    internal const string Marker = ".nsis-work-v2";
    internal const string LegacyMarkerText = "WebAssistant.NSIS.Update.v1";
    internal enum WorkIdentity { Empty, Identified, InterruptedLegacyMarker, Unknown }
    internal static WorkIdentity IdentifyWork(string work)
    {
        var entries = Directory.GetFileSystemEntries(work);
        if (entries.Length == 0) return WorkIdentity.Empty;
        var legacy = Path.Combine(work, LegacyMarker);
        var marker = Path.Combine(work, Marker);
        if (Directory.Exists(marker) && !Directory.EnumerateFileSystemEntries(marker).Any() &&
            !File.Exists(legacy) && !Directory.Exists(legacy))
            return WorkIdentity.Identified;
        if (File.Exists(legacy) && !File.Exists(marker) && !Directory.Exists(marker) &&
            new FileInfo(legacy).Length <= LegacyMarkerText.Length)
        {
            var bytes = File.ReadAllBytes(legacy);
            var expected = System.Text.Encoding.ASCII.GetBytes(LegacyMarkerText);
            if (bytes.SequenceEqual(expected)) return WorkIdentity.Identified;
            if (entries.Length == 1 && bytes.SequenceEqual(expected.Take(bytes.Length)))
                return WorkIdentity.InterruptedLegacyMarker;
        }
        return WorkIdentity.Unknown;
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
