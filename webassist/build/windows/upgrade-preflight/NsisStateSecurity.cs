using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.AccessControl;

namespace WebAssistant.UpgradePreflight;

// Fixed private service state only. Not a general Windows effective-access evaluator.
// Reject possible untrusted mutation even if a Deny might cancel it for some tokens.
[SupportedOSPlatform("windows")]
internal static class NsisStateSecurity
{
    private const uint Mutation = 0x500D0156; // GENERIC_ALL/WRITE, WRITE_OWNER/DAC, DELETE, DELETE_CHILD, WRITE_DATA/EA/ATTRIBUTES/APPEND_DATA
    private const uint ParentMutation = 0x100D0040; // deletion of the state child, parent replacement or security changes
    private static bool Trusted(string? sid) => sid is "S-1-5-18" or "S-1-5-32-544";

    internal static void Check(string state, bool allowMissingDirectories)
    {
        var parent = Path.GetDirectoryName(state)!;
        CheckObject(parent, true, false, ParentMutation);
        if (CheckObject(state, true, allowMissingDirectories) is null) return;

        // Required layout (missing is allowed only before clean creation).
        foreach (var name in new[] { "config", "logs", "data" })
            CheckObject(Path.Combine(state, name), true, allowMissingDirectories);
        foreach (var name in new[] { "appsettings.json", "appsettings.example.json" })
            CheckObject(Path.Combine(state, "config", name), false, true);

        // A configured LogDirectory can be anywhere inside this private tree,
        // not only in the default logs directory. Check all existing objects
        // and the rights that every directory can pass to new descendants.
        CheckChildren(state);
    }

    private static void CheckChildren(string directory)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                // A trusted writer may finish an atomic rename between
                // enumeration and open. Only actual not-found is ignorable.
                if (CheckObject(entry, null, true) == true)
                    CheckChildren(entry);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw Failure(directory, "read-failed", $"Win32/HResult=0x{error.HResult:X8}");
        }
    }

    // True = directory, false = file, null = permitted missing object.
    // Infer type from the same handle used to read the security descriptor.
    private static bool? CheckObject(string path, bool? expectedDirectory, bool allowMissing, uint mutation = Mutation)
    {
        try
        {
            // Open the object itself, not the target of an NTFS junction.
            // Read attributes and DACL from the same handle. No DELETE share
            // while checking: a mutable object cannot be exchanged mid-check.
            using var handle = CreateFileW(path, 0x00020080, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var code = Marshal.GetLastWin32Error();
                if (allowMissing && code is 2 or 3) return null;
                throw Failure(path, code is 2 or 3 ? "missing" : "read-failed", $"Win32={code}");
            }
            if (!GetFileInformationByHandleEx(handle, 9, out var info, 8))
                throw Failure(path, "read-failed", $"Win32={Marshal.GetLastWin32Error()}");
            var attributes = (FileAttributes)info.Attributes;
            var directory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                (expectedDirectory is bool expected && expected != directory))
                throw Failure(path, "invalid-path", $"attributes={attributes}");

            var result = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var buffer);
            if (result != 0) throw Failure(path, "read-failed", $"Win32={result}");
            RawSecurityDescriptor descriptor;
            try
            {
                var bytes = new byte[checked((int)GetSecurityDescriptorLength(buffer))];
                Marshal.Copy(buffer, bytes, 0, bytes.Length);
                descriptor = new RawSecurityDescriptor(bytes, 0);
            }
            finally { LocalFree(buffer); }
            CheckDescriptor(path, descriptor, directory && mutation == Mutation, mutation);
            return directory;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw Failure(path, "read-failed", $"Win32/HResult=0x{error.HResult:X8}");
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw Failure(path, "unsupported-descriptor", $"type={error.GetType().Name}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        internal uint Attributes;
        internal uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out AttributeTagInfo info, uint size);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInformation,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    internal static void CheckDescriptor(string path, RawSecurityDescriptor descriptor, bool futureChildren, uint mutation = Mutation)
    {
        if (!Trusted(descriptor.Owner?.Value))
            throw Failure(path, "untrusted-owner", $"owner={descriptor.Owner?.Value ?? "unknown"}");
        if (descriptor.DiscretionaryAcl is not { } dacl)
            throw Failure(path, "null-dacl", "Отсутствует ограничивающая DACL.");
        foreach (GenericAce ace in dacl)
        {
            // Callback/object/conditional ACEs are not interpreted by this
            // conservative rule; do not silently drop them via GetAccessRules.
            if (ace is not CommonAce common || common.IsCallback ||
                common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw Failure(path, "unsupported-ace", $"type={ace.AceType} flags={ace.AceFlags}");
            if (common.AceQualifier == AceQualifier.AccessDenied) continue;
            var flags = ace.AceFlags;
            var sid = common.SecurityIdentifier.Value;
            if (IsDangerousAllow(sid, unchecked((uint)common.AccessMask), (byte)flags, futureChildren, mutation))
                throw Failure(path, "dangerous-allow",
                    $"sid={sid} mask=0x{unchecked((uint)common.AccessMask):X8} flags={flags} inherited={ace.IsInherited} protected={(descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0}");
        }
    }

    // ACE_FLAG values from WinNT.h. CREATOR OWNER is a placeholder for an
    // inherited ACE, not a principal allowed to create children. All actual
    // child owners are checked separately; creating children is already
    // restricted to SYSTEM/Administrators by the effective directory ACL.
    internal static bool IsDangerousAllow(string sid, uint mask, byte flags, bool futureChildren, uint mutation = Mutation)
    {
        const byte inheritOnly = 0x08;
        const byte inheritance = 0x03; // OI | CI
        if ((mask & mutation) == 0 || Trusted(sid)) return false;
        if ((flags & inheritOnly) == 0) return true;
        return futureChildren && (flags & inheritance) != 0 && sid != "S-1-3-0";
    }

    private static UpgradePreflightException Failure(string path, string code, string details)
    {
        var reason = code switch
        {
            "untrusted-owner" => "Не подтверждён доверенный владелец.",
            "dangerous-allow" => "Обнаружено разрешение изменения или подмены непривилегированным субъектом.",
            "read-failed" => "Не удалось прочитать права или атрибуты объекта.",
            "null-dacl" => "Нет ограничивающего списка прав.",
            "invalid-path" => "Недопустимый тип объекта или ссылка.",
            "missing" => "Отсутствует обязательный объект.",
            _ => "Неподдерживаемая структура прав."
        };
        return new($"Не подтверждена безопасность папки настроек и данных: {path}. {reason} " +
            "Права автоматически не исправляются. Сохраните данные и журнал, обратитесь к администратору. " +
            "Для старой тестовой установки после завершения восстановления: штатное удаление, сохранение старого каталога WebAssistant отдельно, чистая установка и восстановление из резервной копии (см. руководство). " +
            "Простое удаление не исправляет ACL: ProgramData сохраняется. Не удаляйте данные или незавершённую транзакцию. " +
            $"state-acl code={code} {details}");
    }
}
