namespace PowerLink.Core.Tests.TestHelpers;

/// <summary>
/// 用于覆盖「整文件原子替换」路径的测试。这些用例依赖 <see cref="File.Replace(string, string, string?)"/>
/// （内部走 Win32 <c>ReplaceFileW</c>）。在限制 <c>ReplaceFileW</c> 的受限环境里该调用会
/// 返回 <c>ERROR_ACCESS_DENIED</c>，即使当前用户对目标文件拥有 <c>FullControl</c>，
/// 此时按环境限制跳过，而不是让用例失败或被改成静默通过。
/// </summary>
public sealed class RequiresAtomicReplaceFactAttribute : FactAttribute
{
    public RequiresAtomicReplaceFactAttribute()
    {
        if (!AtomicReplaceProbe.IsSupported)
        {
            Skip = "当前环境不允许 File.Replace（ReplaceFileW 被拦截），"
                + "请在正常 Windows 环境运行该用例。";
        }
    }
}

/// <summary>
/// 一次性探测当前环境是否支持 <see cref="File.Replace(string, string, string?)"/>。
/// 结果缓存，避免每个用例重复落盘。
/// </summary>
public static class AtomicReplaceProbe
{
    private static readonly Lazy<bool> Supported = new(Probe, isThreadSafe: true);

    public static bool IsSupported => Supported.Value;

    private static bool Probe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PowerLinkTests", "replace-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "target.txt");
            var replacement = Path.Combine(dir, "replacement.txt");
            File.WriteAllText(target, "old");
            File.WriteAllText(replacement, "new");
            File.Replace(replacement, target, destinationBackupFileName: null);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
