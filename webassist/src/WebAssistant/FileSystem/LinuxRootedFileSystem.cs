using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WebAssistant.FileSystem;

internal sealed class LinuxRootedFileSystem : IRootedFileSystem, IDisposable
{
    private const int O_RDONLY = 0;
    private const int O_WRONLY = 1;
    private const int O_NONBLOCK = 0x800;
    private const int O_DIRECTORY = 0x10000;
    private const int O_NOFOLLOW = 0x20000;
    private const int O_CLOEXEC = 0x80000;
    private const int O_PATH = 0x200000;
    private const int O_TMPFILE = 0x400000 | O_DIRECTORY;
    private const int CLONE_FS = 0x200;
    private const int AT_FDCWD = -100;
    private const int AT_SYMLINK_FOLLOW = 0x400;

    private const ulong RESOLVE_NO_MAGICLINKS = 0x02;
    private const ulong RESOLVE_NO_SYMLINKS = 0x04;
    private const ulong RESOLVE_BENEATH = 0x08;
    private const ulong SecureResolveFlags =
        RESOLVE_NO_MAGICLINKS |
        RESOLVE_NO_SYMLINKS |
        RESOLVE_BENEATH;

    private const int AT_SYMLINK_NOFOLLOW = 0x100;
    private const int AT_REMOVEDIR = 0x200;
    private const int AT_EMPTY_PATH = 0x1000;
    private const uint STATX_TYPE = 0x001;
    private const uint STATX_MODE = 0x002;
    private const uint STATX_UID = 0x008;
    private const uint STATX_GID = 0x010;
    private const uint STATX_INO = 0x100;
    private const uint PublicationStatMask = STATX_MODE | STATX_UID | STATX_GID | STATX_INO;
    private const uint STATX_NLINK = 0x004;
    private const uint STATX_MTIME = 0x040;
    private const uint STATX_CTIME = 0x080;
    private const uint STATX_SIZE = 0x200;
    private const uint STATX_BTIME = 0x800;
    private const uint RequiredStatXMask =
        STATX_TYPE | STATX_NLINK | STATX_MTIME | STATX_CTIME | STATX_SIZE;
    private const uint RENAME_NOREPLACE = 1;

    private const int F_SETOWN = 8;
    private const int F_SETSIG = 10;
    private const int F_SETLEASE = 1024;
    private const int F_GETLEASE = 1025;
    private const int F_RDLCK = 0;
    private const int F_UNLCK = 2;
    private const int SIGURG = 23;

    private const uint S_IFMT = 0xF000;
    private const uint S_IFDIR = 0x4000;
    private const uint S_IFREG = 0x8000;
    private const uint S_IFLNK = 0xA000;

    private const int EPERM = 1;
    private const int ENOENT = 2;
    private const int ENXIO = 6;
    private const int EACCES = 13;
    private const int EBUSY = 16;
    private const int EEXIST = 17;
    private const int EXDEV = 18;
    private const int ENODEV = 19;
    private const int ENOTDIR = 20;
    private const int EISDIR = 21;
    private const int EINVAL = 22;
    private const int ETXTBSY = 26;
    private const int ENOSYS = 38;
    private const int ENOTEMPTY = 39;
    private const int ELOOP = 40;
    private const uint ExchangeFileMode = 0x1B4; // 0664
    private const uint ExchangeDirectoryMode = 0x1FF; // 0777
    private const uint SetGid = 0x400;
    private static readonly SemaphoreSlim CreationThreads = new(Environment.ProcessorCount);

    private const long SYS_openat2 = 437;
    private const string InternalPrefix = ".webassistant-";
    private const int StreamBufferSize = 64 * 1024;
    private static readonly int DirentNameOffset = checked((int)Marshal.OffsetOf<LinuxDirent>(nameof(LinuxDirent.Name)));

    private readonly SafeFileHandle rootHandle;
    private bool disposed;

    internal LinuxRootedFileSystem(string rootDirectory)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException(
                "LinuxRootedFileSystem поддерживается только на Linux.");
        }

        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException(
                "RootDirectory не задан.",
                nameof(rootDirectory));
        }

        var fullRoot = Path.GetFullPath(rootDirectory.Trim());
        var descriptor = Open(
            fullRoot,
            O_RDONLY | O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW);
        if (descriptor < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw CreateRootOpenException(errno);
        }

        rootHandle = Own(descriptor);
        try
        {
            CleanupOrphanedStagingFiles();
        }
        catch
        {
            rootHandle.Dispose();
            throw;
        }
    }

    public ValueTask<RootedFileSystemPage> ListAsync(
        string relativePath,
        int limit,
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = FileSystemPathPolicy.Parse(relativePath, allowRoot: true);
        using var directory = OpenDirectory(parsed);
        var page = FileSystemListingPolicy.CreatePage(
            parsed.Value,
            EnumerateEntries(GetFd(directory), cancellationToken),
            limit,
            cursor);
        return ValueTask.FromResult(page);
    }

    public async ValueTask CreateDirectoryAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = FileSystemPathPolicy.Parse(relativePath, allowRoot: false);
        await CreateWithPrivateMask(() =>
        {
            using var parent = OpenParent(parsed, out var name);
            cancellationToken.ThrowIfCancellationRequested();
            // Ядро создаёт каталог с конечными правами и нативным наследованием.
            if (MkdirAt(GetFd(parent), name, ExchangeDirectoryMode) != 0)
            {
                throw MapMutationError(Marshal.GetLastPInvokeError(), "Не удалось создать каталог.");
            }

            return true;
        }, cancellationToken);
    }

    // Не меняем umask процесса и не оставляем отдельный fs_struct потоку пула.
    // На выделенном потоке выполняется только короткая нативная операция.
    private static async Task<T> CreateWithPrivateMask<T>(Func<T> create, CancellationToken cancellationToken)
    {
        await CreationThreads.WaitAsync(cancellationToken);
        try
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Unshare(CLONE_FS) != 0)
                    {
                        throw new FileSystemOperationException(
                            FileSystemErrorCodes.FileSystemUnavailable,
                            $"Не удалось изолировать umask, errno={Marshal.GetLastPInvokeError()}.");
                    }

                    // При завершении задачи пул может создать поток и унаследовать текущую маску.
                    T result;
                    var previousMask = Umask(0);
                    try
                    {
                        result = create();
                    }
                    finally
                    {
                        _ = Umask(previousMask);
                    }

                    done.SetResult(result);
                }
                catch (Exception error)
                {
                    done.SetException(error);
                }
            }) { IsBackground = true };
            worker.UnsafeStart();
            return await done.Task;
        }
        finally
        {
            CreationThreads.Release();
        }
    }

    public ValueTask<Stream> OpenReadAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = FileSystemPathPolicy.Parse(relativePath, allowRoot: false);
        FileSystemPathPolicy.EnsureFileTypeAllowed(parsed.Segments[^1]);

        var descriptor = OpenAt2(
            GetFd(rootHandle),
            parsed.Value,
            O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW,
            SecureResolveFlags);

        if (descriptor < 0)
        {
            throw MapOpenError(
                Marshal.GetLastPInvokeError(),
                "Не удалось открыть файл.");
        }

        var handle = Own(descriptor);
        try
        {
            var stat = ReadStat(handle);
            EnsureRegularFile(stat);
            EnsureSingleLink(stat);

            Stream stream = new FileStream(
                handle,
                FileAccess.Read,
                bufferSize: StreamBufferSize,
                isAsync: false);
            handle = null!;
            return ValueTask.FromResult(stream);
        }
        finally
        {
            handle?.Dispose();
        }
    }

    public ValueTask<Stream> OpenStableReadAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = FileSystemPathPolicy.Parse(relativePath, allowRoot: false);
        FileSystemPathPolicy.EnsureFileTypeAllowed(parsed.Segments[^1]);

        var descriptor = OpenAt2(
            GetFd(rootHandle),
            parsed.Value,
            O_RDONLY | O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW,
            SecureResolveFlags);

        if (descriptor < 0)
        {
            throw MapOpenError(
                Marshal.GetLastPInvokeError(),
                "Не удалось открыть файл для стабильного чтения.");
        }

        var handle = Own(descriptor);
        try
        {
            var stat = ReadStat(handle);
            EnsureRegularFile(stat);
            EnsureSingleLink(stat);
            ConfigureStableReadLease(descriptor);

            var fileStream = new FileStream(
                handle,
                FileAccess.Read,
                bufferSize: StreamBufferSize,
                isAsync: false);
            handle = null!;
            return ValueTask.FromResult<Stream>(
                new LinuxStableReadStream(fileStream, descriptor));
        }
        finally
        {
            handle?.Dispose();
        }
    }

    public async ValueTask PublishNewFileAsync(
        string relativePath,
        Stream source,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        var destination = FileSystemPathPolicy.Parse(relativePath, allowRoot: false);
        FileSystemPathPolicy.EnsureFileTypeAllowed(destination.Segments[^1]);

        using var destinationParent = OpenParent(destination, out var destinationName);
        var parentIdentity = ReadStat(destinationParent);
        EnsurePublicationMetadata(parentIdentity);

        using var writer = await CreateWithPrivateMask(() =>
        {
            // Безымянный inode в конечном родителе: никаких промежуточных имён,
            // ACL и группа наследуются самим ядром.
            var descriptor = OpenAt2(GetFd(destinationParent), ".",
                O_WRONLY | O_TMPFILE | O_CLOEXEC, SecureResolveFlags, ExchangeFileMode);
            if (descriptor < 0)
            {
                throw MapMutationError(Marshal.GetLastPInvokeError(),
                    "Не удалось создать безымянный файл (O_TMPFILE).");
            }

            return Own(descriptor);
        }, cancellationToken);

        var metadata = ReadStat(writer);
        EnsurePublicationMetadata(metadata);
        EnsureRegularFile(metadata);
        if (metadata.StNlink != 0 || metadata.StUid != GetEffectiveUid() ||
            ((uint)metadata.StMode & 0xFFF & ~ExchangeFileMode) != 0 ||
            ((parentIdentity.StMode & SetGid) != 0 && metadata.StGid != parentIdentity.StGid))
        {
            throw new FileSystemOperationException(FileSystemErrorCodes.FileSystemUnavailable,
                "Файловая система не обеспечила безопасную нативную политику нового файла.");
        }

        // O_PATH сохраняет inode живым после закрытия дескриптора записи,
        // но не позволяет читать или писать данные через этот дескриптор.
        var reference = Open(OwnPublicationFdPath(writer), O_PATH | O_CLOEXEC);
        if (reference < 0)
        {
            throw MapMutationError(Marshal.GetLastPInvokeError(),
                "Не удалось удержать безымянный inode через procfs.");
        }

        using var inode = Own(reference);
        var referenceIdentity = ReadStat(inode);
        EnsurePublicationMetadata(referenceIdentity);
        if (!SameObject(metadata, referenceIdentity) || referenceIdentity.StNlink != 0)
        {
            throw UnsafeLink("Дескриптор публикации не соответствует созданному безымянному файлу.");
        }

        using (var stagingStream = new FileStream(
            writer, FileAccess.Write, bufferSize: StreamBufferSize, isAsync: false))
        {
            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, StreamBufferSize), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    stagingStream.Write(buffer, 0, read);
                }

                stagingStream.Flush();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // Закрытие writer предшествует публикации даже при изменении
        // внутренней реализации FileStream.
        writer.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        using var currentParent = OpenParent(destination, out _);
        var currentIdentity = ReadStat(currentParent);
        EnsurePublicationMetadata(currentIdentity);
        if (!SameObject(parentIdentity, currentIdentity))
        {
            throw UnsafeLink("Родительский каталог заменён во время загрузки.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (LinkAt(AT_FDCWD, OwnPublicationFdPath(inode), GetFd(currentParent),
                destinationName, AT_SYMLINK_FOLLOW) != 0)
        {
            throw MapMutationError(Marshal.GetLastPInvokeError(), "Не удалось атомарно опубликовать файл.");
        }
    }

    // Единственное исключение для procfs: только собственный живой fd
    // безымянного inode, никогда пользовательский путь или перечисление.
    private static string OwnPublicationFdPath(SafeFileHandle handle) =>
        $"/proc/self/fd/{GetFd(handle)}";

    public ValueTask MoveNoReplaceAsync(
        string sourceRelativePath,
        string destinationRelativePath,
        RootedEntryKind expectedKind,
        CancellationToken cancellationToken = default) =>
        MoveNoReplaceToAsync(
            sourceRelativePath,
            this,
            destinationRelativePath,
            expectedKind,
            cancellationToken);

    public ValueTask MoveNoReplaceToAsync(
        string sourceRelativePath,
        IRootedFileSystem destinationFileSystem,
        string destinationRelativePath,
        RootedEntryKind expectedKind,
        CancellationToken cancellationToken = default) =>
        MoveToAsync(
            sourceRelativePath,
            destinationFileSystem,
            destinationRelativePath,
            expectedKind,
            replaceExisting: false,
            cancellationToken);

    public ValueTask MoveReplaceToAsync(
        string sourceRelativePath,
        IRootedFileSystem destinationFileSystem,
        string destinationRelativePath,
        RootedEntryKind expectedKind,
        CancellationToken cancellationToken = default) =>
        MoveToAsync(
            sourceRelativePath,
            destinationFileSystem,
            destinationRelativePath,
            expectedKind,
            replaceExisting: true,
            cancellationToken);

    private ValueTask MoveToAsync(
        string sourceRelativePath,
        IRootedFileSystem destinationFileSystem,
        string destinationRelativePath,
        RootedEntryKind expectedKind,
        bool replaceExisting,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (destinationFileSystem is not LinuxRootedFileSystem destination)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.AtomicMoveUnavailable,
                "Atomic move между разными native filesystem implementations недоступен.");
        }

        if (replaceExisting && expectedKind != RootedEntryKind.File)
        {
            throw InvalidPath("Atomic replace разрешён только для обычных файлов.");
        }

        destination.ThrowIfDisposed();
        var source = FileSystemPathPolicy.Parse(
            sourceRelativePath,
            allowRoot: false);
        var destinationPath = FileSystemPathPolicy.Parse(
            destinationRelativePath,
            allowRoot: false);

        using var sourceParent = OpenParent(source, out var sourceName);
        using var destinationParent = destination.OpenParent(
            destinationPath,
            out var destinationName);

        var sourceStat = ReadEntryStat(GetFd(sourceParent), sourceName);
        var sourceKind = sourceStat.StMode & S_IFMT;
        if (sourceKind == S_IFLNK)
        {
            throw UnsafeLink("Перемещение ссылок через API запрещено.");
        }

        if (expectedKind == RootedEntryKind.File)
        {
            if (sourceKind != S_IFREG)
            {
                throw InvalidPath(
                    "Тип исходного объекта изменился до atomic move: ожидался файл.");
            }

            FileSystemPathPolicy.EnsureFileTypeAllowed(sourceName);
            FileSystemPathPolicy.EnsureFileTypeAllowed(destinationName);
            EnsureSingleLink(sourceStat);
            if (replaceExisting)
            {
                EnsureReplaceableDestinationFile(
                    GetFd(destinationParent),
                    destinationName);
            }
        }
        else if (expectedKind == RootedEntryKind.Directory)
        {
            if (sourceKind != S_IFDIR)
            {
                throw InvalidPath(
                    "Тип исходного объекта изменился до atomic move: ожидался каталог.");
            }
        }
        else
        {
            throw InvalidPath("Atomic move поддерживает только файл или каталог.");
        }

        if (RenameAt2(
                GetFd(sourceParent),
                sourceName,
                GetFd(destinationParent),
                destinationName,
                replaceExisting ? 0u : RENAME_NOREPLACE) != 0)
        {
            throw MapRenameError(
                Marshal.GetLastPInvokeError(),
                "Не удалось переместить объект.");
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteFileAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = FileSystemPathPolicy.Parse(relativePath, allowRoot: false);
        using var parent = OpenParent(parsed, out var name);
        var stat = ReadEntryStat(GetFd(parent), name);
        var kind = stat.StMode & S_IFMT;

        if (kind == S_IFLNK)
        {
            throw UnsafeLink("Удаление ссылок через API запрещено.");
        }

        if (kind != S_IFREG)
        {
            throw InvalidPath("Операция удаления файла применима только к обычному файлу.");
        }

        EnsureSingleLink(stat);

        if (UnlinkAt(GetFd(parent), name, 0) != 0)
        {
            throw MapMutationError(
                Marshal.GetLastPInvokeError(),
                "Не удалось удалить файл.");
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteEmptyDirectoryAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = FileSystemPathPolicy.Parse(relativePath, allowRoot: false);
        using var parent = OpenParent(parsed, out var name);
        var stat = ReadEntryStat(GetFd(parent), name);
        var kind = stat.StMode & S_IFMT;

        if (kind == S_IFLNK)
        {
            throw UnsafeLink("Удаление ссылок через API запрещено.");
        }

        if (kind != S_IFDIR)
        {
            throw InvalidPath("Операция удаления каталога применима только к каталогу.");
        }

        if (UnlinkAt(GetFd(parent), name, AT_REMOVEDIR) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == ENOTEMPTY)
            {
                throw new FileSystemOperationException(
                    FileSystemErrorCodes.DirectoryNotEmpty,
                    "Каталог не пуст.");
            }

            throw MapMutationError(
                errno,
                "Не удалось удалить каталог.");
        }

        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        rootHandle.Dispose();
    }

    private static void EnsurePublicationMetadata(LinuxStatX stat)
    {
        if ((stat.Mask & PublicationStatMask) != PublicationStatMask)
        {
            throw new FileSystemOperationException(FileSystemErrorCodes.FileSystemUnavailable,
                "Ядро не предоставило метаданные безопасной публикации.");
        }
    }

    private static bool SameObject(LinuxStatX left, LinuxStatX right) =>
        left.StInode == right.StInode && left.DevMajor == right.DevMajor &&
        left.DevMinor == right.DevMinor;

    // Только совместимость с прежним форматом. Новые загрузки не создают
    // этот каталог и не требуют очистки после завершения процесса.
    private void CleanupOrphanedStagingFiles()
    {
        var descriptor = OpenAt2(GetFd(rootHandle), FileSystemInternalNames.StagingDirectory,
            O_RDONLY | O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW, SecureResolveFlags);
        if (descriptor < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == ENOENT) return;
            throw MapOpenError(errno, "Не удалось открыть прежний staging-каталог.");
        }

        using var staging = Own(descriptor);
        var stagingFd = GetFd(staging);
        try
        {
            foreach (var name in EnumerateNames(stagingFd))
            {
                if (!FileSystemInternalNames.IsOwnedStagingFileName(name) ||
                    ReadMetadataAt(stagingFd, name, out var stat, AT_SYMLINK_NOFOLLOW) != 0 ||
                    (stat.StMode & S_IFMT) != S_IFREG ||
                    stat.StNlink != 1)
                {
                    continue;
                }

                _ = UnlinkAt(stagingFd, name, 0);
            }
        }
        catch (FileSystemOperationException)
        {
        }
    }

    private SafeFileHandle OpenDirectory(RootedRelativePath path)
    {
        if (path.Segments.Count == 0)
        {
            return DuplicateRoot();
        }

        var descriptor = OpenAt2(
            GetFd(rootHandle),
            path.Value,
            O_RDONLY | O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW,
            SecureResolveFlags);

        if (descriptor < 0)
        {
            throw MapOpenError(
                Marshal.GetLastPInvokeError(),
                "Не удалось открыть каталог.");
        }

        return Own(descriptor);
    }

    private SafeFileHandle OpenParent(
        RootedRelativePath path,
        out string name)
    {
        name = path.Segments[^1];
        if (path.Segments.Count == 1)
        {
            return DuplicateRoot();
        }

        var parentPath = string.Join('/', path.Segments.Take(path.Segments.Count - 1));
        var descriptor = OpenAt2(
            GetFd(rootHandle),
            parentPath,
            O_RDONLY | O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW,
            SecureResolveFlags);

        if (descriptor < 0)
        {
            throw MapOpenError(
                Marshal.GetLastPInvokeError(),
                "Не удалось открыть родительский каталог.");
        }

        return Own(descriptor);
    }

    private SafeFileHandle DuplicateRoot()
    {
        var descriptor = Dup(GetFd(rootHandle));
        if (descriptor < 0)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                "Не удалось получить дескриптор RootDirectory.");
        }

        return Own(descriptor);
    }

    private static int OpenAt2(
        int directoryFd,
        string relativePath,
        int flags,
        ulong resolve,
        ulong mode = 0)
    {
        var how = new OpenHow
        {
            Flags = unchecked((ulong)flags),
            Mode = mode,
            Resolve = resolve
        };

        var result = SyscallOpenAt2(
            SYS_openat2,
            directoryFd,
            relativePath,
            ref how,
            (nuint)Marshal.SizeOf<OpenHow>());

        return result < 0
            ? -1
            : checked((int)result);
    }

    private static IEnumerable<string> EnumerateNames(int directoryFd)
    {
        var descriptor = OpenAt2(directoryFd, ".", O_RDONLY | O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW, SecureResolveFlags);
        if (descriptor < 0)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                "Не удалось открыть независимый дескриптор каталога.");
        }

        using var ownedDescriptor = Own(descriptor);
        var directory = FdOpenDir(descriptor);
        if (directory == IntPtr.Zero)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                $"Не удалось открыть поток каталога (errno={Marshal.GetLastPInvokeError()}).");
        }

        ownedDescriptor.SetHandleAsInvalid();
        try
        {
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                var entry = ReadDir(directory);
                if (entry == IntPtr.Zero)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno != 0)
                    {
                        throw new FileSystemOperationException(
                            FileSystemErrorCodes.FileSystemUnavailable,
                            $"Не удалось перечислить каталог (errno={errno}).");
                    }

                    yield break;
                }

                var name = Marshal.PtrToStringUTF8(IntPtr.Add(entry, DirentNameOffset));
                if (!string.IsNullOrEmpty(name) && name != "." && name != "..")
                {
                    yield return name;
                }
            }
        }
        finally
        {
            _ = CloseDir(directory);
        }
    }

    private static IEnumerable<RootedFileSystemEntry> EnumerateEntries(
        int directoryFd,
        CancellationToken cancellationToken)
    {
        foreach (var name in EnumerateNames(directoryFd))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (name.StartsWith(
                    InternalPrefix,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TryReadEntry(directoryFd, name, out var entry))
            {
                yield return entry;
            }
        }
    }

    private static bool TryReadEntry(
        int directoryFd,
        string name,
        out RootedFileSystemEntry entry)
    {
        if (ReadMetadataAt(
                directoryFd,
                name,
                out var stat,
                AT_SYMLINK_NOFOLLOW) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is ENOENT or ENOTDIR)
            {
                entry = null!;
                return false;
            }

            throw MapOpenError(errno, "Не удалось прочитать метаданные объекта.");
        }

        var type = stat.StMode & S_IFMT;
        RootedEntryKind kind;
        long? size;
        string? restriction;

        if (type == S_IFLNK)
        {
            kind = RootedEntryKind.Link;
            size = null;
            restriction = FileSystemErrorCodes.UnsafeLink;
        }
        else if (type == S_IFDIR)
        {
            kind = RootedEntryKind.Directory;
            size = null;
            restriction = null;
        }
        else if (type == S_IFREG)
        {
            kind = RootedEntryKind.File;
            size = stat.StSize;
            restriction = stat.StNlink > 1
                ? FileSystemErrorCodes.HardlinkRejected
                : FileSystemPathPolicy.GetRestrictionCode(name);
        }
        else
        {
            kind = RootedEntryKind.Link;
            size = null;
            restriction = FileSystemErrorCodes.UnsafeLink;
        }

        entry = new RootedFileSystemEntry(
            name,
            kind,
            size,
            CreationTimestamp(stat),
            ToTimestamp(stat.StMtim),
            restriction);
        return true;
    }

    private static DateTimeOffset CreationTimestamp(LinuxStatX fallback)
    {
        if ((fallback.Mask & STATX_BTIME) != 0)
        {
            return ToTimestamp(fallback.Birth);
        }

        var change = fallback.StCtim;
        var modified = fallback.StMtim;
        var older = change.Seconds < modified.Seconds ||
            (change.Seconds == modified.Seconds && change.Nanoseconds <= modified.Nanoseconds)
            ? change
            : modified;
        return ToTimestamp(older);
    }

    private static void EnsureReplaceableDestinationFile(
        int destinationDirectoryFd,
        string destinationName)
    {
        if (ReadMetadataAt(
                destinationDirectoryFd,
                destinationName,
                out var stat,
                AT_SYMLINK_NOFOLLOW) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is ENOENT or ENOTDIR)
            {
                return;
            }

            throw MapOpenError(
                errno,
                "Не удалось проверить существующий целевой файл для atomic replace.");
        }

        var kind = stat.StMode & S_IFMT;
        if (kind == S_IFLNK)
        {
            throw UnsafeLink("Atomic replace поверх ссылки запрещён.");
        }

        if (kind != S_IFREG)
        {
            throw InvalidPath("Atomic replace разрешён только поверх обычного файла.");
        }

        EnsureSingleLink(stat);
    }

    private static LinuxStatX ReadEntryStat(int directoryFd, string name)
    {
        if (ReadMetadataAt(
                directoryFd,
                name,
                out var stat,
                AT_SYMLINK_NOFOLLOW) != 0)
        {
            throw MapOpenError(
                Marshal.GetLastPInvokeError(),
                "Не удалось прочитать метаданные объекта.");
        }

        return stat;
    }

    private static LinuxStatX ReadStat(SafeFileHandle handle)
    {
        if (ReadMetadataAt(GetFd(handle), "", out var stat, AT_EMPTY_PATH | AT_SYMLINK_NOFOLLOW) != 0)
        {
            throw MapOpenError(
                Marshal.GetLastPInvokeError(),
                "Не удалось проверить открытый объект.");
        }

        return stat;
    }

    private static void EnsureRegularFile(LinuxStatX stat)
    {
        if ((stat.StMode & S_IFMT) != S_IFREG)
        {
            throw InvalidPath("Операция применима только к обычному файлу.");
        }
    }

    private static void EnsureSingleLink(LinuxStatX stat)
    {
        if (stat.StNlink > 1)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.HardlinkRejected,
                "Операция над файлом с несколькими hard-link alias запрещена.");
        }
    }

    private static DateTimeOffset ToTimestamp(LinuxStatXTimestamp value)
    {
        try
        {
            return DateTimeOffset
                .FromUnixTimeSeconds(value.Seconds)
                .AddTicks(value.Nanoseconds / 100);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UnixEpoch;
        }
    }

    private static FileSystemOperationException CreateRootOpenException(int errno)
    {
        if (errno == ELOOP)
        {
            return UnsafeLink("RootDirectory не может быть символической ссылкой.");
        }

        return new FileSystemOperationException(
            FileSystemErrorCodes.FileSystemUnavailable,
            $"RootDirectory недоступен (errno={errno}).");
    }

    private static void ConfigureStableReadLease(int descriptor)
    {
        if (Fcntl(descriptor, F_SETOWN, GetPid()) == -1 ||
            Fcntl(descriptor, F_SETSIG, SIGURG) == -1 ||
            Fcntl(descriptor, F_SETLEASE, F_RDLCK) == -1)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.Locked,
                "Не удалось установить kernel-enforced stable-read lease.");
        }
    }

    private static void EnsureStableReadLease(int descriptor)
    {
        var lease = Fcntl(descriptor, F_GETLEASE, 0);
        if (lease != F_RDLCK)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.Locked,
                "Stable-read lease был снят или сломан во время чтения.");
        }
    }

    private sealed class LinuxStableReadStream : Stream
    {
        private readonly FileStream inner;
        private readonly int descriptor;
        private bool disposed;

        internal LinuxStableReadStream(FileStream inner, int descriptor)
        {
            this.inner = inner;
            this.descriptor = descriptor;
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            EnsureLease();
            var read = inner.Read(buffer, offset, count);
            EnsureLease();
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            EnsureLease();
            var read = inner.Read(buffer);
            EnsureLease();
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            EnsureLease();
            var read = await inner.ReadAsync(buffer, cancellationToken);
            EnsureLease();
            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            EnsureLease();
            var read = await inner.ReadAsync(buffer, offset, count, cancellationToken);
            EnsureLease();
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            inner.Seek(offset, origin);

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!disposed)
            {
                disposed = true;
                _ = Fcntl(descriptor, F_SETLEASE, F_UNLCK);
                if (disposing)
                {
                    inner.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!disposed)
            {
                disposed = true;
                _ = Fcntl(descriptor, F_SETLEASE, F_UNLCK);
                await inner.DisposeAsync();
            }

            GC.SuppressFinalize(this);
        }

        private void EnsureLease()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            EnsureStableReadLease(descriptor);
        }
    }

    private static FileSystemOperationException MapOpenError(
        int errno,
        string message)
    {
        return errno switch
        {
            ENOENT or ENOTDIR => new FileSystemOperationException(
                FileSystemErrorCodes.NotFound,
                message),
            ENXIO or ENODEV => new FileSystemOperationException(
                FileSystemErrorCodes.InvalidPath,
                "Невозможно читать специальный файловый объект."),
            ELOOP or EXDEV => UnsafeLink(message),
            EACCES or EPERM or EBUSY or ETXTBSY => new FileSystemOperationException(
                FileSystemErrorCodes.Locked,
                message),
            ENOSYS or EINVAL => new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                "Ядро Linux не предоставляет требуемую безопасную openat2 semantics."),
            _ => new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                $"{message} errno={errno}.")
        };
    }

    private static FileSystemOperationException MapMutationError(
        int errno,
        string message)
    {
        return errno switch
        {
            EEXIST => new FileSystemOperationException(
                FileSystemErrorCodes.DestinationExists,
                message),
            ENOENT or ENOTDIR => new FileSystemOperationException(
                FileSystemErrorCodes.NotFound,
                message),
            ELOOP or EXDEV => UnsafeLink(message),
            EACCES or EPERM or EBUSY or ETXTBSY => new FileSystemOperationException(
                FileSystemErrorCodes.Locked,
                message),
            _ => new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                $"{message} errno={errno}.")
        };
    }

    private static FileSystemOperationException MapRenameError(
        int errno,
        string message)
    {
        return errno switch
        {
            EEXIST => new FileSystemOperationException(
                FileSystemErrorCodes.DestinationExists,
                message),
            ENOENT or ENOTDIR => new FileSystemOperationException(
                FileSystemErrorCodes.NotFound,
                message),
            ELOOP => UnsafeLink(message),
            EXDEV => new FileSystemOperationException(
                FileSystemErrorCodes.AtomicMoveUnavailable,
                "Native filesystem не может выполнить atomic move между этими roots."),
            EACCES or EPERM or EBUSY or ETXTBSY => new FileSystemOperationException(
                FileSystemErrorCodes.Locked,
                message),
            _ => new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                $"{message} errno={errno}.")
        };
    }

    private static FileSystemOperationException UnsafeLink(string message) =>
        new(FileSystemErrorCodes.UnsafeLink, message);

    private static FileSystemOperationException InvalidPath(string message) =>
        new(FileSystemErrorCodes.InvalidPath, message);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    private static SafeFileHandle Own(int descriptor) =>
        new((IntPtr)descriptor, ownsHandle: true);

    private static int GetFd(SafeFileHandle handle) =>
        checked((int)handle.DangerousGetHandle());

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        internal ulong Flags;
        internal ulong Mode;
        internal ulong Resolve;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxDirent
    {
        internal ulong Inode;
        internal long Offset;
        internal ushort RecordLength;
        internal byte Type;
        internal byte Name;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatX
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint StNlink;
        [FieldOffset(20)] internal uint StUid;
        [FieldOffset(24)] internal uint StGid;
        [FieldOffset(28)] internal ushort StMode;
        [FieldOffset(32)] internal ulong StInode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(80)] internal LinuxStatXTimestamp Birth;
        [FieldOffset(96)] internal LinuxStatXTimestamp StCtim;
        [FieldOffset(112)] internal LinuxStatXTimestamp StMtim;
        [FieldOffset(136)] internal uint DevMajor;
        [FieldOffset(140)] internal uint DevMinor;

        internal bool HasRequiredMetadata =>
            (Mask & RequiredStatXMask) == RequiredStatXMask &&
            Size <= long.MaxValue;

        internal long StSize => checked((long)Size);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxStatXTimestamp
    {
        internal long Seconds;
        internal uint Nanoseconds;
        internal int Reserved;
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int Open(string path, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "fcntl")]
    private static extern int Fcntl(int fd, int command, int argument);

    [DllImport("libc", EntryPoint = "getpid")]
    private static extern int GetPid();

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();

    [DllImport("libc", SetLastError = true, EntryPoint = "unshare")]
    private static extern int Unshare(int flags);

    [DllImport("libc", EntryPoint = "umask")]
    private static extern uint Umask(uint mask);

    [DllImport("libc", SetLastError = true, EntryPoint = "linkat")]
    private static extern int LinkAt(int oldDirectoryFd, string oldPath,
        int newDirectoryFd, string newPath, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "dup")]
    private static extern int Dup(int oldFd);

    [DllImport("libc", SetLastError = true, EntryPoint = "fdopendir")]
    private static extern IntPtr FdOpenDir(int fd);

    [DllImport("libc", SetLastError = true, EntryPoint = "readdir")]
    private static extern IntPtr ReadDir(IntPtr directory);

    [DllImport("libc", SetLastError = true, EntryPoint = "closedir")]
    private static extern int CloseDir(IntPtr directory);

    [DllImport("libc", SetLastError = true, EntryPoint = "mkdirat")]
    private static extern int MkdirAt(int directoryFd, string path, uint mode);

    [DllImport("libc", SetLastError = true, EntryPoint = "unlinkat")]
    private static extern int UnlinkAt(int directoryFd, string path, int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "renameat2")]
    private static extern int RenameAt2(
        int oldDirectoryFd,
        string oldPath,
        int newDirectoryFd,
        string newPath,
        uint flags);

    // statx имеет стабильный Linux UAPI и доступен в glibc 2.32 (ALT p10).
    // AT_EMPTY_PATH проверяет именно открытый fd, а не pathname.
    private static int ReadMetadataAt(int directoryFd, string path, out LinuxStatX stat, int flags)
    {
        var result = StatX(directoryFd, path, flags, RequiredStatXMask | STATX_BTIME | PublicationStatMask, out stat);
        if (result == 0 && !stat.HasRequiredMetadata)
        {
            throw new FileSystemOperationException(
                FileSystemErrorCodes.FileSystemUnavailable,
                "Ядро Linux не предоставило обязательные метаданные объекта.");
        }

        return result;
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "statx")]
    private static extern int StatX(
        int directoryFd,
        string path,
        int flags,
        uint mask,
        out LinuxStatX stat);

    [DllImport("libc", SetLastError = true, EntryPoint = "syscall")]
    private static extern long SyscallOpenAt2(
        long number,
        int directoryFd,
        string path,
        ref OpenHow how,
        nuint size);
}
