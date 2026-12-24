using PowerLink.Core.FileLink;
using PowerLink.Core.Native;
using PowerLink.Core.State;
using PowerLink.Core.Tests.TestHelpers;

namespace PowerLink.Core.Tests;

[Trait("Category", "Integration")]
public class FileLinkServiceTests
{
    private static string HistoryPath(TempDirectory temp) =>
        Path.Combine(temp.Path, "history.jsonl");

    private static void AssertFailure(FileLinkCreateResult result, FileLinkFailure expected)
    {
        Assert.False(result.Success);
        Assert.Equal(expected, result.Failure);
        Assert.False(result.LedgerRecorded);
    }

    // ---------- 成功路径与台账 ----------

    [RequiresSymbolicLinkFact]
    public void Create_Success_AppendsExactlyOneFileLinkEntry()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, link, history);

        Assert.True(result.Success);
        Assert.Equal(FileLinkFailure.None, result.Failure);
        Assert.True(result.LedgerRecorded);
        Assert.Contains("文件连接已创建", result.Message);

        var entry = Assert.Single(OperationHistoryStore.LoadAll(history));
        Assert.Equal(OperationKind.FileLink, entry.Kind);
        Assert.NotEqual(OperationKind.HardlinkFile, entry.Kind);
        Assert.Equal(OperationEntryPoint.App, entry.EntryPoint);
        Assert.Equal(Path.GetFullPath(source), entry.Source);
        Assert.Equal(Path.GetFullPath(link), entry.Target);
        Assert.NotEqual(Guid.Empty, entry.Id);
        Assert.NotEqual(default(DateTime), entry.TimestampUtc);
        Assert.Null(entry.Stats);
        Assert.Null(entry.Sources);

        Assert.True(Win32SymbolicLink.PathExists(link));
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal("payload", File.ReadAllText(link));
        Assert.Equal("payload", File.ReadAllText(source));
    }

    [RequiresSymbolicLinkFact]
    public void Create_Success_LeavesExistingHistoryEntriesUntouched()
    {
        using var temp = new TempDirectory();
        var history = HistoryPath(temp);
        var existing = new OperationHistoryEntry
        {
            Kind = OperationKind.Junction,
            EntryPoint = OperationEntryPoint.Cli,
            Source = @"D:\old\source",
            Target = @"D:\old\target",
        };
        OperationHistoryStore.Append(existing, history);

        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");

        var result = FileLinkService.Create(source, link, history);

        Assert.True(result.Success);
        var entries = OperationHistoryStore.LoadAll(history);
        Assert.Equal(2, entries.Count);
        var old = entries.Single(e => e.Id == existing.Id);
        Assert.Equal(OperationKind.Junction, old.Kind);
        Assert.Equal(@"D:\old\source", old.Source);
        Assert.Equal(@"D:\old\target", old.Target);
    }

    [RequiresSymbolicLinkFact]
    public void Create_Success_WritesNormalizedAbsolutePathsToLedger()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        var history = HistoryPath(temp);
        var denormalizedSource = Path.Combine(temp.Path, "sub", "..", "source.bin");
        var denormalizedLink = Path.Combine(temp.Path, "sub2", "..", "link.bin");

        var result = FileLinkService.Create(denormalizedSource, denormalizedLink, history);

        Assert.True(result.Success);
        var entry = Assert.Single(OperationHistoryStore.LoadAll(history));
        Assert.Equal(Path.GetFullPath(source), entry.Source);
        Assert.Equal(Path.GetFullPath(link), entry.Target);
    }

    // ---------- 输入校验与失败路径（失败一律不写台账、不残留） ----------

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "C:\\some\\link.bin")]
    [InlineData("C:\\some\\source.bin", "   ")]
    public void Create_EmptyInput_ReturnsEmptyInputNoHistory(string? sourcePath, string? linkPath)
    {
        using var temp = new TempDirectory();
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(sourcePath, linkPath, history);

        AssertFailure(result, FileLinkFailure.EmptyInput);
        Assert.Contains("请先选择源文件并填写链接位置", result.Message);
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Fact]
    public void Create_SourceMissing_ReturnsSourceNotFoundNoHistory()
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "missing-source.bin");
        var link = Path.Combine(temp.Path, "link.bin");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, link, history);

        AssertFailure(result, FileLinkFailure.SourceNotFound);
        Assert.Contains("源文件不存在", result.Message);
        Assert.False(Win32SymbolicLink.PathExists(link));
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Fact]
    public void Create_SourceIsDirectory_MessageMentionsDirJunction()
    {
        using var temp = new TempDirectory();
        var sourceDir = temp.CreateSubDirectory("source-dir");
        var link = Path.Combine(temp.Path, "link.bin");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(sourceDir, link, history);

        AssertFailure(result, FileLinkFailure.SourceIsDirectory);
        Assert.Contains("文件连接仅支持单个文件", result.Message);
        Assert.Contains("目录联接", result.Message);
        Assert.False(Win32SymbolicLink.PathExists(link));
        Assert.False(Directory.Exists(link));
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Fact]
    public void Create_LinkPathExists_DoesNotOverwrite()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "source bytes");
        var link = temp.CreateFile("link.bin", "existing bytes");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, link, history);

        AssertFailure(result, FileLinkFailure.LinkPathExists);
        Assert.Contains("链接位置已存在", result.Message);
        Assert.Equal("existing bytes", File.ReadAllText(link));
        Assert.False(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Fact]
    public void Create_LinkPathExists_Directory_DoesNotOverwrite()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "source bytes");
        var link = temp.CreateSubDirectory("link-dir");
        File.WriteAllText(Path.Combine(link, "keep.txt"), "keep");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, link, history);

        AssertFailure(result, FileLinkFailure.LinkPathExists);
        Assert.True(Directory.Exists(link));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(link, "keep.txt")));
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [RequiresSymbolicLinkFact]
    public void Create_LinkPathExists_DanglingSymlink_ReturnsLinkPathExists()
    {
        using var temp = new TempDirectory();
        var oldSource = temp.CreateFile("old-source.bin", "old");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32SymbolicLink.CreateFileLink(link, oldSource);
        File.Delete(oldSource);

        var source = temp.CreateFile("source.bin", "new");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, link, history);

        AssertFailure(result, FileLinkFailure.LinkPathExists);
        Assert.True(Win32SymbolicLink.PathExists(link));
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Fact]
    public void Create_LinkPathSameAsSource_Rejected()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, source, history);

        AssertFailure(result, FileLinkFailure.LinkPathSameAsSource);
        Assert.Contains("链接位置不能与源文件相同", result.Message);
        Assert.Equal("payload", File.ReadAllText(source));
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Fact]
    public void Create_ParentDirectoryMissing_ReturnsParentDirectoryMissing()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "no-such-dir", "link.bin");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, link, history);

        AssertFailure(result, FileLinkFailure.ParentDirectoryMissing);
        Assert.Contains("父目录不存在", result.Message);
        Assert.False(Win32SymbolicLink.PathExists(link));
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Theory]
    [InlineData("relative-link.bin")]
    [InlineData(@"\\server\share\link.bin")]
    public void Create_RelativeOrUncLinkPath_ReturnsUnsupportedPath(string linkPath)
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(source, linkPath, history);

        AssertFailure(result, FileLinkFailure.UnsupportedPath);
        Assert.Contains("文件连接仅支持本地绝对路径", result.Message);
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    [Fact]
    public void Create_RelativeSourcePath_ReturnsUnsupportedPath()
    {
        using var temp = new TempDirectory();
        var link = Path.Combine(temp.Path, "link.bin");
        var history = HistoryPath(temp);

        var result = FileLinkService.Create(Path.Combine("relative", "source.bin"), link, history);

        AssertFailure(result, FileLinkFailure.UnsupportedPath);
        Assert.Contains("文件连接仅支持本地绝对路径", result.Message);
        Assert.Empty(OperationHistoryStore.LoadAll(history));
    }

    // ---------- 台账写入失败：链接已建，如实报告，不删已建链接 ----------

    [RequiresSymbolicLinkFact]
    public void Create_LedgerWriteFails_LinkStillExistsSuccessTrueLedgerRecordedFalse()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        var historyDir = temp.CreateSubDirectory("history-dir");

        var result = FileLinkService.Create(source, link, historyDir);

        Assert.True(result.Success);
        Assert.Equal(FileLinkFailure.None, result.Failure);
        Assert.False(result.LedgerRecorded);
        Assert.Contains("写入链接台账失败", result.Message);
        Assert.True(Win32SymbolicLink.PathExists(link));
        Assert.Equal("payload", File.ReadAllText(link));
        Assert.Equal("payload", File.ReadAllText(source));
    }

    // ---------- 防重复：同一源文件只允许一条有效文件连接 ----------

    [RequiresSymbolicLinkFact]
    public void Create_SameSourceWithLiveLink_ReturnsAlreadyLinked()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var firstLink = Path.Combine(temp.Path, "link-1.bin");
        var secondLink = Path.Combine(temp.Path, "link-2.bin");
        var history = HistoryPath(temp);

        Assert.True(FileLinkService.Create(source, firstLink, history).Success);

        Assert.Equal(Path.GetFullPath(firstLink), FileLinkService.FindLiveLink(source, history));

        var second = FileLinkService.Create(source, secondLink, history);

        AssertFailure(second, FileLinkFailure.AlreadyLinked);
        Assert.Contains("已链接", second.Message);
        Assert.False(Win32SymbolicLink.PathExists(secondLink));
        Assert.Single(OperationHistoryStore.LoadAll(history));
    }

    [RequiresSymbolicLinkFact]
    public void Create_SameSourceAfterPreviousLinkRemoved_ReplacesOldRecord()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var firstLink = Path.Combine(temp.Path, "link-1.bin");
        var secondLink = Path.Combine(temp.Path, "link-2.bin");
        var history = HistoryPath(temp);

        Assert.True(FileLinkService.Create(source, firstLink, history).Success);
        File.Delete(firstLink);

        var second = FileLinkService.Create(source, secondLink, history);

        Assert.True(second.Success);
        Assert.True(Win32SymbolicLink.PathExists(secondLink));
        var entry = Assert.Single(OperationHistoryStore.LoadAll(history));
        Assert.Equal(Path.GetFullPath(secondLink), entry.Target);
    }

    [RequiresSymbolicLinkFact]
    public void Create_Success_RemovesPreExistingStaleDuplicateRecords()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        var history = HistoryPath(temp);

        for (var i = 0; i < 3; i++)
        {
            OperationHistoryStore.Append(new OperationHistoryEntry
            {
                Kind = OperationKind.FileLink,
                EntryPoint = OperationEntryPoint.App,
                Source = Path.GetFullPath(source),
                Target = Path.Combine(temp.Path, $"gone-{i}.bin"),
            }, history);
        }

        var result = FileLinkService.Create(source, link, history);

        Assert.True(result.Success);
        var entry = Assert.Single(OperationHistoryStore.LoadAll(history));
        Assert.Equal(Path.GetFullPath(link), entry.Target);
    }
}
