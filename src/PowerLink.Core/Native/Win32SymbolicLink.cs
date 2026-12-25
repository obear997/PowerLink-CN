using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PowerLink.Core.Native;

public sealed record SymbolicLinkInfo(
    string LinkPath,
    string TargetPath,
    bool IsDirectory,
    bool IsTargetMissing);

public sealed class SymbolicLinkPrivilegeException : IOException
{
    public SymbolicLinkPrivilegeException(string message) : base(message) { }
}

public static class Win32SymbolicLink
{
    public const uint SYMBOLIC_LINK_FLAG_DIRECTORY = 0x1;
    public const uint SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE = 0x2;

    private const int ErrorPrivilegeNotHeld = 1314;
    private const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;
    private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint FILE_SHARE_DELETE = 0x4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    private const int MaxReparseBufferSize = 16 * 1024; // kernel limit 16 KB
    private const int SymlinkHeaderSize = 20; // 8 字节公共头 + 12 字节 symlink 头，PathBuffer 起点
    private const uint SymlinkFlagRelative = 0x1;
    private const string NtPathPrefix = @"\??\";
    private const string NtGlobalPathPrefix = @"\??\Global\";

    public static void CreateFileLink(string linkPath, string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        var linkFull = Path.GetFullPath(linkPath);
        var targetFull = Path.GetFullPath(targetPath);

        // 文件型符号链接：只传 ALLOW_UNPRIVILEGED_CREATE（0x2），永远不传 DIRECTORY（0x1）。
        if (!NativeMethods.CreateSymbolicLinkW(
                Win32Hardlink.ToExtendedPath(linkFull),
                Win32Hardlink.ToExtendedPath(targetFull),
                SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorPrivilegeNotHeld)
            {
                throw new SymbolicLinkPrivilegeException(
                    "权限不足：创建文件符号链接需要权限。请以管理员身份运行 PowerLink-CN，或在 Windows 设置中开启「开发者模式」后重试。");
            }

            throw new IOException(
                $"CreateSymbolicLinkW 创建文件符号链接失败：'{linkPath}' -> '{targetPath}'（Win32 错误 {err}：{new Win32Exception(err).Message}）",
                err);
        }
    }

    public static SymbolicLinkInfo? Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);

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

        if (!attrs.HasFlag(FileAttributes.ReparsePoint))
            return null;

        using var handle = NativeMethods.CreateFileW(
            Win32Hardlink.ToExtendedPath(full),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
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
                out _,
                IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException(
                $"FSCTL_GET_REPARSE_POINT 读取重解析点失败：'{full}'（Win32 错误 {err}：{new Win32Exception(err).Message}）",
                err);
        }

        var tag = BitConverter.ToUInt32(buffer, 0);
        if (tag != IO_REPARSE_TAG_SYMLINK)
            return null;

        // symlink reparse 数据（8 字节公共头之后）：
        //  [8]  SubstituteNameOffset (USHORT)
        //  [10] SubstituteNameLength (USHORT)
        //  [12] PrintNameOffset (USHORT)
        //  [14] PrintNameLength (USHORT)
        //  [16] Flags (ULONG)
        //  [20] PathBuffer（各 offset 相对 PathBuffer 起点）
        var subNameOffset = BitConverter.ToUInt16(buffer, 8);
        var subNameLength = BitConverter.ToUInt16(buffer, 10);
        var printNameOffset = BitConverter.ToUInt16(buffer, 12);
        var printNameLength = BitConverter.ToUInt16(buffer, 14);
        var flags = BitConverter.ToUInt32(buffer, 16);

        if (SymlinkHeaderSize + subNameOffset + subNameLength > buffer.Length
            || SymlinkHeaderSize + printNameOffset + printNameLength > buffer.Length)
        {
            return null;
        }

        var printName = printNameLength > 0
            ? Encoding.Unicode.GetString(buffer, SymlinkHeaderSize + printNameOffset, printNameLength)
            : string.Empty;
        var substituteName = subNameLength > 0
            ? Encoding.Unicode.GetString(buffer, SymlinkHeaderSize + subNameOffset, subNameLength)
            : string.Empty;

        var target = printName.Length > 0 ? printName : StripNtPrefix(substituteName);

        if ((flags & SymlinkFlagRelative) != 0 && target.Length > 0)
        {
            var linkDir = Path.GetDirectoryName(full) ?? string.Empty;
            target = Path.GetFullPath(Path.Combine(linkDir, target));
        }

        var isDirectory = (attrs & FileAttributes.Directory) != 0;
        var isTargetMissing = isDirectory ? !Directory.Exists(target) : !File.Exists(target);

        return new SymbolicLinkInfo(full, target, isDirectory, isTargetMissing);
    }

    public static bool PathExists(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);
        try
        {
            File.GetAttributes(full);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string StripNtPrefix(string substituteName)
    {
        if (substituteName.StartsWith(NtGlobalPathPrefix, StringComparison.OrdinalIgnoreCase))
            return substituteName[NtGlobalPathPrefix.Length..];

        if (substituteName.StartsWith(NtPathPrefix, StringComparison.Ordinal))
            return substituteName[NtPathPrefix.Length..];

        return substituteName;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        // CreateSymbolicLinkW 返回 Win32 的 BOOLEAN（1 字节，typedef BYTE），不是 4 字节的 BOOL。
        // 按 UnmanagedType.Bool 读会把 FALSE（如 1314 权限不足）误读成 TRUE。
        [return: MarshalAs(UnmanagedType.U1)]
        internal static extern bool CreateSymbolicLinkW(
            string lpSymlinkFileName,
            string lpTargetFileName,
            uint dwFlags);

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
            IntPtr lpInBuffer,
            uint nInBufferSize,
            byte[]? lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);
    }
}
