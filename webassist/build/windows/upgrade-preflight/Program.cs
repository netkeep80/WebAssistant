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

        if (args.Length > 0 && args[0] is "--inspect-nsis" or "--prepare-nsis-install" or
            "--seed-nsis" or "--verify-nsis" or "--upgrade-nsis")
        {
            if (args.Length != 2) return 1;
            try
            {
                return await NsisUpgrade.RunAsync(args[0], args[1]);
            }
            catch (Exception exception)
            {
                var message = $"nsis-upgrade-fail type={exception.GetType().Name} message={Sanitize(exception.Message)}";
                Console.Error.WriteLine(message);
                TryWriteDiagnostic(message);
                TryWriteNsisReason(NsisReason(exception));
                return 1;
            }
        }

        if (args is not ["--stop-nsis"]) return 1;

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
            var orchestrator = new UpgradePreflightOrchestrator(environment, policy);
            await orchestrator.RunAsync(CancellationToken.None);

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

    internal static void TryWriteNsisReason(string reason)
    {
        try
        {
            using var output = new StreamWriter(new FileStream(Path.Combine(AppContext.BaseDirectory, "reason.txt"),
                FileMode.CreateNew, FileAccess.Write), System.Text.Encoding.Unicode);
            output.Write(reason);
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
