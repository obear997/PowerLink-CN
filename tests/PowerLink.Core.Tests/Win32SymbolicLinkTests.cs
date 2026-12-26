using PowerLink.Core.Native;
using PowerLink.Core.Tests.TestHelpers;

namespace PowerLink.Core.Tests;

[Trait("Category", "Integration")]
public class Win32SymbolicLinkTests
{
    [Fact]
    public void Constants_AllowUnprivilegedFlagIs0x2()
    {
        Assert.Equal(0x2u, Win32SymbolicLink.SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE);
        Assert.Equal(0x1u, Win32SymbolicLink.SYMBOLIC_LINK_FLAG_DIRECTORY);
    }

    [RequiresSymbolicLinkFact]
    public void CreateFileLink_MakesFileReparsePoint()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");

        Win32SymbolicLink.CreateFileLink(link, source);

        var attrs = File.GetAttributes(link);
        Assert.True(attrs.HasFlag(FileAttributes.ReparsePoint));
        Assert.False(attrs.HasFlag(FileAttributes.Directory));

        var linkInfo = new FileInfo(link);
        Assert.Equal(Path.GetFullPath(source), linkInfo.LinkTarget);
        Assert.True(File.Exists(link));

        // 符号链接不是硬链接：源文件的硬链接数不应增加。
        Assert.Equal(1u, Win32Hardlink.GetFileInformation(source).HardLinkCount);
    }

    [RequiresSymbolicLinkFact]
    public void CreateFileLink_LinkReadsSourceContent()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "hello via link");
        var link = Path.Combine(temp.Path, "link.bin");

        Win32SymbolicLink.CreateFileLink(link, source);

        Assert.Equal("hello via link", File.ReadAllText(link));
        Assert.Equal("hello via link", File.ReadAllText(source));
    }

    [RequiresSymbolicLinkFact]
    public void CreateFileLink_ExistingPathThrowsAndOriginalIntact()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "source");
        var existing = temp.CreateFile("link.bin", "original");

        Assert.Throws<IOException>(() => Win32SymbolicLink.CreateFileLink(existing, source));

        Assert.Equal("original", File.ReadAllText(existing));
        Assert.False(File.GetAttributes(existing).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal("source", File.ReadAllText(source));
    }

    [Fact]
    public void CreateFileLink_WithoutPrivilege_ThrowsInsteadOfReportingSuccess()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");

        try
        {
            Win32SymbolicLink.CreateFileLink(link, source);
        }
        catch (IOException)
        {
            // 无权限时必须抛异常，不能把失败的 CreateSymbolicLinkW 当作成功返回。
            Assert.False(Win32SymbolicLink.PathExists(link));
            return;
        }

        // 有权限的环境：返回成功时链接必须真的存在。
        Assert.True(Win32SymbolicLink.PathExists(link));
    }

    [RequiresSymbolicLinkFact]
    public void CreateFileLink_ChineseAndSpacePath_Works()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile(Path.Combine("源 文件 目录", "原始 数据.bin"), "payload");
        var linkDir = temp.CreateSubDirectory("链接 目录");
        var link = Path.Combine(linkDir, "我的 链接.bin");

        Win32SymbolicLink.CreateFileLink(link, source);

        Assert.True(Win32SymbolicLink.PathExists(link));
        Assert.Equal("payload", File.ReadAllText(link));
    }

    [RequiresSymbolicLinkFact]
    public void Read_FileSymbolicLink_ReportsTargetNotMissing()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32SymbolicLink.CreateFileLink(link, source);

        var info = Win32SymbolicLink.Read(link);

        Assert.NotNull(info);
        Assert.Equal(Path.GetFullPath(link), info!.LinkPath);
        Assert.Equal(Path.GetFullPath(source), info.TargetPath, ignoreCase: true);
        Assert.False(info.IsDirectory);
        Assert.False(info.IsTargetMissing);
    }

    [RequiresSymbolicLinkFact]
    public void Read_DanglingLink_IsTargetMissing()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32SymbolicLink.CreateFileLink(link, source);
        File.Delete(source);

        var info = Win32SymbolicLink.Read(link);

        Assert.NotNull(info);
        Assert.True(info!.IsTargetMissing);
        Assert.False(info.IsDirectory);
    }

    [Fact]
    public void Read_Junction_ReturnsNull()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");
        var link = Path.Combine(temp.Path, "link");
        Win32Junction.Create(link, target);

        Assert.Null(Win32SymbolicLink.Read(link));
    }

    [Fact]
    public void Read_PlainFile_ReturnsNull()
    {
        using var temp = new TempDirectory();
        var plain = temp.CreateFile("plain.bin", "x");

        Assert.Null(Win32SymbolicLink.Read(plain));
    }

    [Fact]
    public void Read_MissingPath_ReturnsNull()
    {
        using var temp = new TempDirectory();

        Assert.Null(Win32SymbolicLink.Read(Path.Combine(temp.Path, "gone.bin")));
    }

    [RequiresSymbolicLinkFact]
    public void Read_DirectorySymlink_IsDirectoryTrue()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");
        var link = Path.Combine(temp.Path, "dirlink");
        SymbolicLinkTestHelper.CreateDirectorySymbolicLink(link, target);

        var info = Win32SymbolicLink.Read(link);

        Assert.NotNull(info);
        Assert.True(info!.IsDirectory);
    }

    [RequiresSymbolicLinkFact]
    public void PathExists_TrueForDanglingSymlink()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32SymbolicLink.CreateFileLink(link, source);
        File.Delete(source);

        Assert.True(Win32SymbolicLink.PathExists(link));
        // Windows 上 File.Exists 对悬空符号链接返回 true（只看链接自身属性），不能拿它判断目标是否存在；
        // 悬空判定看 Win32SymbolicLink.Read 的 IsTargetMissing。
        Assert.True(Win32SymbolicLink.Read(link)!.IsTargetMissing);
    }

    [Fact]
    public void PathExists_FalseForMissingPath()
    {
        using var temp = new TempDirectory();

        Assert.False(Win32SymbolicLink.PathExists(Path.Combine(temp.Path, "nothing.bin")));
    }
}
