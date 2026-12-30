using Xunit;

namespace WebAssistant.CoreTests;

public sealed class IsolatedExportRootAcceptanceTests
{
    [Fact]
    public void WindowsServiceWorkflow_BuildsOnceFromCopiedExportRootAndConsumesArtifact()
    {
        var workflow = ReadRequired(".github/workflows/windows-service.yml");
        var build = ReadRequired(".github/workflows/build-installers.yml");
        var acceptance = ReadRequired(".github/workflows/installer-acceptance.yml");
        Assert.Contains("uses: ./.github/workflows/build-installers.yml", workflow);
        Assert.Contains("uses: ./.github/workflows/installer-acceptance.yml", workflow);
        Assert.Contains("needs: build-windows-installer", workflow);
        Assert.DoesNotContain("package.", workflow);
        Assert.Contains("cp -a \"$2/.\" \"$export_root/\"", build);
        Assert.Contains("\"$export_root/build/windows/nsis/package.sh\"", build);
        Assert.Contains("build/windows/upgrade-preflight/WebAssistant.UpgradePreflight.csproj", build);
        Assert.Contains("build_nsis windows webassist", build);
        Assert.Contains("build_nsis baseline previous/webassist", build);
        Assert.Contains("tests/windows-service/run-installer-acceptance.ps1", acceptance);
        Assert.Contains("tests/virtual-scanner/windows/install-twain-sample.ps1", acceptance);
        Assert.DoesNotContain("build/windows/nsis/package.", acceptance);
    }

    [Fact]
    public void LinuxSystemdWorkflow_BuildsOnceFromCopiedExportRootAndConsumesArtifact()
    {
        var workflow = ReadRequired(".github/workflows/linux-systemd.yml");
        var lifecycle = ReadRequired("tests/linux-systemd/run-systemd-acceptance.sh");
        var consumer = ReadRequired("tests/linux-systemd/run-installer-acceptance.sh");

        Assert.Contains("WEBASSISTANT_EXPORT_ROOT", workflow, StringComparison.Ordinal);
        Assert.Contains("cp -a \"$GITHUB_WORKSPACE/webassist/.\" \"$export_root/\"", workflow, StringComparison.Ordinal);
        Assert.Contains("WebAssistant.sln", workflow, StringComparison.Ordinal);
        Assert.Contains(".gitlab-ci.yml", workflow, StringComparison.Ordinal);
        Assert.Contains("README.md", workflow, StringComparison.Ordinal);
        Assert.Contains("$WEBASSISTANT_EXPORT_ROOT/build/linux/package.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact@v4", workflow, StringComparison.Ordinal);
        Assert.Contains("actions/download-artifact@v4", workflow, StringComparison.Ordinal);
        Assert.Contains("run-installer-acceptance.sh", workflow, StringComparison.Ordinal);

        Assert.DoesNotContain("PRODUCT_ROOT=", lifecycle, StringComparison.Ordinal);
        Assert.DoesNotContain("package_script=", lifecycle, StringComparison.Ordinal);
        Assert.Contains("run-systemd-acceptance.sh", consumer, StringComparison.Ordinal);
    }

    private static string ReadRequired(string relativePath)
    {
        var path = Path.Combine(
            FindRepositoryRoot(),
            relativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(path), $"Required file is missing: {relativePath}");
        return File.ReadAllText(path);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "webassist")) &&
                Directory.Exists(Path.Combine(directory.FullName, "tests")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Не найден корень репозитория WebAssistant.");
    }
}
