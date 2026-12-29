using System.Text;

namespace WebAssistant.UpgradePreflight;

// Keep the exact ten-field v0.3.122 wire format. Validate once before recovery
// changes the installed tree, registration or service.
internal sealed record NsisUpgradeJournal(
    string PreviousVersion, string DisplayName, string Publisher,
    string ServiceName, string ServiceDescription, bool WasRunning, bool HadExample,
    string IncomingVersion, string PreviousInventory, string IncomingInventory)
{
    internal static NsisUpgradeJournal Read(string path) => Parse(ReadFields(path, 10));

    internal static NsisUpgradeJournal Parse(string[] fields)
    {
        if (fields.Length != 10 ||
            NsisUpgradeDecision.ParseVersion(fields[0]) is not { } previous ||
            NsisUpgradeDecision.ParseVersion(fields[7]) is not { } incoming ||
            previous > incoming ||
            fields[5] is not ("0" or "1") || fields[6] is not ("0" or "1") ||
            (fields[8].Length != 0 && !IsHash(fields[8])) || !IsHash(fields[9]) ||
            fields.Any(field => field.Contains('\0')))
            throw new UpgradePreflightException("Повреждён журнал обновления NSIS.");
        return new(fields[0], fields[1], fields[2], fields[3], fields[4],
            fields[5] == "1", fields[6] == "1", fields[7], fields[8], fields[9]);
    }

    internal string[] ToFields() =>
        [PreviousVersion, DisplayName, Publisher, ServiceName, ServiceDescription,
         WasRunning ? "1" : "0", HadExample ? "1" : "0", IncomingVersion, PreviousInventory, IncomingInventory];

    internal static bool IsHash(string value) =>
        value.Length == 64 && value.All(c => char.IsAsciiHexDigitLower(c));

    internal static string[] ReadFields(string file, int count)
    {
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            var fields = File.ReadAllLines(file, utf8)
                .Select(line => utf8.GetString(Convert.FromBase64String(line))).ToArray();
            if (fields.Length != count)
                throw new UpgradePreflightException($"Неполная запись: {file}.");
            return fields;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw new UpgradePreflightException($"Повреждённая запись: {file}.");
        }
    }
}

// These steps are attempted only after the old owner and payload are proven.
// Failure of example/SCM metadata/ARP restoration must not suppress the
// independent attempt to restore the previous service state.
internal static class NsisRecoverySteps
{
    internal static async Task CompleteAsync(Action restoreTemps, Action restoreExample,
        Func<Task> restoreMetadata, Action restoreRegistration, Func<Task> restoreService,
        Action<string> trace)
    {
        var failures = new List<Exception>();
        async Task Attempt(string stage, Func<Task> action)
        {
            try { await action(); trace(stage + "-pass"); }
            catch (Exception error)
            {
                trace(stage + "-fail");
                failures.Add(new InvalidOperationException($"{stage}: {error.Message}", error));
            }
        }
        static Func<Task> Sync(Action action) => () => { action(); return Task.CompletedTask; };
        await Attempt("rollback-temps", Sync(restoreTemps));
        await Attempt("rollback-example", Sync(restoreExample));
        await Attempt("rollback-metadata", restoreMetadata);
        await Attempt("rollback-registration", Sync(restoreRegistration));
        await Attempt("rollback-service", restoreService);
        if (failures.Count != 0)
            throw new AggregateException("Восстановление не завершено. " +
                string.Join("; ", failures.Select(error => error.Message)), failures);
    }
}
