using WebAssistant.UpgradePreflight;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class NsisUpgradeTests : IDisposable
{
    [Theory]
    [InlineData(false, false, false, null, "0.3.122", (int)NsisInstallMode.Clean)]
    [InlineData(false, true, false, null, "0.3.122", (int)NsisInstallMode.RemoveMsi)]
    [InlineData(false, true, true, null, "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, true, "0.3.99", "0.3.100", (int)NsisInstallMode.Upgrade)]
    [InlineData(true, false, true, "0.3.121.0", "0.3.121", (int)NsisInstallMode.Upgrade)]
    [InlineData(true, false, true, "0.3.122", "0.3.121", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, true, "0.3.121.1", "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, true, "unknown", "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, true, true, "0.3.121", "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, false, "0.3.121", "0.3.122", (int)NsisInstallMode.Upgrade)]
    [InlineData(false, false, true, null, "0.3.122", (int)NsisInstallMode.Blocked)]
    public void OwnerDecision(bool nsis, bool msi, bool hasService, string? installed, string incoming, int expected)
    {
        // Third flag means service exists: for NSIS it is confirmed, otherwise it is foreign.
        Assert.Equal((NsisInstallMode)expected, NsisUpgradeDecision.Decide(nsis, msi, hasService && !nsis, installed, incoming));
    }

    // Numeric masks and flags are tested on Linux too; native descriptor,
    // inheritance and installer lifecycle checks run on the Windows VM.
    [Theory]
    [InlineData("S-1-5-32-545", 0x00000002u, 0x00, false, true)]
    [InlineData("S-1-5-32-545", 0x00000002u, 0x09, false, false)]
    [InlineData("S-1-5-32-545", 0x00000002u, 0x09, true, true)]
    [InlineData("S-1-5-32-545", 0x00000002u, 0x1D, true, true)]
    [InlineData("S-1-5-32-545", 0x00000040u, 0x10, false, true)]
    [InlineData("S-1-5-32-545", 0x40000000u, 0x00, false, true)]
    [InlineData("S-1-5-32-545", 0x10000000u, 0x00, false, true)]
    [InlineData("S-1-5-32-545", 0x00040000u, 0x00, false, true)]
    [InlineData("S-1-5-32-545", 0x00080000u, 0x00, false, true)]
    [InlineData("S-1-5-32-545", 0x001200A9u, 0x03, true, false)]
    [InlineData("S-1-3-0", 0x001F01FFu, 0x0B, true, false)]
    [InlineData("S-1-3-0", 0x001F01FFu, 0x03, true, true)]
    [InlineData("S-1-5-18", 0x001F01FFu, 0x03, true, false)]
    [InlineData("S-1-5-32-544", 0x001F01FFu, 0x03, true, false)]
    public void StateAclDistinguishesCurrentAndFutureMutation(string sid, uint mask, int flags, bool future, bool expected)
    {
#pragma warning disable CA1416 // pure arithmetic only, no Windows API
        Assert.Equal(expected, NsisStateSecurity.IsDangerousAllow(sid, mask, (byte)flags, future));
#pragma warning restore CA1416
    }

    private readonly string sandbox = Path.Combine(Path.GetTempPath(), "wa-nsis-swap-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(0)] // before the first rename (stop/file lock failure)
    [InlineData(1)] // interrupted between renames
    [InlineData(2)] // new payload active, service start/registration failed
    [InlineData(3)] // interrupted rollback after new payload moved back
    public void RecoveryRestoresExactPreviousTree(int phase)
    {
        var root = Path.Combine(sandbox, "root");
        var staged = Path.Combine(sandbox, "staged");
        var previous = Path.Combine(sandbox, "previous");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(root, "managed.dll"), "old");
        File.WriteAllText(Path.Combine(root, "unknown.bin"), "user bytes");
        File.WriteAllText(Path.Combine(staged, "managed.dll"), "new");
        if (phase == 1) Directory.Move(root, previous);
        if (phase >= 2) NsisPayloadSwap.Activate(root, staged, previous);
        if (phase == 3) Directory.Move(root, staged);
        NsisPayloadSwap.Restore(root, staged, previous);
        NsisPayloadSwap.Restore(root, staged, previous); // interruption during rollback is retryable
        Assert.Equal("old", File.ReadAllText(Path.Combine(root, "managed.dll")));
        Assert.Equal("user bytes", File.ReadAllText(Path.Combine(root, "unknown.bin")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(staged, "managed.dll")));
        Assert.False(Directory.Exists(previous));
    }

    [Fact]
    public void AmbiguousRecoveryDoesNotRemoveAnything()
    {
        var root = Path.Combine(sandbox, "root");
        var staged = Path.Combine(sandbox, "staged");
        var previous = Path.Combine(sandbox, "previous");
        foreach (var dir in new[] { root, staged, previous }) Directory.CreateDirectory(dir);
        Assert.Throws<UpgradePreflightException>(() => NsisPayloadSwap.Restore(root, staged, previous));
        Assert.Equal(3, Directory.GetDirectories(sandbox).Length);
    }

    [Fact]
    public void MissingStagedAndRootMustNotMovePreviousTree()
    {
        var root = Path.Combine(sandbox, "root");
        var staged = Path.Combine(sandbox, "staged");
        var previous = Path.Combine(sandbox, "previous");
        Directory.CreateDirectory(previous);
        File.WriteAllText(Path.Combine(previous, "old.dll"), "old bytes");
        Assert.Throws<UpgradePreflightException>(() => NsisPayloadSwap.Restore(root, staged, previous));
        Assert.False(Directory.Exists(root));
        Assert.Equal("old bytes", File.ReadAllText(Path.Combine(previous, "old.dll")));
    }

    [Fact]
    public void RestoringEqualExampleDoesNotReplaceIt()
    {
        Directory.CreateDirectory(sandbox);
        var source = Path.Combine(sandbox, "previous-example");
        var destination = Path.Combine(sandbox, "appsettings.example.json");
        File.WriteAllText(source, "same bytes");
        File.WriteAllText(destination, "same bytes");
        File.SetLastWriteTimeUtc(source, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(destination, new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var before = File.GetLastWriteTimeUtc(destination);
        // Pure filesystem operation; NSIS entrypoints themselves remain Windows-only.
#pragma warning disable CA1416
        using var sharedRead = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        NsisUpgrade.PublishFile(source, destination, replace: true);
        Assert.Equal(before, File.GetLastWriteTimeUtc(destination));
        Assert.False(File.Exists(destination + ".nsis-update.tmp"));
#pragma warning restore CA1416
    }

    [Theory]
    [InlineData(0, (int)NsisPayloadSwap.WorkIdentity.Empty)]
    [InlineData(1, (int)NsisPayloadSwap.WorkIdentity.InterruptedLegacyMarker)]
    [InlineData(2, (int)NsisPayloadSwap.WorkIdentity.Identified)]
    [InlineData(3, (int)NsisPayloadSwap.WorkIdentity.Identified)]
    [InlineData(4, (int)NsisPayloadSwap.WorkIdentity.Unknown)]
    [InlineData(5, (int)NsisPayloadSwap.WorkIdentity.Unknown)]
    [InlineData(6, (int)NsisPayloadSwap.WorkIdentity.Unknown)]
    [InlineData(7, (int)NsisPayloadSwap.WorkIdentity.Unknown)]
    public void WorkIdentityDoesNotTreatPartialOrUnknownDataAsOwned(int fixture, int expected)
    {
        Directory.CreateDirectory(sandbox);
        var legacy = Path.Combine(sandbox, NsisPayloadSwap.LegacyMarker);
        var marker = Path.Combine(sandbox, NsisPayloadSwap.Marker);
        if (fixture is 1 or 5) File.WriteAllText(legacy, "WebAssistant.NSIS.");
        if (fixture is 2 or 6) File.WriteAllText(legacy, NsisPayloadSwap.LegacyMarkerText);
        if (fixture is 3 or 6 or 7) Directory.CreateDirectory(marker);
        if (fixture is 4 or 5) File.WriteAllText(Path.Combine(sandbox, "unknown"), "do not delete");
        if (fixture == 7) File.WriteAllText(Path.Combine(marker, "foreign"), "do not delete");
        Assert.Equal((NsisPayloadSwap.WorkIdentity)expected, NsisPayloadSwap.IdentifyWork(sandbox));
    }

    private static string[] ValidJournal() =>
        ["0.3.122", "old display", "old publisher", "old SCM", "description", "1", "0",
         "0.3.123", new string('a', 64), new string('b', 64)];

    [Fact]
    public void JournalRoundTripsExactV122Fields()
    {
        var fields = ValidJournal();
        var parsed = NsisUpgradeJournal.Parse(fields);
        Assert.Equal("0.3.122", parsed.PreviousVersion);
        Assert.True(parsed.WasRunning);
        Assert.False(parsed.HadExample);
        Assert.Equal(fields, parsed.ToFields());
        fields[8] = ""; // 0.3.121 has no trusted inventory
        Assert.Equal(fields, NsisUpgradeJournal.Parse(fields).ToFields());
    }

    [Theory]
    [InlineData(0, "bad")]
    [InlineData(5, "2")]
    [InlineData(6, "")]
    [InlineData(7, "0.3.121")]
    [InlineData(8, "bad hash")]
    [InlineData(9, "")]
    public void InvalidJournalIsRejected(int index, string replacement)
    {
        var fields = ValidJournal();
        fields[index] = replacement;
        Assert.Throws<UpgradePreflightException>(() => NsisUpgradeJournal.Parse(fields));
    }

    [Fact]
    public void IncompleteOrMalformedJournalIsRejected()
    {
        Assert.Throws<UpgradePreflightException>(() => NsisUpgradeJournal.Parse(ValidJournal()[..9]));
        Directory.CreateDirectory(sandbox);
        var path = Path.Combine(sandbox, "journal");
        File.WriteAllText(path, "!not base64!");
        Assert.Throws<UpgradePreflightException>(() => NsisUpgradeJournal.Read(path));
        File.WriteAllLines(path, ValidJournal().Select(value =>
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value))));
        Assert.Equal(ValidJournal(), NsisUpgradeJournal.Read(path).ToFields());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AncillaryFailuresDoNotSuppressRestoringOriginalServiceState(bool wasRunning)
    {
        var stages = new List<string>();
        var serviceRestored = false;
        var error = await Assert.ThrowsAsync<AggregateException>(() => NsisRecoverySteps.CompleteAsync(
            () => { },
            () => throw new IOException("example locked"),
            () => throw new InvalidOperationException("SCM metadata refused"),
            () => { },
            () => { serviceRestored = true; stages.Add(wasRunning ? "running" : "stopped"); return Task.CompletedTask; },
            stages.Add));
        Assert.True(serviceRestored);
        Assert.Contains("example locked", error.Message);
        Assert.Contains("SCM metadata refused", error.Message);
        Assert.Contains("rollback-registration-pass", stages);
        Assert.Contains("rollback-service-pass", stages);
        Assert.Contains(wasRunning ? "running" : "stopped", stages);
    }

    [Fact]
    public void ObsoleteExactFilesAreRemovedButUnknownAndModifiedBytesSurvive()
    {
        Directory.CreateDirectory(sandbox);
        var exact = Path.Combine(sandbox, "obsolete.dll");
        var modified = Path.Combine(sandbox, "modified.dll");
        var unknown = Path.Combine(sandbox, "user.bin");
        File.WriteAllText(exact, "managed");
        File.WriteAllText(modified, "user modified");
        File.WriteAllText(unknown, "user unknown");
        Directory.CreateDirectory(Path.Combine(sandbox, "user-empty"));
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("managed"u8));
        File.WriteAllLines(Path.Combine(sandbox, "manifest"), [$"{hash} obsolete.dll", $"{hash} modified.dll"]);
        NsisPayloadSwap.PruneUnchanged(sandbox, NsisPayloadSwap.ReadInventory(sandbox, "manifest"));
        Assert.False(File.Exists(exact));
        Assert.Equal("user modified", File.ReadAllText(modified));
        Assert.Equal("user unknown", File.ReadAllText(unknown));
        Assert.True(Directory.Exists(Path.Combine(sandbox, "user-empty")));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("C:/outside")]
    [InlineData("a/../outside")]
    [InlineData("file.")]
    [InlineData("uninstall.exe")]
    [InlineData("CON.dll")]
    public void InvalidInventoryCannotEscapeTree(string relative)
    {
        Directory.CreateDirectory(sandbox);
        File.WriteAllText(Path.Combine(sandbox, "manifest"), new string('a', 64) + " " + relative);
        Assert.Throws<UpgradePreflightException>(() => NsisPayloadSwap.ReadInventory(sandbox, "manifest"));
    }

    public void Dispose() { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); }

    [Fact]
    public void ContradictoryIdentityAlwaysBlocks()
    {
        Assert.Equal(NsisInstallMode.Blocked, NsisUpgradeDecision.Decide(true, false, true, "0.3.121", "0.3.122"));
    }
}
