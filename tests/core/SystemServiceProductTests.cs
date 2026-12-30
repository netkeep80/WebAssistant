using System.Xml.Linq;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class SystemServiceProductTests
{
    [Fact]
    public void LinuxPackage_ContainsHardenedSystemdLifecycleSurface()
    {
        var root = FindRepositoryRoot();
        var product = Path.Combine(root, "webassist");
        var projectPath = Path.Combine(product, "src", "WebAssistant", "WebAssistant.csproj");
        var programPath = Path.Combine(product, "src", "WebAssistant", "Program.cs");
        var packageScript = Path.Combine(product, "build", "linux", "package.sh");
        var installScript = Path.Combine(product, "install", "linux", "install.sh");
        var runtimeDependencyScript = Path.Combine(product, "install", "linux", "runtime-dependencies.sh");
        var configurationLifecycleScript = Path.Combine(product, "install", "linux", "configuration-lifecycle.sh");
        var uninstallScript = Path.Combine(product, "install", "linux", "uninstall.sh");
        var unitFile = Path.Combine(product, "install", "linux", "webassist.service");
        var documentation = Path.Combine(product, "docs", "linux-service.md");
        var acceptance = Path.Combine(root, "tests", "linux-systemd", "run-systemd-acceptance.sh");
        var workflow = Path.Combine(root, ".github", "workflows", "linux-systemd.yml");

        Assert.True(File.Exists(packageScript));
        Assert.True(File.Exists(installScript));
        Assert.True(File.Exists(runtimeDependencyScript));
        Assert.True(File.Exists(configurationLifecycleScript));
        Assert.True(File.Exists(uninstallScript));
        Assert.True(File.Exists(unitFile));
        Assert.True(File.Exists(documentation));
        Assert.True(File.Exists(acceptance));
        Assert.True(File.Exists(workflow));

        var project = XDocument.Load(projectPath);
        var package = project.Descendants("PackageReference").SingleOrDefault(element =>
            string.Equals(
                element.Attribute("Include")?.Value,
                "Microsoft.Extensions.Hosting.Systemd",
                StringComparison.Ordinal));
        Assert.NotNull(package);
        Assert.Equal("10.0.11", package.Attribute("Version")?.Value);

        var program = File.ReadAllText(programPath);
        Assert.Contains("UseSystemd", program, StringComparison.Ordinal);

        var packageText = File.ReadAllText(packageScript);
        Assert.Contains("linux-x64", packageText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--self-contained true", packageText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("runtime-dependencies.sh", packageText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".rpm", packageText, StringComparison.OrdinalIgnoreCase);

        var install = File.ReadAllText(installScript);
        Assert.DoesNotContain("libicu74", install, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("runtime-dependencies.sh", install, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ensure_webassistant_runtime_dependencies", install, StringComparison.Ordinal);
        Assert.Contains("systemctl", install, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("enable webassist.service", install, StringComparison.OrdinalIgnoreCase);

        var runtimeDependencies = File.ReadAllText(runtimeDependencyScript);
        Assert.Contains("apt-get", runtimeDependencies, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("libicu74", runtimeDependencies, StringComparison.OrdinalIgnoreCase);

        var unit = File.ReadAllText(unitFile);
        Assert.Contains("Type=notify", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStart=/opt/webassist/WebAssistant", unit, StringComparison.Ordinal);
        Assert.Contains("User=webassist", unit, StringComparison.Ordinal);
        Assert.Contains("Group=webassist", unit, StringComparison.Ordinal);
        Assert.Contains("Restart=on-failure", unit, StringComparison.Ordinal);
        Assert.Contains("NoNewPrivileges=true", unit, StringComparison.Ordinal);
        Assert.Contains("PrivateTmp=true", unit, StringComparison.Ordinal);
        Assert.Contains("WantedBy=multi-user.target", unit, StringComparison.Ordinal);

        var uninstall = File.ReadAllText(uninstallScript);
        var lifecycle = File.ReadAllText(configurationLifecycleScript);
        Assert.Contains("systemctl stop webassist.service", lifecycle, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("configuration-lifecycle.sh", uninstall, StringComparison.Ordinal);
        Assert.Contains("webassistant_stop_installed_service", uninstall, StringComparison.Ordinal);
        Assert.Contains("systemctl disable webassist.service", uninstall, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rm -rf -- \"$install_dir\"", uninstall, StringComparison.Ordinal);
        Assert.True(uninstall.IndexOf("webassistant_stop_installed_service", StringComparison.Ordinal) <
                    uninstall.IndexOf("rm -rf -- \"$install_dir\"", StringComparison.Ordinal));
        Assert.Contains("userdel webassist", uninstall, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("groupdel webassist", uninstall, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WindowsPackage_ContainsRealServiceLifecycleSurface()
    {
        var root = FindRepositoryRoot();
        var product = Path.Combine(root, "webassist");
        var projectPath = Path.Combine(product, "src", "WebAssistant", "WebAssistant.csproj");
        var programPath = Path.Combine(product, "src", "WebAssistant", "Program.cs");
        var packageDefinition = Path.Combine(product, "build", "windows", "nsis", "installer.nsi");
        var installScript = Path.Combine(product, "install", "windows", "install.ps1");
        var installBatch = Path.Combine(product, "install", "windows", "install.bat");
        var uninstallScript = Path.Combine(product, "install", "windows", "uninstall.ps1");
        var uninstallBatch = Path.Combine(product, "install", "windows", "uninstall.bat");
        var documentation = Path.Combine(product, "docs", "windows-service.md");
        var acceptance = Path.Combine(root, "tests", "windows-service", "run-service-acceptance.ps1");
        var upgradeAcceptance = Path.Combine(root, "tests", "windows-service", "run-installer-acceptance.ps1");
        var workflow = Path.Combine(root, ".github", "workflows", "windows-service.yml");

        Assert.True(File.Exists(packageDefinition));

        // Accepted v0.2 still requires these legacy evidence paths. They are no longer
        // the canonical installer implementation surface and must not be packaged.
        Assert.True(File.Exists(installScript));
        Assert.True(File.Exists(installBatch));
        Assert.True(File.Exists(uninstallScript));
        Assert.True(File.Exists(uninstallBatch));
        Assert.True(File.Exists(documentation));
        Assert.True(File.Exists(acceptance));
        Assert.True(File.Exists(upgradeAcceptance));
        Assert.True(File.Exists(workflow));

        var project = XDocument.Load(projectPath);
        var package = project.Descendants("PackageReference").SingleOrDefault(element =>
            string.Equals(
                element.Attribute("Include")?.Value,
                "Microsoft.Extensions.Hosting.WindowsServices",
                StringComparison.Ordinal));
        Assert.NotNull(package);
        Assert.Equal("10.0.11", package.Attribute("Version")?.Value);

        var program = File.ReadAllText(programPath);
        Assert.Contains("AddWindowsService", program, StringComparison.Ordinal);
        Assert.Contains("ServiceName = \"WebAssistant\"", program, StringComparison.Ordinal);

        var windowsBlockStart = program.IndexOf("if (OperatingSystem.IsWindows())", StringComparison.Ordinal);
        var linuxBlockStart = program.IndexOf("else if (OperatingSystem.IsLinux())", StringComparison.Ordinal);
        Assert.True(windowsBlockStart >= 0 && linuxBlockStart > windowsBlockStart);
        var windowsRegistrationBlock = program[windowsBlockStart..linuxBlockStart];
        Assert.Contains("AddSingleton<WindowsScanAdapterHolder>()", windowsRegistrationBlock, StringComparison.Ordinal);
        Assert.Contains("GetRequiredService<WindowsScanAdapterHolder>().GetOrCreate()", windowsRegistrationBlock, StringComparison.Ordinal);
        Assert.Contains("AddHostedService<WindowsScannerShutdownHostedService>()", windowsRegistrationBlock, StringComparison.Ordinal);
        Assert.Contains("Configure<HostOptions>", windowsRegistrationBlock, StringComparison.Ordinal);
        Assert.Contains("ShutdownTimeout = TimeSpan.FromSeconds(20)", windowsRegistrationBlock, StringComparison.Ordinal);

        var nsis = File.ReadAllText(packageDefinition);
        Assert.Contains("RequestExecutionLevel admin", nsis);
        Assert.Contains(@"$PROGRAMFILES64\WebAssistant", nsis);
        Assert.Contains("create WebAssistant binPath=", nsis);
        Assert.Contains("start= auto", nsis);
        Assert.Contains("start WebAssistant", nsis);
        Assert.Contains("delete WebAssistant", nsis);

        var acceptanceText = File.ReadAllText(acceptance);
        Assert.Contains("/v1/scanners", acceptanceText, StringComparison.Ordinal);
        Assert.Contains("NAPS2.Worker.exe", acceptanceText, StringComparison.Ordinal);
        Assert.Contains("ParentProcessId", acceptanceText, StringComparison.Ordinal);
        Assert.Contains("CreationDate", acceptanceText, StringComparison.Ordinal);
        Assert.Contains("Stop-Service -Name $serviceName", acceptanceText, StringComparison.Ordinal);
        Assert.Contains("WaitForStatus", acceptanceText, StringComparison.Ordinal);
        Assert.Contains("Assert-ProcessIdentityGone", acceptanceText, StringComparison.Ordinal);
        Assert.Contains("Assert-NoPackageWorkers", acceptanceText, StringComparison.Ordinal);

        var upgradeText = File.ReadAllText(upgradeAcceptance);
        Assert.Contains("$oldProcesses = @(Get-UpgradeProcesses)", upgradeText);
        Assert.Contains("$repairProcesses = @(Get-UpgradeProcesses)", upgradeText);
        Assert.Contains("$prior = @(Get-UpgradeProcesses)", upgradeText);
        Assert.Contains("Assert-ProcessIdentityGone $old", upgradeText);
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
