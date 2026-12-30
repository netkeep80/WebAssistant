using System.Security.AccessControl;
using WebAssistant.UpgradePreflight;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class NsisUpgradeTests : IDisposable
{
    [Fact]
    public void WorkerImageDeniedAcceptsOnlyConfirmedExitOnTheSameHandle()
    {
        var calls = 0;
        WindowsUpgradeEnvironment.CheckImageFailure(42, 17, true, 5, timeout =>
        {
            calls++;
            Assert.InRange(timeout, 1u, 1000u);
            return 0; // WAIT_OBJECT_0
        });
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true, 5, 258)] // WAIT_TIMEOUT
    [InlineData(true, 5, -1)]  // WAIT_FAILED
    [InlineData(false, 5, 0)]  // service
    [InlineData(true, 87, 0)]  // other error
    public void UnconfirmedImageFailsClosed(bool worker, int error, int result)
    {
        var calls = 0;
        var failure = Assert.Throws<UpgradePreflightException>(() =>
            WindowsUpgradeEnvironment.CheckImageFailure(42, 17, worker, error, _ =>
            {
                calls++;
                return unchecked((uint)result);
            }));
        Assert.Equal(worker && error == 5 ? 1 : 0, calls);
        Assert.Contains("pid=42", failure.Message);
        if (result == 258)
        {
            Assert.Contains("processWait=0x00000102", failure.Message);
            Assert.Contains("повторите", WebAssistant.UpgradePreflight.Program.NsisReason(failure));
        }
    }

    [Fact]
    public void NsisShowsUserReasonEvenWhenDiagnosticPathContains1072()
    {
        var error = new UpgradePreflightException(@"path=C:\data\1072") { UserMessage = "Проверьте доступ." };
        Assert.Equal(error.UserMessage, WebAssistant.UpgradePreflight.Program.NsisReason(error));
        var recovery = new AggregateException("Откат", error);
        var message = WebAssistant.UpgradePreflight.Program.NsisReason(recovery);
        Assert.Contains("Восстановление не завершено", message);
        Assert.DoesNotContain("1072", message);
    }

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
    [InlineData("S-1-5-32-545", 0x00000116u, 0x12, false, true)]
    [InlineData("S-1-5-32-545", 0x00000116u, 0x12, true, true)]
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingSettingsSurviveRepeatedChecksAndPublicationCollision(bool example)
    {
        Directory.CreateDirectory(sandbox);
        var config = Path.Combine(sandbox, "appsettings.json");
        var sample = Path.Combine(sandbox, "appsettings.example.json");
        var target = example ? sample : config;
        var pending = target + ".nsis-update.tmp";
        var source = Path.Combine(sandbox, "seed");
        File.WriteAllText(source, "new");
        File.WriteAllText(config, "original");
        File.WriteAllText(pending, "unknown");
#pragma warning disable CA1416 // Pure file operations, also exercised on Linux.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = Assert.Throws<UpgradePreflightException>(() => NsisUpgrade.EnsureNoPendingSettings(config, sample));
            Assert.Contains(pending, error.Message);
            Assert.ThrowsAny<IOException>(() => NsisUpgrade.PublishFile(source, target, example));
            Assert.Equal("unknown", File.ReadAllText(pending));
            Assert.Equal("original", File.ReadAllText(config));
            Assert.False(File.Exists(sample));
            Assert.Single(Directory.GetFiles(sandbox, "*.tmp"));
        }
        File.Move(pending, pending + ".saved");
        NsisUpgrade.EnsureNoPendingSettings(config, sample);
#pragma warning restore CA1416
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

// These are actual NTFS preconditions for NSIS file publication, exercised by
// the existing Windows FilePublicationTests CI selection. No product paths,
// registry, service, or pre-existing ACL are changed.
public sealed class NsisStateFilePublicationTests
{
    private const string TrustedDirectory = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    private const string TrustedFile = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";

    [Fact]
    public void ReportedLegacyInheritedContainerWriteIsStillRejectedByCurrentStrictPolicy()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Exact ACE through NTFS inheritance. A private BA-owned fixture parent
        // replaces ProgramData (whose reported owner is SYSTEM).
        WithState((parent, state) =>
        {
            static RawSecurityDescriptor Descriptor(string path) => new(AclOf(path));
            static CommonAce ReportedAce(string path) => Assert.Single(
                Descriptor(path).DiscretionaryAcl!.OfType<CommonAce>(), ace =>
                    ace.AceQualifier == AceQualifier.AccessAllowed &&
                    ace.SecurityIdentifier.Value == "S-1-5-32-545" && ace.AccessMask == 0x116);

            Assert.Equal(AceFlags.ContainerInherit, ReportedAce(parent).AceFlags);
            var dirs = new[] { state, Path.Combine(state, "config"), Path.Combine(state, "logs"), Path.Combine(state, "data") };
            var files = new[] { Path.Combine(state, "config", "appsettings.json"), Path.Combine(state, "config", "appsettings.example.json") };
            foreach (var dir in dirs)
            {
                Assert.False((Descriptor(dir).ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0);
                Assert.Equal(AceFlags.ContainerInherit | AceFlags.Inherited, ReportedAce(dir).AceFlags);
                Assert.True(Descriptor(dir).Owner?.Value is "S-1-5-18" or "S-1-5-32-544");
            }
            foreach (var file in files)
            {
                File.WriteAllText(file, "{}");
                // CI-only inheritance does not grant 0x116 on regular files.
                Assert.DoesNotContain(Descriptor(file).DiscretionaryAcl!.OfType<CommonAce>(),
                    ace => ace.SecurityIdentifier.Value == "S-1-5-32-545" && ace.AccessMask == 0x116);
                NsisStateSecurity.CheckDescriptor(file, Descriptor(file), false);
            }
            var paths = new[] { parent }.Concat(dirs).Concat(files).ToArray();
            var before = paths.Select(path => AclOf(path)).ToArray();
            var error = Assert.Throws<UpgradePreflightException>(() => NsisStateSecurity.Check(state, false));
            Assert.Contains(state, error.Message);
            Assert.Contains("state-acl code=dangerous-allow", error.Message);
            Assert.Contains("mask=0x00000116", error.Message);
            Assert.Contains("inherited=True", error.Message);
            var message = WebAssistant.UpgradePreflight.Program.NsisReason(error);
            Assert.Contains("доступ", message);
            Assert.Contains("Не удаляйте", message);
            Assert.Contains("администратору", message);
            Assert.Contains("исправить права", message);
            Assert.Contains("повторите установку", message);
            Assert.DoesNotContain(state, message);
            Assert.DoesNotContain("S-1-", message);
            Assert.DoesNotContain("0x", message);
            Assert.DoesNotContain("state-acl", message);
            Assert.Equal(before, paths.Select(path => AclOf(path)).ToArray());
            Assert.All(files, file => Assert.Equal("{}", File.ReadAllText(file)));
        }, TrustedDirectory + "(A;OICI;0x1200a9;;;BU)(A;CI;0x116;;;BU)");
    }

    [Fact]
    public void SafeInheritanceAndReadOnlyAllowPublication()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithState((parent, state) =>
        {
            SetDirectoryAcl(state, TrustedDirectory + "(A;OICIIO;FA;;;CO)(A;OICI;FR;;;BU)");
            var config = Path.Combine(state, "config");
            SetDirectoryAcl(config, TrustedDirectory + "(A;OICIIO;FA;;;CO)");
            var extra = Path.Combine(config, "appsettings.fixture.json");
            File.WriteAllText(extra, "{}");
            SetFileAcl(extra, TrustedFile + "(A;;FR;;;BU)");

            var before = AclOf(state);
            NsisStateSecurity.Check(state, allowMissingDirectories: false);
            Assert.Equal(before, AclOf(state));
            Assert.Equal("{}", File.ReadAllText(extra));
        });
    }

    [Fact]
    public void UnsafeExistingAndFutureFilesAreRejectedBeforePublication()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithState((parent, state) =>
        {
            var config = Path.Combine(state, "config");
            var extra = Path.Combine(config, "appsettings.fixture.json");
            File.WriteAllText(extra, "{}");
            SetFileAcl(extra, TrustedFile + "(A;;0x2;;;BU)");
            var before = AclOf(extra);
            var error = Assert.Throws<UpgradePreflightException>(() => NsisStateSecurity.Check(state, false));
            Assert.Contains("dangerous-allow", error.Message);
            Assert.Contains(extra, error.Message);
            Assert.Equal(before, AclOf(extra));
            Assert.Equal("{}", File.ReadAllText(extra));

            SetFileAcl(extra, TrustedFile);
            SetDirectoryAcl(config, TrustedDirectory + "(A;OIIO;0x2;;;BU)");
            // Protected existing file is now safe; a future one would not be.
            error = Assert.Throws<UpgradePreflightException>(() => NsisStateSecurity.Check(state, false));
            Assert.Contains("dangerous-allow", error.Message);
            Assert.Contains(config, error.Message);

            SetDirectoryAcl(config, TrustedDirectory);
            SetDirectoryAcl(parent, TrustedDirectory + "(A;;0x40;;;BU)");
            error = Assert.Throws<UpgradePreflightException>(() => NsisStateSecurity.Check(state, false));
            Assert.Contains("dangerous-allow", error.Message);
            Assert.Contains(parent, error.Message);
        });
    }

    [Fact]
    public void StateRootMustBeSafeForFutureLogDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithState((parent, state) =>
        {
            // A new LogDirectory can inherit write permission directly from the state root.
            SetDirectoryAcl(state, TrustedDirectory + "(A;OICIIO;0x116;;;BU)");
            var error = Assert.Throws<UpgradePreflightException>(() => NsisStateSecurity.Check(state, false));
            Assert.Contains("dangerous-allow", error.Message);
            Assert.Contains(state, error.Message);
        });
    }

    [Fact]
    public void ActualCustomLogBranchMustAlsoBeChecked()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithState((parent, state) =>
        {
            var custom = Path.Combine(state, "custom-logs");
            Directory.CreateDirectory(custom);
            var file = Path.Combine(custom, "webassistant-safe-v1-fixture.log");
            File.WriteAllText(file, "log");
            SetFileAcl(file, TrustedFile + "(A;;0x2;;;BU)");
            var error = Assert.Throws<UpgradePreflightException>(() => NsisStateSecurity.Check(state, false));
            Assert.Contains("dangerous-allow", error.Message);
            Assert.Contains(file, error.Message);
        });
    }

    [Fact]
    public void RuntimeCreatedConfigurationLogAndDataRemainEligibleForUpdate()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithState((parent, state) =>
        {
            // Real product writers, no ACL fixup on the objects they create.
            var application = Path.Combine(parent, "application");
            Directory.CreateDirectory(application);
            var seed = Path.Combine(application, "appsettings.json");
            File.WriteAllText(seed, "{}");
            var config = Path.Combine(state, "config", "appsettings.json");
            var example = Path.Combine(state, "config", "appsettings.example.json");
            NsisUpgrade.PublishFile(seed, config, replace: false);
            NsisUpgrade.PublishFile(seed, example, replace: true);
            File.WriteAllText(Path.Combine(application, "appsettings.Fixture.json"), "{\"fixture\":true}");
            var initial = new[] { state, Path.Combine(state, "config"), Path.Combine(state, "logs"),
                Path.Combine(state, "data"), config, example };
            var acls = initial.Select(path => AclOf(path)).ToArray();
            NsisStateSecurity.Check(state, false);
            var prepared = WebAssistant.Runtime.WindowsConfigurationLifecycle.Prepare(application, parent);
            Assert.Equal(config, prepared.ActiveConfigurationPath);
            Assert.True(File.Exists(Path.Combine(prepared.ConfigurationRoot, ".persistent-config-v1")));
            Assert.True(File.Exists(Path.Combine(prepared.ConfigurationRoot, "appsettings.Fixture.json")));
            var logs = Path.Combine(state, "custom-logs");
            using (var provider = new WebAssistant.Logging.DailyFileLoggerProvider(logs))
                Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(
                    provider.CreateLogger("WebAssistant.NsisFixture"), "lifecycle witness");
            Assert.Contains("lifecycle witness", File.ReadAllText(Assert.Single(Directory.GetFiles(logs))));
            var data = Path.Combine(state, "data");
            using (var storage = new WebAssistant.FileSystem.WindowsRootedFileSystem(data))
            {
                storage.CreateDirectoryAsync("fixture").GetAwaiter().GetResult();
                using var bytes = new MemoryStream(new byte[] { 1, 2, 3 });
                storage.PublishNewFileAsync("fixture/witness.txt", bytes).GetAwaiter().GetResult();
            }
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(data, "fixture", "witness.txt")));
            File.AppendAllText(config, "\r\n ");
            var edited = File.ReadAllBytes(config);
            File.WriteAllText(seed, "{\"newExample\":true}");
            NsisStateSecurity.Check(state, false);
            NsisUpgrade.PublishFile(seed, example, replace: true);
            NsisStateSecurity.Check(state, false);
            Assert.Equal(edited, File.ReadAllBytes(config));
            Assert.Equal(acls, initial.Select(path => AclOf(path)).ToArray());
        });
    }

    [Fact]
    public void ExampleReplacementPreservesExistingDacl()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithState((parent, state) =>
        {
            var source = Path.Combine(parent, "seed.json");
            File.WriteAllText(source, "new example");
            var example = Path.Combine(state, "config", "appsettings.example.json");
            File.WriteAllText(example, "old example");
            SetFileAcl(example, TrustedFile + "(A;;FR;;;BU)");
            var before = AclOf(example, System.Security.AccessControl.AccessControlSections.Access);
            NsisStateSecurity.Check(state, false);
            NsisUpgrade.PublishFile(source, example, replace: true);
            Assert.Equal("new example", File.ReadAllText(example));
            Assert.Equal(before, AclOf(example, System.Security.AccessControl.AccessControlSections.Access));
            NsisStateSecurity.Check(state, false);
        });
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void WithState(Action<string, string> action, string? inheritedFixtureAcl = null)
    {
        var parent = Path.Combine(Path.GetTempPath(), "wa-nsis-state-acl-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(parent, "WebAssistant");
        Directory.CreateDirectory(parent);
        try
        {
            SetDirectoryAcl(parent, inheritedFixtureAcl ?? TrustedDirectory);
            Directory.CreateDirectory(state);
            if (inheritedFixtureAcl is null) SetDirectoryAcl(state, TrustedDirectory);
            foreach (var name in new[] { "config", "logs", "data" })
            {
                var child = Path.Combine(state, name);
                Directory.CreateDirectory(child);
                if (inheritedFixtureAcl is null) SetDirectoryAcl(child, TrustedDirectory);
            }
            action(parent, state);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetDirectoryAcl(string path, string sddl)
    {
        var acl = new System.Security.AccessControl.DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm(sddl, System.Security.AccessControl.AccessControlSections.Owner |
            System.Security.AccessControl.AccessControlSections.Access);
        new DirectoryInfo(path).SetAccessControl(acl);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetFileAcl(string path, string sddl)
    {
        var acl = new System.Security.AccessControl.FileSecurity();
        acl.SetSecurityDescriptorSddlForm(sddl, System.Security.AccessControl.AccessControlSections.Owner |
            System.Security.AccessControl.AccessControlSections.Access);
        new FileInfo(path).SetAccessControl(acl);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string AclOf(string path, System.Security.AccessControl.AccessControlSections sections =
        System.Security.AccessControl.AccessControlSections.Owner | System.Security.AccessControl.AccessControlSections.Access)
    {
        System.Security.AccessControl.FileSystemSecurity acl = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(sections)
            : new FileInfo(path).GetAccessControl(sections);
        return acl.GetSecurityDescriptorSddlForm(sections);
    }
}
