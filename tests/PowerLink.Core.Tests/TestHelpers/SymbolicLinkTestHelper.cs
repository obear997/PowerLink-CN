using System.Runtime.InteropServices;
using PowerLink.Core.Native;

namespace PowerLink.Core.Tests.TestHelpers;

/// <summary>
/// 用于「创建文件符号链接」的用例：非管理员且未开启 Windows 开发者模式时，
/// CreateSymbolicLinkW 会因权限（1314）失败。此环境下按环境限制跳过，而不是误判为产品缺陷。
/// </summary>
public sealed class RequiresSymbolicLinkFactAttribute : FactAttribute
{
    public RequiresSymbolicLinkFactAttribute()
    {
        if (!SymbolicLinkProbe.IsSupported)
        {
            Skip = "当前环境无法创建文件符号链接（需管理员权限或 Windows 开发者模式），"
                + "请在具备权限的 Windows 环境运行该用例。";
        }
    }
}

/// <summary>一次性探测当前环境是否允许创建文件型符号链接，结果缓存。</summary>
public static class SymbolicLinkProbe
{
    private static readonly Lazy<bool> Supported = new(Probe, isThreadSafe: true);

    public static bool IsSupported => Supported.Value;

    private static bool Probe()
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "PowerLinkTests", "symlink-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "target.txt");
            File.WriteAllText(target, "probe");
            var link = Path.Combine(dir, "link.txt");
            Win32SymbolicLink.CreateFileLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                     or DllNotFoundException or EntryPointNotFoundException
                                     or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

/// <summary>测试辅助：创建「目录符号链接」（仅用于核验「不得把目录符号链接判成 FileLink 正常」）。</summary>
public static class SymbolicLinkTestHelper
{
    private const uint SymbolicLinkFlagDirectory = 0x1;
    private const uint SymbolicLinkFlagAllowUnprivilegedCreate = 0x2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateSymbolicLinkW(
        string lpSymlinkFileName, string lpTargetFileName, uint dwFlags);

    public static void CreateDirectorySymbolicLink(string linkPath, string targetPath)
    {
        var flags = SymbolicLinkFlagDirectory | SymbolicLinkFlagAllowUnprivilegedCreate;
        if (!CreateSymbolicLinkW(linkPath, targetPath, flags))
        {
            throw new IOException(
                $"CreateSymbolicLinkW 创建目录符号链接失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
        }
    }
}
