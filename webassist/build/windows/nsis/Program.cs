using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class Program
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly bool Windows = OperatingSystem.IsWindows();

    public static int Main(string[] args)
    {
        try
        {
            if ((!Windows && !OperatingSystem.IsLinux()) || args.Length is < 1 or > 2)
                throw new InvalidOperationException("Требуется Windows или Linux: package [output-directory].");
            Package(Path.GetFullPath(args[0]), args.Length == 2 ? Path.GetFullPath(args[1]) : null);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"NSIS package: {ex.Message}");
            return 1;
        }
    }

    private static void Package(string root, string? output)
    {
        var dotnet = ResolveTool("dotnet", "WEBASSISTANT_DOTNET_EXE");
        var compiler = ResolveTool("makensis", "WEBASSISTANT_MAKENSIS_EXE");
        var sdk = Run(dotnet, root, ["--version"], capture: true);
        Require(sdk.StartsWith("10.", StringComparison.Ordinal), "Требуется активный .NET SDK 10.");
        var flag = Windows ? "/" : "-";
        var nsisVersion = Run(compiler, root, [flag + "VERSION"], capture: true);
        Require(Regex.IsMatch(nsisVersion, @"^v?3\.09(-[0-9]+)?$"), "Требуется NSIS 3.09.");
        string P(string relative) => Path.Combine(root, relative);
        var version = File.ReadAllText(P("VERSION")).Trim();
        Require(Regex.IsMatch(version, @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$") &&
            version.Split('.').All(part => ushort.TryParse(part, out _)), "Некорректный VERSION или PE version overflow.");

        output ??= P("artifacts/windows-x64");
        Directory.CreateDirectory(output);
        var work = Path.Combine(output, ".nsis-stage." + Guid.NewGuid().ToString("N"));
        string W(string relative) => Path.Combine(work, relative);
        Directory.CreateDirectory(work);
        try
        {
            foreach (var dir in new[] { "app", "preflight", "branding", "config" })
                Directory.CreateDirectory(W(dir));

            Run(dotnet, root, ["run", "--project", P("build/common/ProductMetadataResolver/ProductMetadataResolver.csproj"),
                "--configuration", "Release", "--", "--defaults", P("build/common/product-metadata.defaults.json"),
                "--override", P("src/WebAssistant/product-metadata.json"), "--output", W("metadata.env")]);
            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(W("metadata.env"), Utf8))
            {
                var parts = line.Split('=', 2);
                Require(parts.Length == 2 && Regex.IsMatch(parts[0], @"^[A-Za-z][A-Za-z0-9]*$") &&
                    meta.TryAdd(parts[0], parts[1]), "Некорректный metadata key.");
            }
            string M(string key)
            {
                Require(meta.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value), $"Не хватает metadata: {key}.");
                return value!;
            }
            string Decode(string key) => Utf8.GetString(Convert.FromBase64String(M(key + "Base64")));
            var mode = M("metadataMode");
            Require(mode is "defaults" or "override", "Некорректный metadataMode.");
            var inputHash = M("metadataInputSha256");
            var effectiveHash = M("effectiveMetadataSha256");
            Require(new[] { inputHash, effectiveHash }.All(hash => Regex.IsMatch(hash, @"^[a-f0-9]{64}$")),
                "Некорректный metadata hash.");
            var name = Decode("applicationName");
            var basename = Decode("installerBaseName");
            var description = Decode("fileDescription");
            var company = Decode("companyName");
            var copyright = Decode("copyright");
            Require(Regex.IsMatch(basename, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$"), "Некорректный basename.");
            Require(new[] { name, description, company, copyright }.All(value =>
                !string.IsNullOrEmpty(value) && !value.Any(char.IsControl)), "Некорректный metadata literal.");
            var environment = new Dictionary<string, string>
            {
                ["ProductApplicationName"] = name, ["ProductDisplayName"] = name,
                ["ProductFileDescription"] = description, ["ProductCompanyName"] = company,
                ["ProductCopyright"] = copyright
            };
            var artifact = $"{basename}-win-x64-nsis-{version}.exe";
            string[] outputs = [artifact, artifact + ".sha256", artifact + ".provenance.json"];
            foreach (var file in outputs)
                Require(!Exists(Path.Combine(output, file)), $"Артефакт уже существует: {file}.");

            Run(dotnet, root, ["publish", P("src/WebAssistant/WebAssistant.csproj"), "--configuration", "Release",
                "--runtime", "win-x64", "--self-contained", "true", "-p:ProductVersion=" + version, "--output", W("app")],
                environment: environment);
            Run(dotnet, root, ["publish", P("build/windows/upgrade-preflight/WebAssistant.UpgradePreflight.csproj"),
                "--configuration", "Release", "--runtime", "win-x64", "--self-contained", "true",
                "-p:PublishSingleFile=true", "-p:PublishTrimmed=true", "--output", W("preflight")], environment: environment);
            Run(dotnet, root, ["run", "--project",
                P("build/windows/installer/branding/WebAssistant.IconGenerator/WebAssistant.IconGenerator.csproj"),
                "--configuration", "Release", "--", "--input", P("build/windows/installer/branding/webassistant-icon.svg"),
                "--ico", W("branding/webassistant-icon.ico"), "--logo", W("branding/webassistant-logo.png")],
                environment: environment);
            RequirePe(W("app/WebAssistant.exe"));
            RequirePe(W("preflight/WebAssistant.UpgradePreflight.exe"));
            foreach (var asset in new[] { "branding/webassistant-icon.ico", "branding/webassistant-logo.png" })
                Require(new FileInfo(W(asset)).Length > 0, "Не сформирован branding asset.");

            var sourceConfig = P("src/WebAssistant/appsettings.json");
            var sourceSeed = File.Exists(sourceConfig);
            File.Copy(sourceSeed ? sourceConfig : P("build/common/default-appsettings.json"), W("config/appsettings.json"));
            File.Copy(P("build/common/appsettings.example.json"), W("config/appsettings.example.json"));
            File.Delete(W("app/appsettings.json"));
            File.Delete(W("app/appsettings.example.json"));
            Require(!Exists(W("app/WebAssistant.UpgradePreflight.exe")) && !Exists(W("app/uninstall.exe")),
                "Коллизия служебного имени.");
            File.Copy(W("preflight/WebAssistant.UpgradePreflight.exe"), W("app/WebAssistant.UpgradePreflight.exe"));

            WriteInventory(W("app"), work);
            File.WriteAllLines(W("upgrade-metadata.txt"), new[] { name, description, company }
                .Select(value => Convert.ToBase64String(Utf8.GetBytes(value))), Utf8);
            // Прямые инструкции, не повторно раскрываемые metadata defines.
            void Write(string file, params string[] lines) => File.WriteAllText(W(file), string.Join("\n", lines) + "\n", Utf8);
            Write("metadata.nsh", $"!define WA_VERSION \"{version}\"", $"!define WA_ARTIFACT \"{artifact}\"",
                $"!define WA_INVENTORY_SHA \"{Hash(W("app/.nsis-managed-files"))}\"",
                $"Name \"{Literal(name, true)}\"", $"Caption \"{Literal(name, true)}\"");
            Write("metadata-version.nsh", VersionKey("ProductName", name), VersionKey("FileDescription", description),
                VersionKey("CompanyName", company), VersionKey("LegalCopyright", copyright));
            Write("metadata-runtime.nsh", Register("R1", WindowsArg(name)), Register("R2", WindowsArg(description)),
                Register("R3", name), Register("R4", description), Register("R5", company));
            File.Copy(P("build/windows/nsis/installer.nsi"), W("installer.nsi"));
            Run(compiler, work, [flag + "V2", flag + "INPUTCHARSET", "UTF8", "installer.nsi"]);
            RequirePe(W(artifact));

            var sha256 = Hash(W(artifact));
            var sourceSha = Environment.GetEnvironmentVariable("WEBASSISTANT_SOURCE_SHA");
            var provenance = new
            {
                artifact, version, sourceSha = string.IsNullOrWhiteSpace(sourceSha) ? "unknown" : sourceSha,
                rid = "win-x64", sha256, size = new FileInfo(W(artifact)).Length, sdkVersion = sdk,
                configMode = sourceSeed ? "source-appsettings" : "generated-default", metadataMode = mode,
                applicationName = name, installerBaseName = basename, metadataInputSha256 = inputHash,
                effectiveMetadataSha256 = effectiveHash,
                packageEntrypoint = Windows ? "build/windows/nsis/package.bat" : "build/windows/nsis/package.sh"
            };
            Write(artifact + ".sha256", $"{sha256}  {artifact}");
            Write(artifact + ".provenance.json", JsonSerializer.Serialize(provenance, new JsonSerializerOptions { WriteIndented = true }));
            Require(Hash(W(artifact)) == sha256, "NSIS EXE изменился после фиксации SHA-256.");
            // Один и тот же том; File.Move без overwrite. При ошибке удаляем только свои уже перемещённые файлы.
            var published = new List<string>();
            try
            {
                foreach (var file in outputs)
                {
                    var destination = Path.Combine(output, file);
                    File.Move(W(file), destination, overwrite: false);
                    published.Add(destination);
                }
            }
            catch
            {
                foreach (var file in published) File.Delete(file);
                throw;
            }
            Console.WriteLine($"NSIS A2: {artifact}; SDK={sdk}; makensis={nsisVersion}; установка NOT RUN");
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static void WriteInventory(string app, string work)
    {
        // Linux FileAttributes не отличает FIFO/socket от обычного файла.
        if (!Windows)
            Require(Run("find", app, [".", "-mindepth", "1", "!", "-type", "f", "!", "-type", "d", "-print", "-quit"],
                capture: true).Length == 0, "Недопустимый тип Windows payload.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        var manifest = new List<string>();
        var checks = new List<string>();
        var removals = new List<string>();
        void Visit(string directory)
        {
            // Validate against the same enumeration that generates Delete and RMDir.
            // Never descend into an unexpected directory, even on a retry.
            var entries = Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal).ToArray();
            var id = checks.Count;
            var target = directory == app ? "$INSTDIR" :
                "$INSTDIR\\" + Path.GetRelativePath(app, directory).Replace('/', '\\');
            checks.Add($"  !insertmacro BeginInventory \"{target}\" {id}");
            if (directory == app)
            {
                checks.Add($"  StrCmp $1 \"uninstall.exe\" known_{id}");
                checks.Add($"  StrCmp $1 \".nsis-managed-files\" known_{id}");
            }
            foreach (var entry in entries)
                checks.Add($"  StrCmp $1 \"{Path.GetFileName(entry)}\" known_{id}");
            checks.Add($"  !insertmacro EndInventory \"{target}\" {id}");
            foreach (var entry in entries)
            {
                var relative = Path.GetRelativePath(app, entry).Replace(Path.DirectorySeparatorChar, '/');
                var attr = File.GetAttributes(entry);
                Require(Regex.IsMatch(relative, @"^[A-Za-z0-9._/-]+$") &&
                    (attr & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0, "Недопустимый путь Windows payload.");
                foreach (var part in relative.Split('/'))
                    Require(!part.EndsWith('.') && !Regex.IsMatch(part.Split('.')[0],
                        @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                        "Зарезервированный путь Windows.");
                Require(!relative.Equals("uninstall.exe", StringComparison.OrdinalIgnoreCase) && seen.Add(relative),
                    "Коллизия имени Windows payload.");
                var win = relative.Replace('/', '\\');
                if ((attr & FileAttributes.Directory) != 0)
                {
                    checks.Add($"  !insertmacro CheckDirectory \"$INSTDIR\\{win}\"");
                    Visit(entry);
                    removals.Add($"  !insertmacro RemoveDirectory \"$INSTDIR\\{win}\"");
                }
                else
                {
                    manifest.Add($"{Hash(entry)} {relative}");
                    checks.Add($"  !insertmacro CheckFile \"$INSTDIR\\{win}\"");
                    files.Add($"  ClearErrors\n  Delete \"$INSTDIR\\{win}\"\n  IfErrors failed");
                }
            }
        }
        Visit(app);
        Require(!seen.Contains(".nsis-managed-files"), "Коллизия имени описи NSIS.");
        File.WriteAllLines(Path.Combine(app, ".nsis-managed-files"), manifest, Utf8);
        files.Add("  !insertmacro RemoveKnownFile \"$INSTDIR\\.nsis-managed-files\"");
        foreach (var (file, lines) in new[] { ("remove-files.nsh", files), ("check-dirs.nsh", checks), ("remove-dirs.nsh", removals) })
            File.WriteAllText(Path.Combine(work, file), string.Join("\n", lines) + "\n", Utf8);
    }

    private static string Literal(string value, bool runtime)
    {
        var result = new StringBuilder();
        foreach (var ch in value)
            result.Append(ch switch
            {
                '$' => runtime ? "${U+24}${U+24}" : "${U+24}",
                '"' or '\'' or (char)96 => "${U+24}\\" + ch,
                _ => ch.ToString()
            });
        return result.ToString();
    }

    private static string WindowsArg(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\') { slashes++; continue; }
            result.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes).Append(ch);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static string VersionKey(string key, string value) =>
        $"VIAddVersionKey /LANG=1049 \"{key}\" \"{Literal(value, false)}\"";
    private static string Register(string register, string value) =>
        $"  StrCpy ${register} \"{Literal(value, true)}\"";

    private static string ResolveTool(string name, string variable)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            Require(File.Exists(configured), $"Не найден {variable}.");
            return Path.GetFullPath(configured);
        }
        var exe = Windows ? name + ".exe" : name;
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).ToList();
        if (Windows && name == "makensis")
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
                directories.Add(Path.Combine(Environment.GetFolderPath(folder), "NSIS"));
        foreach (var directory in directories.Where(dir => !string.IsNullOrWhiteSpace(dir)))
        {
            var path = Path.Combine(directory.Trim('"'), exe);
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        throw new InvalidOperationException($"Не найден {exe}. Установите .NET SDK 10 / NSIS 3.09 или задайте {variable}.");
    }

    private static string Run(string executable, string directory, string[] arguments,
        bool capture = false, IReadOnlyDictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardOutput = capture };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Не запущен {Path.GetFileName(executable)}.");
        var stdout = capture ? process.StandardOutput.ReadToEnd() : "";
        process.WaitForExit();
        Require(process.ExitCode == 0, $"{Path.GetFileName(executable)}: exit {process.ExitCode}.");
        return stdout.Trim();
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void RequirePe(string path)
    {
        using var stream = File.OpenRead(path);
        Require(stream.ReadByte() == 'M' && stream.ReadByte() == 'Z', "Не сформирован Windows PE payload.");
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
