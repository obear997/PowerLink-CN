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
    AlreadyLinked,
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

            var existingLink = FindLiveLinkCore(sourceFull, historyPath);
            if (existingLink is not null)
            {
                return Fail(
                    FileLinkFailure.AlreadyLinked,
                    $"该文件已链接：'{existingLink}'。已阻止重复创建。");
            }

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

            var entry = new OperationHistoryEntry
            {
                Kind = OperationKind.FileLink,
                EntryPoint = OperationEntryPoint.App,
                Source = sourceFull,
                Target = linkFull,
            };

            try
            {
                OperationHistoryStore.Append(entry, historyPath);
            }
            catch (Exception ex)
            {
                return new FileLinkCreateResult(
                    true,
                    FileLinkFailure.None,
                    $"文件连接已创建，但写入链接台账失败：{ex.Message}",
                    false);
            }

            // 台账写入成功后再清理同源 / 同位置的旧记录，保证失败时不会丢历史。
            RemoveStaleFileLinkRecords(entry.Id, historyPath);

            return new FileLinkCreateResult(
                true,
                FileLinkFailure.None,
                $"文件连接已创建：'{linkFull}' → '{sourceFull}'。",
                true);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Fail(FileLinkFailure.Win32Error, ex.Message);
        }
    }

    /// <summary>
    /// 查询该源文件当前是否已有仍然有效的文件连接；有则返回连接路径，否则返回 null。
    /// 只读：不修改磁盘，也不改动台账。
    /// </summary>
    public static string? FindLiveLink(string? sourcePath, string? historyPath = null)
    {
        if (!TryNormalizeLocalPath(sourcePath ?? string.Empty, out var sourceFull))
            return null;

        return FindLiveLinkCore(sourceFull, historyPath);
    }

    private static string? FindLiveLinkCore(string sourceFull, string? historyPath)
    {
        foreach (var record in LoadFileLinkRecords(sourceFull, historyPath))
        {
            if (string.IsNullOrWhiteSpace(record.Target))
                continue;

            // 只有「仍然指向该源文件的文件型符号链接」才算已连接；
            // 链接已被删除、被替换成普通文件，或已改指向别处时允许重建。
            if (IsLiveFileLinkTo(record.Target, sourceFull))
                return record.Target;
        }

        return null;
    }

    private static List<OperationHistoryEntry> LoadFileLinkRecords(string sourceFull, string? historyPath)
    {
        try
        {
            return OperationHistoryStore.LoadAll(historyPath)
                .Where(e => e.Kind == OperationKind.FileLink
                            && !string.IsNullOrWhiteSpace(e.Source)
                            && string.Equals(e.Source, sourceFull, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception)
        {
            // 台账读取失败时按「没有历史记录」处理，不阻塞创建。
            return [];
        }
    }

    /// <summary>
    /// 清理与刚写入记录重复的旧记录：同一源文件或同一链接位置的历史条目，
    /// 避免台账里同一文件堆出多条「文件连接」。<paramref name="keepId"/> 保留不删。
    /// </summary>
    private static void RemoveStaleFileLinkRecords(Guid keepId, string? historyPath)
    {
        try
        {
            var entries = OperationHistoryStore.LoadAll(historyPath)
                .Where(e => e.Kind == OperationKind.FileLink)
                .ToList();

            var current = entries.FirstOrDefault(e => e.Id == keepId);
            if (current is null)
                return;

            var staleIds = entries
                .Where(e => e.Id != keepId
                            && ((!string.IsNullOrWhiteSpace(e.Source)
                                 && !string.IsNullOrWhiteSpace(current.Source)
                                 && string.Equals(e.Source, current.Source, StringComparison.OrdinalIgnoreCase))
                                || (!string.IsNullOrWhiteSpace(e.Target)
                                    && !string.IsNullOrWhiteSpace(current.Target)
                                    && string.Equals(e.Target, current.Target, StringComparison.OrdinalIgnoreCase))))
                .Select(e => e.Id)
                .ToList();

            if (staleIds.Count > 0)
                OperationHistoryStore.RemoveByIds(staleIds, historyPath);
        }
        catch (Exception)
        {
            // 旧记录清理失败不影响本次创建结果。
        }
    }

    /// <summary>判断路径当前是否仍是指向 <paramref name="sourceFull"/> 的文件型符号链接。</summary>
    private static bool IsLiveFileLinkTo(string linkPath, string sourceFull)
    {
        try
        {
            var info = Win32SymbolicLink.Read(linkPath);
            if (info is null || info.IsDirectory)
                return false;

            return string.Equals(
                NormalizeForCompare(info.TargetPath),
                NormalizeForCompare(sourceFull),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string NormalizeForCompare(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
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
