using WebAssistant.FileSystem;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class FilePublicationTests : IDisposable
{
    private readonly string root;
    private readonly IRootedFileSystem fileSystem;

    public FilePublicationTests()
    {
        root = Path.Combine(
            Path.GetTempPath(),
            "webassistant-publication-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        fileSystem = CreateFileSystem(root);
    }

    [Fact]
    public async Task PublishNewFileAsync_FinalNameIsInvisibleUntilSourceCompletes()
    {
        await fileSystem.CreateDirectoryAsync("incoming");
        var source = new GatedReadStream("complete-payload"u8.ToArray());

        var publication = fileSystem.PublishNewFileAsync(
            "incoming/payload.bin",
            source).AsTask();

        await source.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(File.Exists(Path.Combine(root, "incoming", "payload.bin")));

        // Linux uses an unnamed inode: even a partially written upload has
        // no entry in the exchange directory.
        if (OperatingSystem.IsLinux())
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "incoming")));
        }

        source.Release();
        await publication;
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(root, "incoming")));

        Assert.Equal(
            "complete-payload"u8.ToArray(),
            await File.ReadAllBytesAsync(Path.Combine(root, "incoming", "payload.bin")));
    }

    [Fact]
    public async Task PublishNewFileAsync_DestinationCollisionNeverOverwrites()
    {
        await fileSystem.CreateDirectoryAsync("incoming");
        var destination = Path.Combine(root, "incoming", "payload.bin");
        await File.WriteAllTextAsync(destination, "ORIGINAL");

        await using var source = new MemoryStream("replacement"u8.ToArray());
        var error = await Assert.ThrowsAsync<FileSystemOperationException>(async () =>
            await fileSystem.PublishNewFileAsync("incoming/payload.bin", source));

        Assert.Equal(FileSystemErrorCodes.DestinationExists, error.Code);
        Assert.Equal("ORIGINAL", await File.ReadAllTextAsync(destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(root, "incoming")));
    }

    [Fact]
    public async Task PublishNewFileAsync_CancellationLeavesNoFinalOrStagingFile()
    {
        await fileSystem.CreateDirectoryAsync("incoming");
        var source = new GatedReadStream("cancel-me"u8.ToArray());
        using var cancellation = new CancellationTokenSource();

        var publication = fileSystem.PublishNewFileAsync(
            "incoming/cancelled.bin",
            source,
            cancellation.Token).AsTask();

        await source.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await publication);

        Assert.False(File.Exists(Path.Combine(root, "incoming", "cancelled.bin")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "incoming")));
        var stagingDirectory = Path.Combine(
            root,
            FileSystemInternalNames.StagingDirectory);
        if (OperatingSystem.IsLinux())
        {
            Assert.False(Directory.Exists(stagingDirectory));
        }
        else
        {
            Assert.True(Directory.Exists(stagingDirectory));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingDirectory));
        }
    }

    [Fact]
    public async Task PublishNewFileAsync_ConcurrentSameDestinationHasExactlyOneWinner()
    {
        await fileSystem.CreateDirectoryAsync("incoming");
        await using var firstSource = new MemoryStream("FIRST"u8.ToArray());
        await using var secondSource = new MemoryStream("SECOND"u8.ToArray());

        var first = CaptureAsync(() =>
            fileSystem.PublishNewFileAsync("incoming/race.bin", firstSource).AsTask());
        var second = CaptureAsync(() =>
            fileSystem.PublishNewFileAsync("incoming/race.bin", secondSource).AsTask());

        var results = await Task.WhenAll(first, second);
        Assert.Single(results, result => result is null);
        var loser = Assert.Single(results, result => result is not null);
        var conflict = Assert.IsType<FileSystemOperationException>(loser);
        Assert.Equal(FileSystemErrorCodes.DestinationExists, conflict.Code);

        var content = await File.ReadAllTextAsync(Path.Combine(root, "incoming", "race.bin"));
        Assert.Contains(content, new[] { "FIRST", "SECOND" });
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(root, "incoming")));
    }

    [Fact]
    public async Task PublishNewFileAsync_ZeroByteSourceCreatesEmptyFile()
    {
        await fileSystem.CreateDirectoryAsync("incoming");
        await using var source = new MemoryStream(Array.Empty<byte>());

        await fileSystem.PublishNewFileAsync("incoming/empty.bin", source);

        var path = Path.Combine(root, "incoming", "empty.bin");
        Assert.True(File.Exists(path));
        Assert.Equal(0, new FileInfo(path).Length);
    }

    [Fact]
    public async Task StartupCleanup_RemovesOnlyOwnedOrphanUploadFiles()
    {
        var cleanupRoot = Path.Combine(
            Path.GetTempPath(),
            "webassistant-staging-cleanup-tests",
            Guid.NewGuid().ToString("N"));
        var stagingDirectory = Path.Combine(
            cleanupRoot,
            FileSystemInternalNames.StagingDirectory);
        Directory.CreateDirectory(stagingDirectory);

        var orphan = Path.Combine(
            stagingDirectory,
            string.Concat(
                FileSystemInternalNames.StagingFilePrefix,
                Guid.NewGuid().ToString("N")));
        var foreignFile = Path.Combine(stagingDirectory, "keep.txt");
        var prefixDirectory = Path.Combine(
            stagingDirectory,
            string.Concat(
                FileSystemInternalNames.StagingFilePrefix,
                "foreign-directory"));

        await File.WriteAllTextAsync(orphan, "ORPHAN");
        await File.WriteAllTextAsync(foreignFile, "KEEP");
        Directory.CreateDirectory(prefixDirectory);

        IDisposable? cleanupFileSystem = null;
        try
        {
            cleanupFileSystem = CreateFileSystem(cleanupRoot) as IDisposable;

            Assert.False(File.Exists(orphan));
            Assert.True(File.Exists(foreignFile));
            Assert.True(Directory.Exists(prefixDirectory));
        }
        finally
        {
            cleanupFileSystem?.Dispose();
            try
            {
                Directory.Delete(cleanupRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task LinuxPublication_ParentReplacedDuringUploadDoesNotReceiveFile()
    {
        if (!OperatingSystem.IsLinux()) return;
        await fileSystem.CreateDirectoryAsync("incoming");
        using var source = new GatedReadStream("complete"u8.ToArray());
        var publication = fileSystem.PublishNewFileAsync("incoming/file.bin", source).AsTask();
        await source.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Directory.Move(Path.Combine(root, "incoming"), Path.Combine(root, "moved"));
        Directory.CreateDirectory(Path.Combine(root, "incoming"));
        source.Release();

        var error = await Assert.ThrowsAsync<FileSystemOperationException>(async () => await publication);
        Assert.Equal(FileSystemErrorCodes.UnsafeLink, error.Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "incoming")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "moved")));
    }

    [Fact]
    public async Task LinuxPublication_SourceFailureLeavesNoNames()
    {
        if (!OperatingSystem.IsLinux()) return;
        await fileSystem.CreateDirectoryAsync("incoming");
        using var source = new FailingReadStream();
        await Assert.ThrowsAsync<IOException>(async () =>
            await fileSystem.PublishNewFileAsync("incoming/file.bin", source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "incoming")));
    }

    private const string CrashRootVariable = "WA_TEST_UNNAMED_UPLOAD_CRASH_ROOT";

    [Fact]
    public async Task LinuxPublication_KilledProcessLeavesNoNames()
    {
        if (!OperatingSystem.IsLinux()) return;

        var crashRoot = Path.Combine(root, "crash");
        Directory.CreateDirectory(crashRoot);
        var ready = crashRoot + ".ready";
        var info = new System.Diagnostics.ProcessStartInfo(
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("vstest");
        info.ArgumentList.Add(typeof(FilePublicationTests).Assembly.Location);
        info.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=" +
            typeof(FilePublicationTests).FullName + "." + nameof(LinuxPublication_InterruptedUploadChild));
        info.Environment[CrashRootVariable] = crashRoot;

        using var process = System.Diagnostics.Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (!File.Exists(ready))
            {
                if (process.HasExited)
                {
                    Assert.Fail($"Дочерний тест завершился до записи: {await stdout} {await stderr}");
                }

                await Task.Delay(50, timeout.Token);
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(crashRoot));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }

        // Проверка без перезапуска службы и без запуска очистки.
        Assert.Empty(Directory.EnumerateFileSystemEntries(crashRoot));
        using var restarted = new LinuxRootedFileSystem(crashRoot);
        await restarted.PublishNewFileAsync("file.bin", new MemoryStream("retry"u8.ToArray()));
        Assert.Equal("retry", await File.ReadAllTextAsync(Path.Combine(crashRoot, "file.bin")));
        Assert.Single(Directory.EnumerateFileSystemEntries(crashRoot));
    }

    [Fact]
    public async Task LinuxPublication_InterruptedUploadChild()
    {
        var crashRoot = Environment.GetEnvironmentVariable(CrashRootVariable);
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(crashRoot)) return;

        // Тест выполняется в отдельном процессе, чтобы не менять umask
        // других тестов. Перед публикацией уже созданы и проверены 0664/0777.
        _ = Umask(0x3F); // 0077
        using var child = new LinuxRootedFileSystem(crashRoot);
        await child.CreateDirectoryAsync("directory");
        Assert.Equal(0x3Fu, Umask(0x3F));
        Assert.Equal((UnixFileMode)0x1FF, File.GetUnixFileMode(Path.Combine(crashRoot, "directory")));

        var conflict = await Assert.ThrowsAsync<FileSystemOperationException>(() =>
            child.CreateDirectoryAsync("directory").AsTask());
        Assert.Equal(FileSystemErrorCodes.DestinationExists, conflict.Code);
        Assert.Equal(0x3Fu, Umask(0x3F));

        await child.PublishNewFileAsync("mode.bin", new MemoryStream("mode"u8.ToArray()));
        Assert.Equal((UnixFileMode)0x1B4, File.GetUnixFileMode(Path.Combine(crashRoot, "mode.bin")));
        await child.DeleteFileAsync("mode.bin");
        await child.DeleteEmptyDirectoryAsync("directory");
        Assert.Equal(0x3Fu, Umask(0x3F));

        using var source = new GatedReadStream(new byte[128 * 1024], gateAfterFirstRead: true);
        var publication = child.PublishNewFileAsync("file.bin", source).AsTask();
        await source.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await File.WriteAllTextAsync(crashRoot + ".ready", "partial");
        await publication; // родитель завершает процесс через SIGKILL
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "umask")]
    private static extern uint Umask(uint mode);

    private static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static IRootedFileSystem CreateFileSystem(string rootDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsRootedFileSystem(rootDirectory);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxRootedFileSystem(rootDirectory);
        }

        throw new PlatformNotSupportedException();
    }

    public void Dispose()
    {
        (fileSystem as IDisposable)?.Dispose();
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class FailingReadStream() : MemoryStream(new byte[128 * 1024])
    {
        private bool started;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (started) throw new IOException("source failure");
            started = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class GatedReadStream : Stream
    {
        private readonly MemoryStream inner;
        private readonly TaskCompletionSource readStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool gateUsed;
        private readonly bool gateAfterFirstRead;
        private bool firstRead;

        internal GatedReadStream(byte[] bytes, bool gateAfterFirstRead = false)
        {
            inner = new MemoryStream(bytes, writable: false);
            this.gateAfterFirstRead = gateAfterFirstRead;
        }

        internal TaskCompletionSource ReadStarted => readStarted;

        internal void Release() => release.TrySetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (gateAfterFirstRead && !firstRead)
            {
                firstRead = true;
                return await inner.ReadAsync(buffer, cancellationToken);
            }

            if (!gateUsed)
            {
                gateUsed = true;
                readStarted.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
