using System.Text;
using NAPS2.Images;
using NAPS2.Images.Gtk;
using NAPS2.Pdf;
using NAPS2.Scan;
using NAPS2.Scan.Exceptions;

#pragma warning disable CA2252

namespace WebAssistant.Scanning;

internal sealed class LinuxScanAdapter : IScanAdapter, IDisposable
{
    private readonly ScanningContext scanningContext;
    private readonly ScanController controller;

    internal LinuxScanAdapter()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Linux scanner adapter доступен только на Linux.");
        }

        scanningContext = new ScanningContext(new GtkImageContext());
        controller = new ScanController(scanningContext);
    }

    public async Task<ScannerDiscoveryResult> GetScannersAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var devices = await controller.GetDeviceList(Driver.Sane);
        cancellationToken.ThrowIfCancellationRequested();

        var scanners = devices
            .Select(device => new ScannerDevice(
                ScannerIdentity.Create(ScannerBackend.Sane, device.ID),
                device.Name,
                ScannerBackend.Sane,
                SupportsFlatbed: false,
                SupportsFeeder: false,
                SupportsDuplex: false,
                FeederPaperState.Unknown,
                Capabilities: null))
            .ToArray();
        return new ScannerDiscoveryResult(scanners);
    }

    public async Task<ScannerDevice?> GetScannerCapabilitiesAsync(
        string scannerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scannerId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!ScannerIdentity.TryParse(scannerId, out var backend) || backend != ScannerBackend.Sane)
        {
            throw new InvalidOperationException(
                $"ScannerId '{scannerId}' не принадлежит SANE backend.");
        }

        var devices = await EnumerateSelectedBackendAsync(cancellationToken);
        var matches = devices
            .Where(candidate => string.Equals(
                ScannerIdentity.Create(ScannerBackend.Sane, candidate.ID),
                scannerId,
                StringComparison.Ordinal))
            .ToArray();

        if (matches.Length == 0)
        {
            return null;
        }

        if (matches.Length > 1)
        {
            throw new InvalidOperationException(
                $"ScannerId '{scannerId}' неоднозначен внутри SANE backend.");
        }

        var device = matches[0];
        var caps = await ScannerStageException.RunAsync("capabilities", () => controller.GetCaps(device, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        var paperSourceCaps = caps.PaperSourceCaps;
        return new ScannerDevice(
            scannerId,
            device.Name,
            ScannerBackend.Sane,
            paperSourceCaps?.SupportsFlatbed ?? false,
            paperSourceCaps?.SupportsFeeder ?? false,
            paperSourceCaps?.SupportsDuplex ?? false,
            MapFeederPaperState(paperSourceCaps?.FeederHasPaper),
            Naps2ScannerCapabilityMapper.From(caps));
    }

    public Task<Stream> ScanAsync(string scannerId, CancellationToken cancellationToken = default) =>
        ScanAsync(scannerId, ScanSource.Glass, ScannerEffectiveSettings.Unspecified, cancellationToken);

    public Task<Stream> ScanAsync(
        string scannerId,
        ScanSource source,
        CancellationToken cancellationToken = default) =>
        ScanAsync(scannerId, source, ScannerEffectiveSettings.Unspecified, cancellationToken);

    public async Task<Stream> ScanAsync(
        string scannerId,
        ScanSource source,
        ScannerEffectiveSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scannerId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!ScannerIdentity.TryParse(scannerId, out var backend) || backend != ScannerBackend.Sane)
        {
            throw new InvalidOperationException(
                $"ScannerId '{scannerId}' не принадлежит SANE backend.");
        }

        var devices = await EnumerateSelectedBackendAsync(cancellationToken);
        var matches = devices
            .Where(candidate => string.Equals(
                ScannerIdentity.Create(ScannerBackend.Sane, candidate.ID),
                scannerId,
                StringComparison.Ordinal))
            .ToArray();

        if (matches.Length == 0)
        {
            throw new InvalidOperationException($"Сканер с идентификатором '{scannerId}' не найден.");
        }

        if (matches.Length > 1)
        {
            throw new InvalidOperationException(
                $"ScannerId '{scannerId}' неоднозначен внутри SANE backend.");
        }

        var device = matches[0];
        var caps = await ScannerStageException.RunAsync("capabilities", () => controller.GetCaps(device, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            EnsureSourceSupported(caps.PaperSourceCaps, source);
        }
        catch (Exception exception) when (ScannerStageException.CanWrap(exception))
        {
            throw new ScannerStageException("validation", exception);
        }

        var options = new ScanOptions
        {
            Driver = Driver.Sane,
            Device = device,
            PaperSource = MapPaperSource(source)
        };
        Naps2ScannerCapabilityMapper.Apply(options, settings);

        var images = new List<ProcessedImage>();
        var pageStarted = 0;
        void ObservePageStart(object? sender, PageStartEventArgs args) =>
            Interlocked.Exchange(ref pageStarted, 1);
        try
        {
            controller.PageStart += ObservePageStart;
            try
            {
                await foreach (var image in controller.Scan(options, cancellationToken).WithCancellation(cancellationToken))
                {
                    images.Add(image);
                }
            }
            catch (DeviceFeederEmptyException exception) when (source == ScanSource.Feeder && images.Count == 0)
            {
                throw new ScannerStageException("acquisition", new ScannerFeederEmptyException(exception), 0);
            }
            catch (Exception exception) when (ScannerStageException.CanWrap(exception))
            {
                throw ScannerStageException.FromCompletedAcquisition(
                    exception, images.Count, Volatile.Read(ref pageStarted) != 0, ScannerBackend.Sane);
            }
            finally
            {
                controller.PageStart -= ObservePageStart;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (images.Count == 0)
            {
                if (source == ScanSource.Feeder)
                {
                    throw new ScannerStageException("acquisition", new ScannerFeederEmptyException(), 0);
                }

                throw new ScannerStageException("acquisition", new InvalidOperationException("Сканер не вернул ни одной страницы."), 0);
            }

            var pdf = new ScannerPdfStream(images.Count);
            try
            {
                var exporter = new PdfExporter(scanningContext);
                if (!await exporter.Export(pdf, images))
                {
                    throw new InvalidOperationException("Не удалось сформировать PDF из отсканированных страниц.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (pdf.Length < 5)
                {
                    throw new InvalidOperationException("Полученный PDF слишком короткий.");
                }

                pdf.Position = 0;
                var signatureBytes = new byte[5];
                var bytesRead = await pdf.ReadAsync(signatureBytes.AsMemory(), cancellationToken);
                if (bytesRead != 5 || Encoding.ASCII.GetString(signatureBytes) != "%PDF-")
                {
                    throw new InvalidOperationException("Сканирование не сформировало корректный PDF.");
                }

                pdf.Position = 0;
                return pdf;
            }
            catch (Exception exception)
            {
                pdf.Dispose();
                if (ScannerStageException.CanWrap(exception))
                    throw new ScannerStageException("pdf_generation", exception, images.Count);
                throw;
            }
        }
        finally
        {
            foreach (var image in images)
            {
                image.Dispose();
            }
        }
    }

    private async Task<List<ScanDevice>> EnumerateSelectedBackendAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var devices = await controller.GetDeviceList(Driver.Sane);
            cancellationToken.ThrowIfCancellationRequested();
            return devices;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ScannerBackendUnavailableException(ScannerBackend.Sane, exception);
        }
    }

    private static FeederPaperState MapFeederPaperState(bool? feederHasPaper) => feederHasPaper switch
    {
        true => FeederPaperState.Present,
        false => FeederPaperState.Absent,
        null => FeederPaperState.Unknown
    };

    private static void EnsureSourceSupported(PaperSourceCaps? paperSourceCaps, ScanSource source)
    {
        if (paperSourceCaps is null)
        {
            throw new InvalidOperationException(
                "SANE не сообщил доступные источники; явный источник сканирования не может быть подтверждён.");
        }

        var supported = source switch
        {
            ScanSource.Glass => paperSourceCaps.SupportsFlatbed,
            ScanSource.Feeder => paperSourceCaps.SupportsFeeder,
            ScanSource.Duplex => paperSourceCaps.SupportsDuplex,
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
        };

        if (!supported)
        {
            throw new InvalidOperationException(
                $"Запрошенный источник '{source}' не поддерживается выбранным SANE-устройством.");
        }
    }

    private static PaperSource MapPaperSource(ScanSource source) => source switch
    {
        ScanSource.Glass => PaperSource.Flatbed,
        ScanSource.Feeder => PaperSource.Feeder,
        ScanSource.Duplex => PaperSource.Duplex,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    };

    public void Dispose() => scanningContext.Dispose();
}

#pragma warning restore CA2252
