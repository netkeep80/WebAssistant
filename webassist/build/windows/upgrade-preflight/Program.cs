namespace WebAssistant.UpgradePreflight;

internal static class Program
{
    private const string DiagnosticFileName = "WebAssistant-UpgradePreflight.log";

    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            const string message = "preflight-fail reason=windows-only";
            Console.Error.WriteLine(message);
            TryWriteDiagnostic(message);
            return 1;
        }

        if (args.Length == 2 && args[0] is "--inspect-nsis" or "--upgrade-nsis" or "--seed-nsis")
        {
            try
            {
                return await NsisUpgrade.RunAsync(args[0], args[1]);
            }
            catch (Exception exception)
            {
                var message = $"nsis-upgrade-fail type={exception.GetType().Name} message={Sanitize(exception.Message)}";
                Console.Error.WriteLine(message);
                TryWriteDiagnostic(message);
                TryWriteNsisReason(exception);
                return 1;
            }
        }

        if (args.Length != 0 && args[0] == "--prepare-nsis-install")
        {
            if (args.Length != 1 && (args.Length != 2 || NsisUpgradeDecision.ParseVersion(args[1]) is null))
                return 1;
            try
            {
                var backup = NsisResidualInstall.Prepare();
                var message = backup is null ? "nsis-prepare-pass root=absent" : $"nsis-prepare-pass preserved={backup}";
                Console.WriteLine(message);
                TryWriteDiagnostic(message);
                return 0;
            }
            catch (Exception exception)
            {
                var message = $"nsis-prepare-fail type={exception.GetType().Name} message={Sanitize(exception.Message)}";
                Console.Error.WriteLine(message);
                TryWriteDiagnostic(message);
                TryWriteNsisReason(exception);
                return 1;
            }
        }

        var policy = new UpgradePreflightPolicy(
            ServiceStopTimeout: TimeSpan.FromSeconds(15),
            WorkerGraceTimeout: TimeSpan.FromSeconds(3),
            PostTerminateTimeout: TimeSpan.FromSeconds(2),
            PollInterval: TimeSpan.FromMilliseconds(100));

        try
        {
            const string startMessage = "preflight-start service=WebAssistant";
            Console.WriteLine(startMessage);
            TryWriteDiagnostic(startMessage);

            using var environment = new RetainedServiceProcessUpgradeEnvironment();
            var serviceBeforeStop = environment.TryGetWebAssistantService();
            var orchestrator = new UpgradePreflightOrchestrator(environment, policy);
            await orchestrator.RunAsync(CancellationToken.None);

            // The NSIS uninstaller preserves its already-persistent state.
            // Legacy configuration migration belongs to the unchanged WiX path.
            if (serviceBeforeStop is not null && args is not ["--stop-nsis"])
            {
                var legacyApplicationRoot = Path.GetDirectoryName(
                    serviceBeforeStop.ExecutablePath);
                if (!string.IsNullOrWhiteSpace(legacyApplicationRoot))
                {
                    WindowsConfigurationMigration.Migrate(
                        legacyApplicationRoot,
                        Environment.GetFolderPath(
                            Environment.SpecialFolder.CommonApplicationData));
                    const string migrationMessage = "config-migration outcome=complete";
                    Console.WriteLine(migrationMessage);
                    TryWriteDiagnostic(migrationMessage);
                }
            }

            const string passMessage = "preflight-pass";
            Console.WriteLine(passMessage);
            TryWriteDiagnostic(passMessage);
            return 0;
        }
        catch (Exception exception)
        {
            var message =
                $"preflight-fail type={exception.GetType().Name} message={Sanitize(exception.Message)}";
            Console.Error.WriteLine(message);
            TryWriteDiagnostic(message);
            return 1;
        }
    }

    internal static string NsisReason(Exception exception) => exception switch
    {
        AggregateException => "Восстановление не завершено. Не удаляйте файлы. Передайте журнал администратору.",
        UpgradePreflightException { UserMessage: { } reason } => reason,
        _ when exception.Message.Contains("1072", StringComparison.Ordinal) =>
            "Удаление прежней службы ещё не завершено. Закройте окно служб и повторите установку.",
        _ => Sanitize(exception.Message)
    };

    private static void TryWriteNsisReason(Exception exception)
    {
        try
        {
            using var output = new StreamWriter(new FileStream(Path.Combine(AppContext.BaseDirectory, "reason.txt"),
                FileMode.CreateNew, FileAccess.Write), System.Text.Encoding.Unicode);
            output.Write(NsisReason(exception));
        }
        catch { /* diagnostic fallback is the existing TEMP log */ }
    }

    internal static void TryWriteDiagnostic(string message)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), DiagnosticFileName);
            File.AppendAllText(
                path,
                $"{DateTimeOffset.UtcNow:O} {Sanitize(message)}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never change upgrade behavior.
        }
    }

    private static string Sanitize(string message) =>
        message.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
