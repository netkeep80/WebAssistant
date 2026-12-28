namespace WebAssistant.UpgradePreflight;

internal enum NsisInstallMode { Clean = 0, Blocked = 1, RemoveMsi = 2, Upgrade = 3 }

internal static class NsisUpgradeDecision
{
    internal static Version? ParseVersion(string? text)
    {
        if (text is null || !Version.TryParse(text, out var version) || version.Build < 0 ||
            version.Revision > 0 || version.Major > ushort.MaxValue || version.Minor > ushort.MaxValue ||
            version.Build > ushort.MaxValue || (text != version.ToString(3) && text != version.ToString(3) + ".0"))
            return null;
        return new Version(version.Major, version.Minor, version.Build);
    }

    internal static NsisInstallMode Decide(bool nsis, bool msi, bool conflict, string? installed, string incoming)
    {
        var next = ParseVersion(incoming);
        if (conflict || next is null || (nsis && msi)) return NsisInstallMode.Blocked;
        if (msi) return NsisInstallMode.RemoveMsi;
        if (!nsis) return NsisInstallMode.Clean;
        var old = ParseVersion(installed);
        return old is not null && old <= next ? NsisInstallMode.Upgrade : NsisInstallMode.Blocked;
    }
}
