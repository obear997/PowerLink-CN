using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PowerLink.Core.Native;

public sealed record JunctionInfo(string LinkPath, string TargetPath, bool IsTargetMissing);

public static class Win32Junction
{
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint FILE_SHARE_DELETE = 0x4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;

    private const int MaxReparseBufferSize = 16 * 1024; // kernel limit 16 KB
    private const string NtPathPrefix = @"\??\";

    public static void Create(string linkPath, string targetPath, bool allowMissingTarget = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        if (targetPath.StartsWith(@"\\", StringComparison.Ordinal)
            && !targetPath.StartsWith(NtPathPrefix, StringComparison.Ordinal)
            && !targetPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "目录联接不能指向 UNC 路径，请改用符号链接。",
                nameof(targetPath));
        }

        var targetFull = Path.GetFullPath(targetPath).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!allowMissingTarget && !Directory.Exists(targetFull))
        {
            throw new DirectoryNotFoundException(
                $"目录联接目标不存在：'{targetFull}'。" +
                $"请传入 allowMissingTarget=true 以创建悬空目录联接。");
        }

        var linkFull = Path.GetFullPath(linkPath).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (File.Exists(linkFull))
        {
            throw new IOException(
                $"无法创建目录联接：'{linkFull}' 已作为文件存在。");
        }

        bool createdByUs;
        if (Directory.Exists(linkFull))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(linkFull).Any())
                {
                    throw new IOException(
                        $"无法创建目录联接：'{linkFull}' 已存在且非空。");
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(
                    $"无法创建目录联接：'{linkFull}' 已存在但无法检查。", ex);
            }
            createdByUs = false;
        }
        else
        {
            Directory.CreateDirectory(linkFull);
            createdByUs = true;
        }

        try
        {
            WriteReparseData(linkFull, targetFull);
        }
        catch
        {
            // Only delete the directory if WE created it. A pre-existing
            // empty directory belongs to the caller and must be preserved
            // even when WriteReparseData fails (e.g. permission denied,
            // filesystem doesn't support reparse points).
            if (createdByUs)
            {
                try { Directory.Delete(linkFull); } catch { }
            }
            throw;
        }
    }

    public static JunctionInfo? Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(full);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        if (!attrs.HasFlag(FileAttributes.ReparsePoint)
            || !attrs.HasFlag(FileAttributes.Directory))
        {
            return null;
        }

        using var handle = OpenReparseHandle(full, forWrite: false);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException(
                $"打开路径失败：'{full}'（Win32 错误 {err}：{new Win32Exception(err).Message}）",
                err);
        }

        var buffer = new byte[MaxReparseBufferSize];
        if (!NativeMethods.DeviceIoControl(
                handle,
                FSCTL_GET_REPARSE_POINT,
                IntPtr.Zero, 0,
                buffer, (uint)buffer.Length,
                out var bytesReturned,
                IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException(
                $"FSCTL_GET_REPARSE_POINT 读取重解析点失败：'{full}'（Win32 错误 {err}：{new Win32Exception(err).Message}）",
                err);
        }

        var tag = BitConverter.ToUInt32(buffer, 0);
        if (tag != IO_REPARSE_TAG_MOUNT_POINT)
        {
            // Not a junction (could be a symlink, WSL, deduplicated file, etc.)
            return null;
        }

        // Layout after header (8 bytes = tag + dataLen + reserved):
        //  [8]  SubstituteNameOffset (USHORT)
        //  [10] SubstituteNameLength (USHORT)
        //  [12] PrintNameOffset (USHORT)
        //  [14] PrintNameLength (USHORT)
        //  [16] PathBuffer
        var subNameOffset = BitConverter.ToUInt16(buffer, 8);
        var subNameLen = BitConverter.ToUInt16(buffer, 10);

        var substitute = Encoding.Unicode.GetString(buffer, 16 + subNameOffset, subNameLen);
        var target = StripNtPrefix(substitute);

        return new JunctionInfo(full, target, !Directory.Exists(target));
    }

    public static bool IsJunction(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Read(path) is not null;
    }

    public static void Delete(string linkPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);

        var full = Path.GetFullPath(linkPath).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!IsJunction(full))
        {
            throw new IOException(
                $"不是目录联接：'{full}'。为避免误删真实目录，拒绝删除。");
        }

        // RemoveDirectoryW on a junction removes the reparse point directory
        // entry without recursing into the target — this is the documented,
        // safe way to unlink a junction.
        if (!NativeMethods.RemoveDirectoryW(Win32Hardlink.ToExtendedPath(full)))
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException(
                $"RemoveDirectoryW 移除目录联接失败：'{full}'（Win32 错误 {err}：{new Win32Exception(err).Message}）",
                err);
        }
    }

    public static void Repair(string linkPath, string newTargetPath, bool allowMissingTarget = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(newTargetPath);

        var linkFull = Path.GetFullPath(linkPath).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!IsJunction(linkFull))
        {
            throw new IOException($"无法修复：'{linkFull}' 不是目录联接。");
        }

        if (newTargetPath.StartsWith(@"\\", StringComparison.Ordinal)
            && !newTargetPath.StartsWith(NtPathPrefix, StringComparison.Ordinal)
            && !newTargetPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "目录联接不能指向 UNC 路径。",
                nameof(newTargetPath));
        }

        var newTargetFull = Path.GetFullPath(newTargetPath).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!allowMissingTarget && !Directory.Exists(newTargetFull))
        {
            throw new DirectoryNotFoundException(
                $"新的目录联接目标不存在：'{newTargetFull}'。");
        }

        // FSCTL_SET_REPARSE_POINT overwrites in place when the tag matches —
        // no need to delete first. This is atomic from the directory entry's
        // perspective: readers see either the old target or the new, never
        // a "no junction" intermediate state.
        WriteReparseData(linkFull, newTargetFull);
    }

    private static void WriteReparseData(string linkFull, string targetFull)
    {
        var substituteName = NtPathPrefix + targetFull;
        var printName = targetFull;

        var subBytes = Encoding.Unicode.GetBytes(substituteName);
        var printBytes = Encoding.Unicode.GetBytes(printName);

        // Layout after ReparseTag (4) + ReparseDataLength (2) + Reserved (2):
        //   SubstituteNameOffset (2)
        //   SubstituteNameLength (2)
        //   PrintNameOffset (2)
        //   PrintNameLength (2)
        //   PathBuffer [substitute\0 printName\0]
        var pathBufferLen = subBytes.Length + 2 + printBytes.Length + 2;
        var reparseDataLen = 8 + pathBufferLen;
        var total = 8 + reparseDataLen;

        var buffer = new byte[total];
        BitConverter.GetBytes(IO_REPARSE_TAG_MOUNT_POINT).CopyTo(buffer, 0);
        BitConverter.GetBytes((ushort)reparseDataLen).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buffer, 6); // Reserved

        BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8);                              // SubstituteNameOffset
        BitConverter.GetBytes((ushort)subBytes.Length).CopyTo(buffer, 10);               // SubstituteNameLength (excl null)
        BitConverter.GetBytes((ushort)(subBytes.Length + 2)).CopyTo(buffer, 12);         // PrintNameOffset (after sub + null)
        BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buffer, 14);             // PrintNameLength (excl null)

        subBytes.CopyTo(buffer, 16);
        // null terminator for sub at 16 + subBytes.Length
        printBytes.CopyTo(buffer, 16 + subBytes.Length + 2);
        // null terminator for print at end

        using var handle = OpenReparseHandle(linkFull, forWrite: true);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException(
                $"打开路径（写入）失败：'{linkFull}'（Win32 错误 {err}：{new Win32Exception(err).Message}）",
                err);
        }

        if (!NativeMethods.DeviceIoControl(
                handle,
                FSCTL_SET_REPARSE_POINT,
                buffer, (uint)total,
                null, 0,
                out _,
                IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException(
                $"FSCTL_SET_REPARSE_POINT 设置重解析点失败：'{linkFull}'（Win32 错误 {err}：{new Win32Exception(err).Message}）",
                err);
        }
    }

    private static SafeFileHandle OpenReparseHandle(string path, bool forWrite)
    {
        var access = forWrite ? (GENERIC_READ | GENERIC_WRITE) : GENERIC_READ;
        return NativeMethods.CreateFileW(
            Win32Hardlink.ToExtendedPath(path),
            access,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
    }

    private static string StripNtPrefix(string substituteName)
    {
        // Windows rewrites local-volume mount-point substitute names into the
        // "\??\Global\C:\..." form when the reparse point is stored, so the
        // plain "\??\" prefix alone is not enough — leaving "Global\" in place
        // would turn the target into a relative path that never resolves.
        const string globalPrefix = @"\??\Global\";
        if (substituteName.StartsWith(globalPrefix, StringComparison.OrdinalIgnoreCase))
            return substituteName[globalPrefix.Length..];

        if (substituteName.StartsWith(NtPathPrefix, StringComparison.Ordinal))
        {
            var stripped = substituteName[NtPathPrefix.Length..];

            // "\??\Volume{GUID}\..." has no drive-letter equivalent, so keep
            // the original name instead of returning a bogus relative path.
            if (stripped.StartsWith(@"Volume{", StringComparison.OrdinalIgnoreCase))
                return substituteName;

            return stripped;
        }

        return substituteName;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[]? lpInBuffer,
            uint nInBufferSize,
            byte[]? lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            byte[]? lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool RemoveDirectoryW(string lpPathName);
    }
}
