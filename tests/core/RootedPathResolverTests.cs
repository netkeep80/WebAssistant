using Xunit;

namespace WebAssistant.CoreTests;

// Путь к этому тесту закреплён в принятой спецификации соответствия.
// Candidate v0.3 этот legacy path больше не требует.
public sealed class RootedContainmentCompatibilityTests
{
    [Fact]
    public void ObsoleteRootedPathResolverSource_IsAbsent()
    {
        var repository = FindRepositoryRoot();

        Assert.False(File.Exists(Path.Combine(
            repository,
            "webassist",
            "src",
            "WebAssistant",
            "FileSystem",
            "RootedPathResolver.cs")));

        Assert.True(File.Exists(Path.Combine(
            repository,
            "webassist",
            "src",
            "WebAssistant",
            "FileSystem",
            "WindowsRootedFileSystem.cs")));

        Assert.True(File.Exists(Path.Combine(
            repository,
            "webassist",
            "src",
            "WebAssistant",
            "FileSystem",
            "LinuxRootedFileSystem.cs")));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "repo-policy.json")) &&
                Directory.Exists(Path.Combine(directory.FullName, "webassist")) &&
                Directory.Exists(Path.Combine(directory.FullName, "tests")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Не найден корень репозитория WebAssistant.");
    }
}
