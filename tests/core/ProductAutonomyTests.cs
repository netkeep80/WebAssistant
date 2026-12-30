using System.Diagnostics;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class ProductAutonomyTests
{
    [Fact]
    public void ExportRoot_SeparatesPlatformBuildsFromPlatformNeutralVersionPublication()
    {
        var root = FindRepositoryRoot();
        var productRoot = Path.Combine(root, "webassist");
        var pipelinePath = Path.Combine(productRoot, ".gitlab-ci.yml");

        Assert.True(File.Exists(pipelinePath), "В export root отсутствует product-local .gitlab-ci.yml.");

        var pipeline = File.ReadAllText(pipelinePath);

        // Storage initialization is manual; the build path is inherited from GitLab group CI.
        Assert.Contains("utility-tasks", pipeline, StringComparison.Ordinal);
        Assert.Contains("prepare-release-storage:", pipeline, StringComparison.Ordinal);
        Assert.Contains("bash build/distribution/publish-ssh.sh --init-storage \"$CI_PROJECT_NAME\"", pipeline, StringComparison.Ordinal);
        Assert.Contains("when: manual", pipeline, StringComparison.Ordinal);
        Assert.Contains("CI_PROJECT_NAME", pipeline, StringComparison.Ordinal);
        Assert.Contains("/webassistant-builder:${WEBASSISTANT_BUILDER_TAG}", pipeline, StringComparison.Ordinal);

        // Платформенные задачи собирают и публикуют байты; общий VERSION публикуется позже на платформенно-нейтральной стадии.
        var stages = GetTopLevelYamlBlock(pipeline, "stages")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("- ", StringComparison.Ordinal))
            .Select(line => line[2..])
            .ToArray();
        Assert.Equal(new[] { "utility-tasks", "build", "publish" }, stages);

        var builderJob = GetTopLevelYamlBlock(pipeline, "build-webassistant-builder");
        Assert.Contains("stage: utility-tasks", builderJob, StringComparison.Ordinal);
        Assert.Contains("when: manual", builderJob, StringComparison.Ordinal);
        Assert.Contains("allow_failure: true", builderJob, StringComparison.Ordinal);
        Assert.Contains("if: '$CI_COMMIT_BRANCH == $CI_DEFAULT_BRANCH'", builderJob, StringComparison.Ordinal);
        Assert.Contains("docker:24.0.2-with-utils", builderJob, StringComparison.Ordinal);
        Assert.Contains("docker:24.0.2-dind", builderJob, StringComparison.Ordinal);
        Assert.Contains("alias: docker", builderJob, StringComparison.Ordinal);
        Assert.Contains("DOCKER_HOST: \"tcp://docker:2375\"", builderJob, StringComparison.Ordinal);
        Assert.Contains("DOCKER_TLS_CERTDIR: \"\"", builderJob, StringComparison.Ordinal);
        Assert.Contains("docker version", builderJob, StringComparison.Ordinal);
        Assert.True(builderJob.IndexOf("docker version", StringComparison.Ordinal) <
                    builderJob.IndexOf("docker login", StringComparison.Ordinal));
        Assert.Contains("--password-stdin", builderJob, StringComparison.Ordinal);
        Assert.Contains("/webassistant-builder:dotnet-10.0.403-v2", builderJob, StringComparison.Ordinal);
        Assert.Contains("docker build --pull --platform linux/amd64 -t \"$image\" - < Dockerfile-webassistant-builder", builderJob, StringComparison.Ordinal);
        Assert.Contains("docker run --rm \"$image\"", builderJob, StringComparison.Ordinal);
        Assert.Contains("makensis -VERSION", builderJob, StringComparison.Ordinal);
        Assert.Contains("docker push \"$image\"", builderJob, StringComparison.Ordinal);
        Assert.True(builderJob.IndexOf("docker run --rm", StringComparison.Ordinal) <
                    builderJob.IndexOf("docker push", StringComparison.Ordinal));
        Assert.DoesNotContain("build/distribution/", builderJob, StringComparison.Ordinal);
        var dockerfile = File.ReadAllText(Path.Combine(productRoot, "Dockerfile-webassistant-builder"));
        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:10.0.403", dockerfile, StringComparison.Ordinal);
        Assert.Contains("nsis=3.09-4ubuntu1", dockerfile, StringComparison.Ordinal);
        Assert.Contains("makensis -VERSION", dockerfile, StringComparison.Ordinal);
        // Check Dockerfile instructions, not substrings of shell tool names (e.g. ssh-add).
        Assert.DoesNotMatch(@"(?im)^[ \t]*(?:COPY|ADD)(?:[ \t]|$)", dockerfile);
        Assert.DoesNotContain("wine", dockerfile, StringComparison.OrdinalIgnoreCase);

        var buildJob = GetTopLevelYamlBlock(pipeline, "build-altlinux-release");
        var publishJob = GetTopLevelYamlBlock(pipeline, "publish-release-version");

        Assert.Contains("stage: build", buildJob, StringComparison.Ordinal);
        Assert.Contains("stage: publish", publishJob, StringComparison.Ordinal);
        Assert.Contains("if: '$CI_COMMIT_BRANCH == $CI_DEFAULT_BRANCH'", buildJob, StringComparison.Ordinal);
        Assert.Contains("if: '$CI_COMMIT_BRANCH == $CI_DEFAULT_BRANCH'", publishJob, StringComparison.Ordinal);
        Assert.Contains("when: on_success", buildJob, StringComparison.Ordinal);
        Assert.Contains("when: on_success", publishJob, StringComparison.Ordinal);
        Assert.DoesNotContain("needs:", publishJob, StringComparison.Ordinal);
        Assert.DoesNotContain("allow_failure:", buildJob, StringComparison.Ordinal);
        Assert.DoesNotContain("allow_failure:", publishJob, StringComparison.Ordinal);
        Assert.DoesNotContain("when: manual", buildJob, StringComparison.Ordinal);
        Assert.DoesNotContain("when: manual", publishJob, StringComparison.Ordinal);

        Assert.Contains("WEBASSISTANT_SOURCE_SHA=\"$CI_COMMIT_SHA\"", buildJob, StringComparison.Ordinal);
        Assert.Contains("WEBASSISTANT_ALLOW_DOTNET_BOOTSTRAP=0", buildJob, StringComparison.Ordinal);
        Assert.Contains("bash build/linux/package.sh artifacts/linux-x64", buildJob, StringComparison.Ordinal);
        Assert.Contains("bash build/distribution/release.sh assemble", buildJob, StringComparison.Ordinal);
        Assert.Contains("bash build/distribution/release.sh assemble-platform altlinux-x64", buildJob, StringComparison.Ordinal);
        Assert.Contains("bash build/distribution/publish-ssh.sh --stage-platform altlinux-x64", buildJob, StringComparison.Ordinal);
        Assert.DoesNotContain("publish-config-version.sh", buildJob, StringComparison.Ordinal);
        var windowsJob = GetTopLevelYamlBlock(pipeline, "build-windows-release");
        Assert.Contains("stage: build", windowsJob, StringComparison.Ordinal);
        Assert.Contains("if: '$CI_COMMIT_BRANCH == $CI_DEFAULT_BRANCH'", windowsJob, StringComparison.Ordinal);
        Assert.Contains("when: on_success", windowsJob, StringComparison.Ordinal);
        Assert.DoesNotContain("allow_failure:", windowsJob, StringComparison.Ordinal);
        Assert.DoesNotContain("when: manual", windowsJob, StringComparison.Ordinal);
        Assert.Contains("before_script: &platform-preflight", buildJob, StringComparison.Ordinal);
        Assert.Contains("before_script: *platform-preflight", windowsJob, StringComparison.Ordinal);
        Assert.Contains("bash build/windows/nsis/package.sh artifacts/windows-x64", windowsJob, StringComparison.Ordinal);
        Assert.Contains("bash build/distribution/release.sh assemble-platform windows-x64", windowsJob, StringComparison.Ordinal);
        Assert.Contains("bash build/distribution/publish-ssh.sh --stage-platform windows-x64", windowsJob, StringComparison.Ordinal);
        Assert.DoesNotContain("publish-config-version.sh", windowsJob, StringComparison.Ordinal);

        Assert.Contains("bash build/distribution/publish-config-version.sh --check-ci-environment", publishJob, StringComparison.Ordinal);
        Assert.Contains("bash build/distribution/publish-config-version.sh \"$CI_PROJECT_NAME\" \"$version\"", publishJob, StringComparison.Ordinal);
        const string finalize = "bash build/distribution/publish-ssh.sh --finalize-release";
        const string promote = "bash build/distribution/publish-config-version.sh \"$CI_PROJECT_NAME\"";
        const string cleanup = "bash build/distribution/publish-ssh.sh --cleanup-release";
        Assert.Contains(finalize, publishJob, StringComparison.Ordinal);
        Assert.Contains(cleanup, publishJob, StringComparison.Ordinal);
        Assert.True(publishJob.IndexOf(finalize, StringComparison.Ordinal) < publishJob.IndexOf(promote, StringComparison.Ordinal));
        Assert.True(publishJob.IndexOf(promote, StringComparison.Ordinal) < publishJob.IndexOf(cleanup, StringComparison.Ordinal));
        foreach (var platformSpecific in new[]
        {
            "altlinux", "linux-x64", "windows", "installer", "manifest.json",
            "release.sh", "CI_BUILD_PROJECT_PATH", "CI_SSH_"
        })
        {
            Assert.DoesNotContain(platformSpecific, publishJob, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("create-release-config-variable:", pipeline, StringComparison.Ordinal);
        var createConfigVariableJob = GetTopLevelYamlBlock(pipeline, "create-release-config-variable");
        Assert.Contains("CI_RELEASE_CONFIG_REPO", createConfigVariableJob, StringComparison.Ordinal);
        Assert.Contains("CI_GITLAB_API_ACCESS_TOKEN", createConfigVariableJob, StringComparison.Ordinal);
        Assert.Contains("PRIVATE-TOKEN: $CI_GITLAB_API_ACCESS_TOKEN", createConfigVariableJob, StringComparison.Ordinal);
        Assert.DoesNotContain("CI_PROJECT_ACCESS_TOKEN", createConfigVariableJob, StringComparison.Ordinal);
        Assert.DoesNotContain("bash tests/distribution-release.test.sh", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("bash tests/promotion-version.test.sh", pipeline, StringComparison.Ordinal);
        const string preflight = "bash build/distribution/publish-ssh.sh --check-ci-environment";
        Assert.Contains(preflight, pipeline, StringComparison.Ordinal);
        Assert.True(
            pipeline.IndexOf(preflight, StringComparison.Ordinal) <
            pipeline.IndexOf("dotnet --list-sdks", StringComparison.Ordinal),
            "Проверка CI-переменных должна выполняться до проверки SDK.");
        Assert.True(
            pipeline.IndexOf(preflight, StringComparison.Ordinal) <
            pipeline.IndexOf("bash build/linux/package.sh", StringComparison.Ordinal),
            "Проверка CI-переменных должна выполняться до упаковки.");
        Assert.Contains("null|masked_null|", pipeline, StringComparison.Ordinal);
        Assert.Contains("$CI_DEFAULT_BRANCH", pipeline, StringComparison.Ordinal);

        var sshPublisher = File.ReadAllText(Path.Combine(productRoot, "build", "distribution", "publish-ssh.sh"));
        Assert.Contains("CI_BUILD_PROJECT_PATH", sshPublisher, StringComparison.Ordinal);
        Assert.Contains("stage_full=\"${CI_BUILD_PROJECT_PATH}/$product/releases/.$version.pending-$CI_PIPELINE_ID-$commit/$stage\"", sshPublisher, StringComparison.Ordinal);
        Assert.DoesNotContain("stage_full=\"${CI_BUILD_PROJECT_PATH}/products/", sshPublisher, StringComparison.Ordinal);
        Assert.Contains("CI_SSH_HOST", sshPublisher, StringComparison.Ordinal);
        Assert.Contains("CI_SSH_USER", sshPublisher, StringComparison.Ordinal);
        Assert.Contains("CI_SSH_ID_RSA", sshPublisher, StringComparison.Ordinal);
        Assert.Contains("CI_SSH_ID_RSA_SECRET", sshPublisher, StringComparison.Ordinal);
        var configPublisher = File.ReadAllText(Path.Combine(productRoot, "build", "distribution", "publish-config-version.sh"));
        Assert.Contains("CI_GITLAB_CICD_AGENT_USER", configPublisher, StringComparison.Ordinal);
        Assert.Contains("*Username*) printf '%s' \"$CI_GITLAB_CICD_AGENT_USER\"", configPublisher, StringComparison.Ordinal);
        Assert.Contains("*Password*) printf '%s' \"$CI_GITLAB_CICD_AGENT_SECRET\"", configPublisher, StringComparison.Ordinal);
        Assert.Contains("StrictHostKeyChecking=accept-new", sshPublisher, StringComparison.Ordinal);
        Assert.Contains("SSH_ASKPASS_REQUIRE=force", sshPublisher, StringComparison.Ordinal);
        Assert.Contains("--init-storage", sshPublisher, StringComparison.Ordinal);

        var storagePublisher = File.ReadAllText(Path.Combine(productRoot, "build", "distribution", "remote-publish.sh"));
        Assert.Contains("cp -a -- \"$pending/altlinux-x64/altlinux-x64\" \"$pending/windows-x64/windows-x64\" \"$final/\"", storagePublisher, StringComparison.Ordinal);
        Assert.Contains("check_file \"$final/manifest.json\" \"$manifest_hash\"", storagePublisher, StringComparison.Ordinal);
        Assert.Contains("check_payload \"$final\" altlinux-x64", storagePublisher, StringComparison.Ordinal);
        Assert.Contains("check_payload \"$final\" windows-x64", storagePublisher, StringComparison.Ordinal);
        Assert.Contains("check_final\n", storagePublisher.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("sudo -n install -d", storagePublisher, StringComparison.Ordinal);
        Assert.Contains("project_dir=\"$root/$product\"", storagePublisher, StringComparison.Ordinal);
        Assert.Contains("parent=\"$root/$product/releases\"", storagePublisher, StringComparison.Ordinal);
        Assert.Contains("project storage directory missing or not writable; run prepare-release-storage", storagePublisher, StringComparison.Ordinal);
        Assert.DoesNotContain("parent=\"$root/products/", storagePublisher, StringComparison.Ordinal);
        Assert.DoesNotContain("mv -T", storagePublisher, StringComparison.Ordinal);

        foreach (var relativePath in new[]
        {
            "build/distribution/release.sh",
            "build/distribution/remote-publish.sh",
            "build/distribution/publish-ssh.sh",
            "build/distribution/publish-config-version.sh",
            "build/distribution/update-config-repo.sh"
        })
        {
            Assert.True(File.Exists(Path.Combine(productRoot, relativePath)),
                $"Отсутствует автономный сценарий export root: {relativePath}");
        }

        // Временный режим и хранение сборок в GitLab окончательно удалены.
        Assert.DoesNotContain("WEBASSISTANT_NSIS_CANDIDATE", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("build-windows-nsis-candidate:", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("  artifacts:", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("expire_in:", pipeline, StringComparison.Ordinal);
        var variables = GetTopLevelYamlBlock(pipeline, "variables");
        Assert.Contains("WEBASSISTANT_BUILDER_TAG: \"dotnet-10.0.403-v2\"", variables, StringComparison.Ordinal);
        Assert.DoesNotContain("github.com", pipeline, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("netkeep80/WebAssistant", pipeline, StringComparison.OrdinalIgnoreCase);

        Assert.False(File.Exists(Path.Combine(productRoot, "tests", "distribution-release.test.sh")));
        Assert.False(File.Exists(Path.Combine(productRoot, "tests", "promotion-version.test.sh")));

        foreach (var shellScript in Directory.EnumerateFiles(productRoot, "*.sh", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(shellScript);
            Assert.DoesNotContain(
                "distribution release assembly, verification, SSH transfer, idempotence, tamper rejection: PASS",
                text, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "downstream version commit, idempotence, downgrade guard: PASS",
                text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("include:", pipeline, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("../", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("..\\", pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReleaseConfigPreflight_AcceptsHttpAndHttpsWithoutExtraOptInVariable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var script = Path.Combine(
            FindRepositoryRoot(),
            "webassist",
            "build",
            "distribution",
            "publish-config-version.sh");

        foreach (var serverUrl in new[] { "http://gitlab.example.test", "https://gitlab.example.test" })
        {
            var info = new ProcessStartInfo("bash")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add(script);
            info.ArgumentList.Add("--check-ci-environment");
            info.Environment["CI_RELEASE_CONFIG_REPO"] = "release-config";
            info.Environment["CI_PROJECT_NAMESPACE"] = "group/subgroup";
            info.Environment["CI_SERVER_URL"] = serverUrl;
            info.Environment["CI_GITLAB_CICD_AGENT_USER"] = "ci";
            info.Environment["CI_GITLAB_CICD_AGENT_SECRET"] = "secret";
            info.Environment.Remove("CI_RELEASE_CONFIG_ALLOW_HTTP");

            using var process = Process.Start(info) ??
                throw new InvalidOperationException("Не удалось запустить проверку CI-окружения.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.True(
                process.ExitCode == 0,
                $"Preflight отклонил {serverUrl}. stdout: {await stdout}\\nstderr: {await stderr}");
        }

        var content = File.ReadAllText(script);
        Assert.DoesNotContain("CI_RELEASE_CONFIG_ALLOW_HTTP", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportRoot_ReadmeDocumentsCanonicalDistributionAndMultiPlatformGitLabBoundary()
    {
        var root = FindRepositoryRoot();
        var readme = File.ReadAllText(Path.Combine(root, "webassist", "README.md"));

        Assert.Contains("WebAssistant-win-x64-nsis-<VERSION>.exe", readme, StringComparison.Ordinal);
        Assert.Contains("WebAssistant-linux-x64-<VERSION>.zip", readme, StringComparison.Ordinal);
        Assert.Contains(".gitlab-ci.yml", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build/linux/package.sh", readme, StringComparison.Ordinal);
        Assert.Contains("webassistant-builder", readme, StringComparison.Ordinal);
        Assert.Contains("CI_BUILD_PROJECT_PATH", readme, StringComparison.Ordinal);
        Assert.Contains("CI_RELEASE_CONFIG_REPO", readme, StringComparison.Ordinal);
        Assert.Contains("CI_GITLAB_CICD_AGENT_USER", readme, StringComparison.Ordinal);
        Assert.Contains("release-version.txt", readme, StringComparison.Ordinal);
        Assert.Contains("build-altlinux-release", readme, StringComparison.Ordinal);
        Assert.Contains("prepare-release-storage", readme, StringComparison.Ordinal);
        Assert.Contains("<CI_PROJECT_NAME>/releases/<VERSION>/", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("Если групповой корень уже заканчивается на", readme, StringComparison.Ordinal);
        Assert.Contains("CI_SSH_ID_RSA", readme, StringComparison.Ordinal);
        Assert.Contains("CI_SSH_ID_RSA_SECRET", readme, StringComparison.Ordinal);
        Assert.Contains("копирование → проверка → продвижение VERSION → удаление области подготовки", readme, StringComparison.Ordinal);
        Assert.Contains("build-windows-release", readme, StringComparison.Ordinal);
        Assert.Contains("build/windows/nsis/package.sh", readme, StringComparison.Ordinal);
        Assert.Contains("<installerBaseName>-win-x64-nsis-<VERSION>.exe", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductDocs_DescribePackageOwnedConfigAndCanonicalInstalledLifecycle()
    {
        var root = FindRepositoryRoot();
        var productRoot = Path.Combine(root, "webassist");
        var readme = File.ReadAllText(Path.Combine(productRoot, "README.md"));
        var windows = File.ReadAllText(Path.Combine(productRoot, "docs", "windows-service.md"));
        var linux = File.ReadAllText(Path.Combine(productRoot, "docs", "linux-service.md"));

        Assert.Contains("%ProgramData%\\WebAssistant\\config\\appsettings.json", readme, StringComparison.Ordinal);
        Assert.Contains("appsettings.example.json", readme, StringComparison.Ordinal);
        Assert.Contains("persistent", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("После формирования ZIP `appsettings.json` является начальным файлом пакета", linux, StringComparison.Ordinal);
        Assert.Contains("установка использует его только если постоянный файл отсутствует", linux, StringComparison.Ordinal);
        Assert.Contains("/etc/webassist/appsettings.json", linux, StringComparison.Ordinal);
        Assert.Contains("Существующая постоянная конфигурация не заменяется", linux, StringComparison.Ordinal);
        Assert.Contains("--purge-config", linux, StringComparison.Ordinal);
        Assert.Contains("WebAssistant-win-x64-nsis-<VERSION>.exe", windows, StringComparison.Ordinal);
        Assert.Contains("WebAssistant-linux-x64-<VERSION>.zip", linux, StringComparison.Ordinal);
        Assert.Contains("ALT Linux 10.1", linux, StringComparison.Ordinal);
        Assert.Contains("/var/log/webassistant", linux, StringComparison.Ordinal);
        Assert.Contains("/var/lib/webassistant", linux, StringComparison.Ordinal);

        Assert.DoesNotContain("installer создаёт default", windows, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("installer записывает JSON-конфигурацию", linux, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("устанавливает default appsettings", windows, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DevelopmentRepo_DistributionShellRegression_Passes()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var testScript = Path.Combine(FindRepositoryRoot(), "tests", "distribution", "distribution-release.test.sh");
        var startInfo = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(testScript);

        using var process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Не удалось запустить тест публикации релиза.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await stdout;
        var errors = await stderr;
        Assert.True(process.ExitCode == 0,
            $"Сценарий публикации завершился ошибкой. stdout: {output}\\nstderr: {errors}");
        Assert.Contains("distribution release assembly, verification, SSH transfer, idempotence, tamper rejection: PASS",
            output, StringComparison.Ordinal);
    }


    [Fact]
    public async Task DevelopmentRepo_DownstreamVersionHandoff_UsesLocalGitAndRejectsDowngrades()
    {
        if (!OperatingSystem.IsLinux()) return;
        var script = Path.Combine(FindRepositoryRoot(), "tests", "distribution", "promotion-version.test.sh");
        var info = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.ArgumentList.Add(script);
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Не удалось запустить тест передачи версии.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0,
            $"Git version handoff failed. stdout: {await stdout}\\nstderr: {await stderr}");
        Assert.Contains("downstream version commit, idempotence, downgrade guard: PASS",
            await stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportRoot_NsisWindowsLauncher_BootstrapsMissingToolsBeforePackaging()
    {
        var launcher = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "webassist", "build", "windows", "nsis", "package.bat"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var sdkInstall = "winget install --id Microsoft.DotNet.SDK.10 --exact --source winget --silent --disable-interactivity --accept-package-agreements --accept-source-agreements";
        var nsisInstall = "winget install --id NSIS.NSIS --exact --version 3.09 --source winget --silent --disable-interactivity --accept-package-agreements --accept-source-agreements";
        Assert.Contains("call :try_dotnet \"%WEBASSISTANT_DOTNET_EXE%\"", launcher, StringComparison.Ordinal);
        Assert.Contains("call :try_nsis \"%WEBASSISTANT_MAKENSIS_EXE%\"", launcher, StringComparison.Ordinal);
        Assert.Contains("call :find_dotnet\n    if not defined WEBASSISTANT_DOTNET_EXE", launcher, StringComparison.Ordinal);
        Assert.Contains("call :find_nsis\n    if not defined WEBASSISTANT_MAKENSIS_EXE", launcher, StringComparison.Ordinal);
        Assert.Contains(sdkInstall + "\n        if errorlevel 1 exit /b 1\n        call :find_dotnet", launcher, StringComparison.Ordinal);
        Assert.Contains(nsisInstall + "\n        if errorlevel 1 exit /b 1\n        call :find_nsis", launcher, StringComparison.Ordinal);
        Assert.Contains("call :try_dotnet \"%ProgramFiles%\\dotnet\\dotnet.exe\"", launcher, StringComparison.Ordinal);
        Assert.Contains("call :try_nsis \"%ProgramFiles(x86)%\\NSIS\\makensis.exe\"", launcher, StringComparison.Ordinal);
        Assert.Contains("call :try_nsis \"%ProgramFiles%\\NSIS\\makensis.exe\"", launcher, StringComparison.Ordinal);
        Assert.Contains("--version 2>nul | findstr /r /b /c:\"10\\.\"", launcher, StringComparison.Ordinal);
        Assert.Contains("/VERSION 2>nul | findstr /r /x /c:\"v3\\.09\"", launcher, StringComparison.Ordinal);
        Assert.True(launcher.IndexOf(nsisInstall, StringComparison.Ordinal) <
                    launcher.IndexOf("run --project", StringComparison.Ordinal));
        Assert.DoesNotContain("--ignore-security-hash", launcher, StringComparison.Ordinal);
        Assert.DoesNotContain("--force", launcher, StringComparison.Ordinal);
        Assert.Contains("exit /b %errorlevel%", launcher, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DevelopmentRepo_NsisCandidate_UsesExactSeedAndEvidenceAndFailsClosed()
    {
        if (!OperatingSystem.IsLinux()) return;
        var script = Path.Combine(FindRepositoryRoot(), "tests", "distribution", "nsis-candidate.test.sh");
        var info = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        info.ArgumentList.Add(script);
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Не удалось запустить тест упаковки NSIS.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0,
            $"NSIS candidate orchestration failed. stdout: {await stdout}\\nstderr: {await stderr}");
        Assert.Contains("NSIS candidate packaging orchestration with mocked tools: PASS",
            await stdout, StringComparison.Ordinal);
    }

    private static string GetTopLevelYamlBlock(string yaml, string key)
    {
        var lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var marker = key + ":";
        var start = Array.FindIndex(lines, line => string.Equals(line, marker, StringComparison.Ordinal));
        Assert.True(start >= 0, $"В GitLab CI отсутствует top-level блок {key}.");

        var end = start + 1;
        while (end < lines.Length &&
               (string.IsNullOrWhiteSpace(lines[end]) || char.IsWhiteSpace(lines[end][0])))
        {
            end++;
        }

        return string.Join('\n', lines[start..end]);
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
