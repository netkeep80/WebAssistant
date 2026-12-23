using System.Runtime.InteropServices;
using System.Net.Sockets;
using WebAssistant.FileSystem;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class LinuxRootedFileSystemTests : IDisposable
{
    private readonly string testRoot;
    private readonly string root;
    private readonly string outside;

    public LinuxRootedFileSystemTests()
    {
        testRoot = Path.Combine(
            Path.GetTempPath(),
            "webassistant-linux-rooted-tests",
            Guid.NewGuid().ToString("N"));
        root = Path.Combine(testRoot, "root");
        outside = Path.Combine(testRoot, "outside");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
    }

    [Fact]
    public void LinuxMetadata_DoesNotImportUnavailableLegacyLibcSymbols()
    {
        // ALT Linux p10 (glibc 2.32): эти публичные символы отсутствуют.
        var imports = typeof(LinuxRootedFileSystem)
            .GetMethods(System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Static)
            .SelectMany(method => method.GetCustomAttributes(
                typeof(DllImportAttribute), false).Cast<DllImportAttribute>())
            .Select(import => import.EntryPoint)
            .ToArray();

        Assert.DoesNotContain("fstat", imports);
        Assert.DoesNotContain("fstatat", imports);
        Assert.DoesNotContain("fstat64", imports);
        Assert.DoesNotContain("fstatat64", imports);
        Assert.Contains("statx", imports);
    }

    [Fact]
    public async Task LinuxRootedFileSystem_NormalOperationsStayInsideRoot()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fileSystem = new LinuxRootedFileSystem(root);
        await fileSystem.CreateDirectoryAsync("incoming");
        var originalPath = Path.Combine(root, "incoming", "a.bin");
        await File.WriteAllBytesAsync(originalPath, "payload"u8.ToArray());

        var page = await fileSystem.ListAsync("incoming", 200, null);
        var entry = Assert.Single(page.Entries);
        Assert.Equal("a.bin", entry.Name);
        Assert.Equal(RootedEntryKind.File, entry.Kind);
        Assert.Equal(7, entry.Size);
        Assert.Null(entry.RestrictionCode);

        await using (var stream = await fileSystem.OpenReadAsync("incoming/a.bin"))
        using (var reader = new StreamReader(stream))
        {
            Assert.Equal("payload", await reader.ReadToEndAsync());
        }

        await fileSystem.MoveNoReplaceAsync(
            "incoming/a.bin",
            "incoming/b.bin",
            RootedEntryKind.File);
        Assert.False(File.Exists(originalPath));
        Assert.True(File.Exists(Path.Combine(root, "incoming", "b.bin")));

        await File.WriteAllTextAsync(
            Path.Combine(root, "incoming", "occupied.bin"),
            "original");
        var conflict = await Assert.ThrowsAsync<FileSystemOperationException>(async () =>
            await fileSystem.MoveNoReplaceAsync(
                "incoming/b.bin",
                "incoming/occupied.bin",
                RootedEntryKind.File));
        Assert.Equal(FileSystemErrorCodes.DestinationExists, conflict.Code);
        Assert.Equal(
            "original",
            await File.ReadAllTextAsync(Path.Combine(root, "incoming", "occupied.bin")));

        await fileSystem.MoveReplaceToAsync(
            "incoming/b.bin",
            fileSystem,
            "incoming/occupied.bin",
            RootedEntryKind.File);
        Assert.False(File.Exists(Path.Combine(root, "incoming", "b.bin")));
        Assert.Equal(
            "payload",
            await File.ReadAllTextAsync(Path.Combine(root, "incoming", "occupied.bin")));

        await fileSystem.DeleteFileAsync("incoming/occupied.bin");
        await fileSystem.DeleteEmptyDirectoryAsync("incoming");
        Assert.False(Directory.Exists(Path.Combine(root, "incoming")));
    }


    [Fact]
    public async Task LinuxPublication_OrdinaryExchangeModesAndNoPrivateResidue()
    {
        if (!OperatingSystem.IsLinux()) return;
        const UnixFileMode fileMode = (UnixFileMode)0x1B4; // 0664
        const UnixFileMode directoryMode = (UnixFileMode)0x1FF; // 0777
        const UnixFileMode rootMode = (UnixFileMode)0x1F8; // 0770
        File.SetUnixFileMode(root, rootMode);
        using var fileSystem = new LinuxRootedFileSystem(root);

        await fileSystem.CreateDirectoryAsync("exchange");
        var exchange = Path.Combine(root, "exchange");
        Assert.Equal(directoryMode, File.GetUnixFileMode(exchange));
        AssertNoAcl(exchange, "system.posix_acl_default");

        using var source = new MemoryStream("payload"u8.ToArray());
        await fileSystem.PublishNewFileAsync("exchange/a.bin", source);
        var published = Path.Combine(exchange, "a.bin");
        Assert.Equal(fileMode, File.GetUnixFileMode(published));
        AssertNoAcl(published, "system.posix_acl_access");
        Assert.Equal("payload", await File.ReadAllTextAsync(published));
        Assert.Equal(rootMode, File.GetUnixFileMode(root));
        Assert.Single(Directory.EnumerateFileSystemEntries(exchange));

        // Move neither re-chmods nor changes the content of existing files.
        File.SetUnixFileMode(published, (UnixFileMode)0x180); // 0600
        await fileSystem.MoveNoReplaceAsync("exchange/a.bin", "exchange/b.bin", RootedEntryKind.File);
        Assert.Equal((UnixFileMode)0x180, File.GetUnixFileMode(Path.Combine(exchange, "b.bin")));
        await fileSystem.DeleteFileAsync("exchange/b.bin");
        await fileSystem.DeleteEmptyDirectoryAsync("exchange");
        Assert.False(Directory.Exists(exchange));

        var inherited = Path.Combine(root, "inherited");
        Directory.CreateDirectory(inherited);
        File.SetUnixFileMode(inherited, (UnixFileMode)0x5F8); // setgid, no default ACL
        await fileSystem.CreateDirectoryAsync("inherited/child");
        Assert.Equal((UnixFileMode)0x5FF, File.GetUnixFileMode(Path.Combine(inherited, "child"))); // 2777
        AssertNoAcl(Path.Combine(inherited, "child"), "system.posix_acl_default");
    }

    [Fact]
    public async Task LinuxPublication_InheritsDestinationDefaultAclAndSetgid()
    {
        if (!OperatingSystem.IsLinux()) return;
        var exchange = Path.Combine(root, "exchange");
        Directory.CreateDirectory(exchange);
        File.SetUnixFileMode(exchange, (UnixFileMode)0x5F8); // 2770
        // POSIX ACL xattr v2: owner=rwx, group=r-x, mask=r-x, other=---.
        // Include a named user to check that ACL data, not only mode, is inherited.
        var acl = Convert.FromHexString(
            "02000000" +
            "01000700FFFFFFFF" +
            "0200050039300000" +
            "04000500FFFFFFFF" +
            "10000500FFFFFFFF" +
            "20000000FFFFFFFF");
        Assert.Equal(0, SetXattr(exchange, "system.posix_acl_default", acl, (nuint)acl.Length, 0));
        using var fileSystem = new LinuxRootedFileSystem(root);

        // Independent native reference creations in the same actual parent.
        var nativeFile = Path.Combine(exchange, "native.bin");
        using (var stream = new FileStream(nativeFile, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = (UnixFileMode)0x1B4
        })) { }
        var nativeDir = Path.Combine(exchange, "native-dir");
        Directory.CreateDirectory(nativeDir, (UnixFileMode)0x1FF);

        using var source = new MemoryStream("payload"u8.ToArray());
        await fileSystem.PublishNewFileAsync("exchange/wa.bin", source);
        await fileSystem.CreateDirectoryAsync("exchange/wa-dir");

        var waFile = Path.Combine(exchange, "wa.bin");
        var waDir = Path.Combine(exchange, "wa-dir");
        Assert.Equal((UnixFileMode)0x1A0, File.GetUnixFileMode(nativeFile)); // 0640
        Assert.Equal((UnixFileMode)0x5E8, File.GetUnixFileMode(nativeDir)); // 2750
        Assert.Equal(File.GetUnixFileMode(nativeFile), File.GetUnixFileMode(waFile));
        Assert.Equal(File.GetUnixFileMode(nativeDir), File.GetUnixFileMode(waDir));
        Assert.Equal(ReadAcl(nativeFile, "system.posix_acl_access"), ReadAcl(waFile, "system.posix_acl_access"));
        Assert.Equal(ReadAcl(nativeDir, "system.posix_acl_access"), ReadAcl(waDir, "system.posix_acl_access"));
        Assert.Equal(acl, ReadAcl(waDir, "system.posix_acl_default"));
        Assert.Equal(acl, ReadAcl(exchange, "system.posix_acl_default"));
        Assert.Equal(4, Directory.EnumerateFileSystemEntries(exchange).Count());
    }

    [Fact]
    public async Task LinuxPublication_RestrictiveOwnerAclUsesNativeCreationWithoutResidue()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fileSystem = new LinuxRootedFileSystem(root);
        var parent = Directory.CreateDirectory(Path.Combine(root, "restricted")).FullName;
        // user::r-x, group::---, other::---: старый staging требовал rwx
        // у владельца промежуточного каталога, хотя создание файла возможно.
        var acl = Convert.FromHexString("0200000001000500FFFFFFFF04000000FFFFFFFF20000000FFFFFFFF");
        Assert.Equal(0, SetXattr(parent, "system.posix_acl_default", acl, (nuint)acl.Length, 0));

        await fileSystem.CreateDirectoryAsync("restricted/child");
        var child = Path.Combine(parent, "child");
        Assert.Equal((UnixFileMode)0x140, File.GetUnixFileMode(child)); // 0500
        Assert.Equal(acl, ReadAcl(child, "system.posix_acl_default"));

        await fileSystem.PublishNewFileAsync("restricted/item.bin", new MemoryStream("complete"u8.ToArray()));
        var file = Path.Combine(parent, "item.bin");
        Assert.Equal((UnixFileMode)0x100, File.GetUnixFileMode(file)); // 0400
        Assert.Equal("complete", await File.ReadAllTextAsync(file));
        Assert.Equal(acl, ReadAcl(parent, "system.posix_acl_default"));
        Assert.Equal(2, Directory.EnumerateFileSystemEntries(parent).Count());
        await fileSystem.DeleteFileAsync("restricted/item.bin");
        await fileSystem.DeleteEmptyDirectoryAsync("restricted/child");
        Assert.Empty(Directory.EnumerateFileSystemEntries(parent));
    }

    [Fact]
    public async Task LinuxPublication_ConcurrentDirectoryCreationDoesNotReplaceEntries()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fileSystem = new LinuxRootedFileSystem(root);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                await fileSystem.CreateDirectoryAsync("same");
                return "created";
            }
            catch (FileSystemOperationException error)
            {
                return error.Code;
            }
        }));
        Assert.Single(results, result => result == "created");
        Assert.Equal(7, results.Count(result => result == FileSystemErrorCodes.DestinationExists));
        Assert.Single(Directory.EnumerateFileSystemEntries(root));
    }

    private static void AssertNoAcl(string path, string name)
    {
        var size = GetXattr(path, name, new byte[1], 0);
        var errno = Marshal.GetLastPInvokeError();
        Assert.Equal((nint)(-1), size);
        Assert.Equal(61, errno); // ENODATA: no synthetic ACL remains.
    }

    private static byte[] ReadAcl(string path, string name)
    {
        var buffer = new byte[4096];
        var size = GetXattr(path, name, buffer, (nuint)buffer.Length);
        Assert.True(size > 0, $"getxattr failed: {Marshal.GetLastPInvokeError()}");
        return buffer[..checked((int)size)];
    }

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetXattr(string path, string name, byte[] value, nuint size, int flags);

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetXattr(string path, string name, byte[] value, nuint size);

    [Fact]
    public async Task LinuxRootedFileSystem_StableReadRejectsExistingWriter()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var path = Path.Combine(root, "writing.bin");
        await File.WriteAllTextAsync(path, "in-progress");
        await using var writer = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        using var fileSystem = new LinuxRootedFileSystem(root);

        var error = await Assert.ThrowsAsync<FileSystemOperationException>(
            async () =>
            {
                await using var stream = await fileSystem.OpenStableReadAsync("writing.bin");
            });

        Assert.Equal(FileSystemErrorCodes.Locked, error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinuxRootedFileSystem_FifoReadRejectsWithoutWaitingForWriter(
        bool stableRead)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const string name = "blocked.fifo";
        var path = Path.Combine(root, name);
        Assert.Equal(0, MkFifo(path, 0x1B6)); // 0666: umask применяется ОС.
        using var fileSystem = new LinuxRootedFileSystem(root);

        // Отдельный поток обязателен: старый нативный openat2(O_RDONLY)
        // блокируется синхронно ещё до возврата ValueTask.
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = Task.Run(async () =>
        {
            entered.SetResult();
            await using var stream = stableRead
                ? await fileSystem.OpenStableReadAsync(name)
                : await fileSystem.OpenReadAsync(name);
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var finishedWithoutWriter = false;
        var unblockFd = -1;
        try
        {
            finishedWithoutWriter = await Task.WhenAny(
                attempt,
                Task.Delay(TimeSpan.FromSeconds(1))) == attempt;

            if (!finishedWithoutWriter)
            {
                // RED не может оставить вечный заблокированный поток в CI:
                // временно открытый writer освобождает старый openat2.
                unblockFd = OpenFifo(path, 0x2 | 0x800); // O_RDWR | O_NONBLOCK
                Assert.True(unblockFd >= 0, "Не удалось разблокировать тестовый FIFO.");
            }

            var error = await Assert.ThrowsAsync<FileSystemOperationException>(
                async () => await attempt.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(FileSystemErrorCodes.InvalidPath, error.Code);
        }
        finally
        {
            if (unblockFd >= 0)
            {
                Assert.Equal(0, CloseFifo(unblockFd));
            }
        }

        Assert.True(finishedWithoutWriter,
            "Открытие специального файла заблокировалось в ожидании FIFO writer.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinuxRootedFileSystem_UnixSocketIsNotDownloadable(
        bool stableRead)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var socket = new Socket(
            AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(root, "socket.sock")));
        using var fileSystem = new LinuxRootedFileSystem(root);

        var error = await Assert.ThrowsAsync<FileSystemOperationException>(
            async () =>
            {
                await using var stream = stableRead
                    ? await fileSystem.OpenStableReadAsync("socket.sock")
                    : await fileSystem.OpenReadAsync("socket.sock");
            });
        Assert.Equal(FileSystemErrorCodes.InvalidPath, error.Code);
    }

    [Fact]
    public async Task LinuxRootedFileSystem_MoveFailsClosedOnExpectedKindMismatch()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Directory.CreateDirectory(Path.Combine(root, "folder"));
        await File.WriteAllTextAsync(Path.Combine(root, "file.bin"), "payload");
        using var fileSystem = new LinuxRootedFileSystem(root);

        var directoryAsFile = await Assert.ThrowsAsync<FileSystemOperationException>(
            async () => await fileSystem.MoveNoReplaceAsync(
                "folder",
                "folder-moved",
                RootedEntryKind.File));
        Assert.Equal(FileSystemErrorCodes.InvalidPath, directoryAsFile.Code);
        Assert.True(Directory.Exists(Path.Combine(root, "folder")));
        Assert.False(Directory.Exists(Path.Combine(root, "folder-moved")));

        var fileAsDirectory = await Assert.ThrowsAsync<FileSystemOperationException>(
            async () => await fileSystem.MoveNoReplaceAsync(
                "file.bin",
                "file-moved.bin",
                RootedEntryKind.Directory));
        Assert.Equal(FileSystemErrorCodes.InvalidPath, fileAsDirectory.Code);
        Assert.True(File.Exists(Path.Combine(root, "file.bin")));
        Assert.False(File.Exists(Path.Combine(root, "file-moved.bin")));
    }

    [Fact]
    public async Task LinuxListing_CreatedAtSurvivesMetadataChange()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path=Path.Combine(root,"created.txt");await File.WriteAllTextAsync(path,"x");using var fileSystem=new LinuxRootedFileSystem(root);var before=Assert.Single((await fileSystem.ListAsync("",200,null)).Entries).CreatedAt;await Task.Delay(30);var mode=File.GetUnixFileMode(path);File.SetUnixFileMode(path,mode^UnixFileMode.OtherRead);var after=Assert.Single((await fileSystem.ListAsync("",200,null)).Entries).CreatedAt;Assert.Equal(before,after);
    }

    [Fact]
    public void LinuxImplementation_ProcFdOnlyForOwnUnnamedPublication()
    {
        var code = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../webassist/src/WebAssistant/FileSystem/LinuxRootedFileSystem.cs")));
        // Сохраняем запрет для listing и всех пользовательских путей.
        // Единственное исключение — ссылка на собственный живой fd.
        const string allowed = "$\"/proc/self/fd/{GetFd(handle)}\"";
        Assert.Contains(allowed, code, StringComparison.Ordinal);
        Assert.DoesNotContain("/proc/self/fd", code.Replace(allowed, "", StringComparison.Ordinal),
            StringComparison.Ordinal);
        Assert.Equal(3, code.Split("OwnPublicationFdPath(", StringSplitOptions.None).Length - 1);
        Assert.Contains("Open(OwnPublicationFdPath(writer), O_PATH | O_CLOEXEC)", code);
        Assert.Contains("LinkAt(AT_FDCWD, OwnPublicationFdPath(inode)", code);
        Assert.Contains("RESOLVE_NO_MAGICLINKS |", code);
    }

    [Fact]
    public async Task LinuxRootedFileSystem_SymlinkParentAndFinalObjectAreRejected()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        await File.WriteAllTextAsync(Path.Combine(outside, "sentinel.txt"), "OUTSIDE");
        Directory.CreateSymbolicLink(Path.Combine(root, "escape"), outside);
        File.CreateSymbolicLink(
            Path.Combine(root, "file-link.txt"),
            Path.Combine(outside, "sentinel.txt"));

        using var fileSystem = new LinuxRootedFileSystem(root);

        var parentError = await Assert.ThrowsAsync<FileSystemOperationException>(async () =>
            await fileSystem.OpenReadAsync("escape/sentinel.txt"));
        Assert.Equal(FileSystemErrorCodes.UnsafeLink, parentError.Code);

        var finalError = await Assert.ThrowsAsync<FileSystemOperationException>(async () =>
            await fileSystem.OpenReadAsync("file-link.txt"));
        Assert.Equal(FileSystemErrorCodes.UnsafeLink, finalError.Code);

        Assert.Equal("OUTSIDE", await File.ReadAllTextAsync(Path.Combine(outside, "sentinel.txt")));
    }

    [Fact]
    public async Task LinuxRootedFileSystem_HardLinkedFileIsRejectedForReadAndDelete()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var outsideFile = Path.Combine(outside, "shared.bin");
        var insideAlias = Path.Combine(root, "alias.bin");
        await File.WriteAllTextAsync(outsideFile, "SHARED");
        Assert.Equal(0, Link(outsideFile, insideAlias));

        using var fileSystem = new LinuxRootedFileSystem(root);

        var readError = await Assert.ThrowsAsync<FileSystemOperationException>(async () =>
            await fileSystem.OpenReadAsync("alias.bin"));
        Assert.Equal(FileSystemErrorCodes.HardlinkRejected, readError.Code);

        var deleteError = await Assert.ThrowsAsync<FileSystemOperationException>(async () =>
            await fileSystem.DeleteFileAsync("alias.bin"));
        Assert.Equal(FileSystemErrorCodes.HardlinkRejected, deleteError.Code);
        Assert.Equal("SHARED", await File.ReadAllTextAsync(outsideFile));
    }

    [Fact]
    public async Task LinuxRootedFileSystem_ConcurrentParentReplacementNeverReadsOutsideSentinel()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var outsideSentinel = Path.Combine(outside, "sentinel.txt");
        await File.WriteAllTextAsync(outsideSentinel, "OUTSIDE-SENTINEL");
        var slot = Path.Combine(root, "slot");
        Directory.CreateDirectory(slot);

        using var fileSystem = new LinuxRootedFileSystem(root);
        using var cancellation = new CancellationTokenSource();
        var attacker = Task.Run(() => ReplaceParentRepeatedly(slot, cancellation.Token));

        try
        {
            for (var iteration = 0; iteration < 300; iteration++)
            {
                try
                {
                    await using var stream = await fileSystem.OpenReadAsync("slot/sentinel.txt");
                    using var reader = new StreamReader(stream);
                    var content = await reader.ReadToEndAsync();
                    Assert.NotEqual("OUTSIDE-SENTINEL", content);
                }
                catch (FileSystemOperationException error)
                {
                    Assert.Contains(
                        error.Code,
                        new[]
                        {
                            FileSystemErrorCodes.NotFound,
                            FileSystemErrorCodes.UnsafeLink,
                            FileSystemErrorCodes.FileSystemUnavailable
                        });
                }
            }
        }
        finally
        {
            cancellation.Cancel();
            await attacker;
        }

        Assert.Equal("OUTSIDE-SENTINEL", await File.ReadAllTextAsync(outsideSentinel));
    }

    private static void ReplaceParentRepeatedly(
        string slot,
        CancellationToken cancellationToken)
    {
        var outside = Directory.GetParent(slot)!.Parent!.FullName;
        outside = Path.Combine(outside, "outside");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                DeleteSlot(slot);
                Directory.CreateSymbolicLink(slot, outside);
                DeleteSlot(slot);
                Directory.CreateDirectory(slot);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void DeleteSlot(string slot)
    {
        if (!Directory.Exists(slot) && !File.Exists(slot))
        {
            return;
        }

        var info = new DirectoryInfo(slot);
        if (!string.IsNullOrEmpty(info.LinkTarget))
        {
            Directory.Delete(slot);
            return;
        }

        Directory.Delete(slot, recursive: true);
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo(string path, uint mode);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenFifo(string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int CloseFifo(int fd);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existingPath, string newPath);

    public void Dispose()
    {
        try
        {
            Directory.Delete(testRoot, recursive: true);
        }
        catch
        {
        }
    }
}
