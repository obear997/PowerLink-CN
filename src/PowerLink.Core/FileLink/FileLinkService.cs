using PowerLink.Core.Native;
using PowerLink.Core.State;

namespace PowerLink.Core.FileLink;

public enum FileLinkFailure
{
    None = 0,
    EmptyInput,
    UnsupportedPath,
    SourceNotFound,
    SourceIsDirectory,
    LinkPathSameAsSource,
    LinkPathExists,
    ParentDirectoryMissing,
    PrivilegeRequired,
    Win32Error,
}

public sealed record FileLinkCreateResult(
    bool Success,
    FileLinkFailure Failure,
    string Message,
    bool LedgerRecorded);

public static class FileLinkService
{
    public static FileLinkCreateResult Create(
        string? sourcePath,
        string? linkPath,
        string? historyPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(linkPath))
            return Fail(FileLinkFailure.EmptyInput, "请先选择源文件并填写链接位置。");

        if (!TryNormalizeLocalPath(sourcePath, out var sourceFull))
            return Fail(FileLinkFailure.UnsupportedPath, $"文件连接仅支持本地绝对路径：'{sourcePath}'。");
        if (!TryNormalizeLocalPath(linkPath, out var linkFull))
            return Fail(FileLinkFailure.UnsupportedPath, $"文件连接仅支持本地绝对路径：'{linkPath}'。");

        try
        {
            if (Directory.Exists(sourceFull))
                return Fail(
                    FileLinkFailure.SourceIsDirectory,
                    $"文件连接仅支持单个文件：'{sourceFull}' 是目录，请使用「目录联接」。");

            if (!File.Exists(sourceFull))
                return Fail(FileLinkFailure.SourceNotFound, $"源文件不存在：'{sourceFull}'。");

            if (string.Equals(sourceFull, linkFull, StringComparison.OrdinalIgnoreCase))
                return Fail(
                    FileLinkFailure.LinkPathSameAsSource,
                    $"链接位置不能与源文件相同：'{linkFull}'。");

            if (Win32SymbolicLink.PathExists(linkFull))
                return Fail(
                    FileLinkFailure.LinkPathExists,
                    $"链接位置已存在：'{linkFull}'。为避免覆盖，未做任何修改。");

            var parent = Path.GetDirectoryName(linkFull);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                return Fail(
                    FileLinkFailure.ParentDirectoryMissing,
                    $"链接所在父目录不存在：'{parent ?? linkFull}'。");

            try
            {
                Win32SymbolicLink.CreateFileLink(linkFull, sourceFull);
            }
            catch (SymbolicLinkPrivilegeException ex)
            {
                return Fail(FileLinkFailure.PrivilegeRequired, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(FileLinkFailure.Win32Error, ex.Message);
            }

            try
            {
                OperationHistoryStore.Append(new OperationHistoryEntry
                {
                    Kind = OperationKind.FileLink,
                    EntryPoint = OperationEntryPoint.App,
                    Source = sourceFull,
                    Target = linkFull,
                }, historyPath);

                return new FileLinkCreateResult(
                    true,
                    FileLinkFailure.None,
                    $"文件连接已创建：'{linkFull}' → '{sourceFull}'。",
                    true);
            }
            catch (Exception ex)
            {
                return new FileLinkCreateResult(
                    true,
                    FileLinkFailure.None,
                    $"文件连接已创建，但写入链接台账失败：{ex.Message}",
                    false);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Fail(FileLinkFailure.Win32Error, ex.Message);
        }
    }

    private static bool TryNormalizeLocalPath(string input, out string fullPath)
    {
        fullPath = string.Empty;
        try
        {
            if (!Path.IsPathFullyQualified(input))
                return false;

            fullPath = Path.GetFullPath(input);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return !IsUncPath(fullPath);
    }

    private static bool IsUncPath(string fullPath) =>
        fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
        || (fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            && !fullPath.StartsWith(@"\\?\", StringComparison.Ordinal));

    private static FileLinkCreateResult Fail(FileLinkFailure failure, string message) =>
        new(false, failure, message, false);
}
