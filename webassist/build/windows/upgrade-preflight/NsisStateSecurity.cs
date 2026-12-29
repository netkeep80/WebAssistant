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
        CheckObject(parent, true, false, false, ParentMutation);
        if (!CheckObject(state, true, allowMissingDirectories, false, Mutation)) return;
        // The installer creates only these children of the state root, with
        // protected DACLs. Inherit-only ACEs on the root do not affect it.
        // Existing children are checked using their actual descriptors.
        foreach (var name in new[] { "config", "logs", "data" })
        {
            var path = Path.Combine(state, name);
            if (CheckObject(path, true, allowMissingDirectories, true, Mutation))
                CheckChildren(path);
        }
    }

    private static void CheckChildren(string directory)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var isDirectory = (File.GetAttributes(entry) & FileAttributes.Directory) != 0;
                CheckObject(entry, isDirectory, false, isDirectory, Mutation);
                if (isDirectory) CheckChildren(entry);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw Failure(directory, "read-failed", $"Win32/HResult=0x{error.HResult:X8}");
        }
    }

    private static bool CheckObject(string path, bool directory, bool missing, bool futureChildren, uint mutation)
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
                if (missing && code is 2 or 3) return false;
                throw Failure(path, "read-failed", $"Win32={code}");
            }
            if (!GetFileInformationByHandleEx(handle, 9, out var info, 8))
                throw Failure(path, "read-failed", $"Win32={Marshal.GetLastWin32Error()}");
            var attributes = (FileAttributes)info.Attributes;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) !=
                (directory ? FileAttributes.Directory : 0))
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
            CheckDescriptor(path, descriptor, futureChildren, mutation);
            return true;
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
            $"Попросите администратора проверить права и повторите установку; удалять приложение не нужно. " +
            $"state-acl code={code} {details}");
    }
}
