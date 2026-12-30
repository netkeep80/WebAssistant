using System.Text.RegularExpressions;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class InstallerArtifactContractTests
{
    [Fact]
    public void Producers_ConstructVersionedCanonicalArtifactNamesFromEffectiveBasename()
    {
        var version = ReadRequired("webassist/VERSION").Trim();
        Assert.Matches(new Regex("^(0|[1-9]\\d*)\\.(0|[1-9]\\d*)\\.(0|[1-9]\\d*)$", RegexOptions.CultureInvariant), version);

        var defaults = ReadRequired("webassist/build/common/product-metadata.defaults.json");
        var windows = ReadRequired("webassist/build/windows/nsis/Program.cs");
        var linux = ReadRequired("webassist/build/linux/package.sh");

        Assert.Contains("\"installerBaseName\": \"WebAssistant\"", defaults, StringComparison.Ordinal);
        Assert.Contains("{basename}-win-x64-nsis-{version}.exe", windows, StringComparison.Ordinal);
        Assert.Contains("artifact_name=\"${installer_basename}-linux-x64-${version}.zip\"", linux, StringComparison.Ordinal);

        Assert.DoesNotContain("WebAssistant-win-x64-nsis-", windows, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact_name=\"WebAssistant-linux-x64-${version}.zip\"", linux, StringComparison.Ordinal);
        Assert.DoesNotContain("WebAssistant-win-x64.exe", windows, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WebAssistant-linux-x64.zip", linux, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Producers_EmitChecksumAndProvenanceNextToCanonicalArtifact()
    {
        var windows = ReadRequired("webassist/build/windows/nsis/Program.cs");
        var linux = ReadRequired("webassist/build/linux/package.sh");

        Assert.Contains("artifact + \".sha256\"", windows);
        Assert.Contains("artifact + \".provenance.json\"", windows);
        Assert.Contains("Hash(W(artifact)) == sha256", windows);

        Assert.Contains("$artifact_path", linux, StringComparison.Ordinal);
        Assert.Contains("${artifact_path}.sha256", linux, StringComparison.Ordinal);
        Assert.Contains("${artifact_path}.provenance.json", linux, StringComparison.Ordinal);
        Assert.Contains("write-provenance.sh", linux, StringComparison.Ordinal);
    }

    [Fact]
    public void ProvenanceWriters_DefineRequiredIdentityFieldsAndClosedModes()
    {
        var packager = ReadRequired("webassist/build/windows/nsis/Program.cs");
        var shell = ReadRequired("webassist/build/common/write-provenance.sh");

        var requiredFields = new[]
        {
            "artifact",
            "version",
            "sourceSha",
            "rid",
            "sha256",
            "size",
            "sdkVersion",
            "configMode",
            "metadataMode",
            "applicationName",
            "installerBaseName",
            "metadataInputSha256",
            "effectiveMetadataSha256",
            "packageEntrypoint"
        };

        foreach (var field in requiredFields)
        {
            Assert.Contains(field, packager, StringComparison.Ordinal);
            Assert.Contains(field, shell, StringComparison.Ordinal);
        }

        Assert.Contains("source-appsettings", packager, StringComparison.Ordinal);
        Assert.Contains("generated-default", packager, StringComparison.Ordinal);
        Assert.Contains("source-appsettings", shell, StringComparison.Ordinal);
        Assert.Contains("generated-default", shell, StringComparison.Ordinal);
        Assert.Contains("mode is \"defaults\" or \"override\"", packager, StringComparison.Ordinal);
        Assert.Contains("defaults|override", shell, StringComparison.Ordinal);

        Assert.Contains(
            "source-appsettings|generated-default",
            shell,
            StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxProducer_StagesArchiveBasenameAsSingleRootBeforeCompression()
    {
        var linux = ReadRequired("webassist/build/linux/package.sh");

        Assert.Contains("package_root_name=\"${artifact_name%.zip}\"", linux, StringComparison.Ordinal);
        Assert.Contains("package_root=\"$staging_root/$package_root_name\"", linux, StringComparison.Ordinal);
        Assert.Contains("cd -- \"$staging_root\"", linux, StringComparison.Ordinal);
        Assert.Contains("zip -q -r \"$artifact_path\" \"$package_root_name\"", linux, StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxInstallerAcceptance_ConsumesCanonicalSingleRootWithoutRebuild()
    {
        var consumer = ReadRequired("tests/linux-systemd/run-installer-acceptance.sh");

        Assert.Contains("payload_root=\"$extract_root/${artifact_name%.zip}\"", consumer, StringComparison.Ordinal);
        Assert.Contains("test -x \"$payload_root/app/WebAssistant\"", consumer, StringComparison.Ordinal);
        Assert.Contains("inside_version=\"$(tr -d '\\r\\n' < \"$payload_root/VERSION\")\"", consumer, StringComparison.Ordinal);
        Assert.Contains("run-systemd-acceptance.sh\" \"$payload_root\"", consumer, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsAcceptancePinsHistoricalOwnersAndRequiresRealUpgradeAndSdkIdentity()
    {
        var acceptance = ReadRequired(".github/workflows/installer-acceptance.yml");
        var build = ReadRequired(".github/workflows/build-installers.yml");
        const string baseline = "a0bd565e6c5c14fcbd6d6b6a349c197c83c766dc";
        foreach (var workflow in new[] { build, acceptance })
        {
            Assert.Contains(baseline, workflow);
            Assert.Contains("nsis-baseline-${{ inputs.source_ref }}", workflow);
        }
        Assert.Contains("RequireLiveWorker = $true", acceptance);
        Assert.Contains("scenario: [lifecycle, legacy]", acceptance);
        var harness = ReadRequired("tests/windows-service/run-installer-acceptance.ps1");
        foreach (var witness in new[] { "WebAssistant-win-x64-0.3.21.exe",
            "68fe8a0145721c13f14dad4a4d3fea333c9ccb240b036d8869aa2152af7b7271",
            "nsis-manual-removal-required", "NSIS_DOWNGRADE_NATIVE=PASS",
            "NSIS_UPGRADE_NATIVE=PASS", "Assert-InstalledNaps2SdkMatchesCandidate", "Assert-PreservedState" })
            Assert.Contains(witness, harness);
        var helper = ReadRequired("tests/windows-service/naps2-runtime-integrity.ps1");
        Assert.Contains("lib/net10.0/NAPS2.Sdk.dll", helper);
        Assert.Contains("Get-FileHash", helper);
    }

    [Fact]
    public void InstallerAcceptanceConsumers_NeverRebuildOrRewriteAcceptedPayload()
    {
        AssertImmutableConsumer(
            "tests/windows-service/run-installer-acceptance.ps1",
            new[] { "dotnet publish", "Start-Process package.", "Set-Content", "Add-Content" });

        AssertImmutableConsumer(
            "tests/linux-systemd/run-installer-acceptance.sh",
            new[] { "dotnet publish", "package.bat", "package.sh", "sed -i", "cat >", "printf >" });
    }

    private static void AssertImmutableConsumer(string relativePath, IReadOnlyList<string> forbiddenTokens)
    {
        var fullPath = ToFullPath(relativePath);
        Assert.True(File.Exists(fullPath), $"Required installer acceptance consumer is missing: {relativePath}");

        var text = File.ReadAllText(fullPath);
        foreach (var token in forbiddenTokens)
        {
            Assert.DoesNotContain(token, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("sha256", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("provenance", text, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadRequired(string relativePath)
    {
        var path = ToFullPath(relativePath);
        Assert.True(File.Exists(path), $"Required file is missing: {relativePath}");
        return File.ReadAllText(path);
    }

    private static string ToFullPath(string relativePath) =>
        Path.Combine(
            FindRepositoryRoot(),
            relativePath.Replace('/', Path.DirectorySeparatorChar));

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "webassist")) &&
                Directory.Exists(Path.Combine(directory.FullName, "tests")) &&
                File.Exists(Path.Combine(directory.FullName, "repo-policy.json")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Не найден корень репозитория WebAssistant.");
    }
}
