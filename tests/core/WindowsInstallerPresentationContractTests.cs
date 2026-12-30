using Xunit;

namespace WebAssistant.CoreTests;

public sealed class WindowsInstallerPresentationContractTests
{
    [Fact]
    public void Candidate_RequiresRussianWindowsPresentationAndRepositoryOwnedIcon()
    {
        var contract = ReadRequired("contracts/webassistant-contract-v0.3.json");
        var conformance = ReadRequired("contracts/webassistant-conformance-v0.3.json");

        Assert.Contains("WA-WIN-INSTALL-001", contract, StringComparison.Ordinal);
        Assert.Contains("NSIS", contract, StringComparison.Ordinal);
        Assert.Contains("рус", contract, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("repository-owned", contract, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WA-C-WINDOWS-PRESENTATION-001", conformance, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerUninstallerAndRegistrationUseTheProductIcon()
    {
        var nsis = ReadRequired("webassist/build/windows/nsis/installer.nsi");
        Assert.Contains("MUI_LANGUAGE \"Russian\"", nsis);
        Assert.Contains("MUI_ICON \"branding\\webassistant-icon.ico\"", nsis);
        Assert.Contains("MUI_UNICON \"branding\\webassistant-icon.ico\"", nsis);
        Assert.Contains("\"DisplayIcon\" \"$INSTDIR\\uninstall.exe,0\"", nsis);
        var packager = ReadRequired("webassist/build/windows/nsis/Program.cs");
        Assert.Contains("branding/webassistant-icon.svg", packager);
        Assert.Contains("branding/webassistant-icon.ico", packager);
        Assert.DoesNotContain("кандидат NSIS", packager);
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
