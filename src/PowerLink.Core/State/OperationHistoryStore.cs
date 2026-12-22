using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PowerLink.Core.Native;

namespace PowerLink.Core.State;

public static class OperationHistoryStore
{
    private const string DefaultMutexName = @"Local\PowerLink.OperationHistory.Mutex";
    private static readonly TimeSpan MutexTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultHistoryFilePath { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PowerLink-CN",
            "history.jsonl");

    public static void Append(OperationHistoryEntry entry, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var target = ResolvePath(path);
        WithMutex(target, () =>
        {
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var line = JsonSerializer.Serialize(entry, JsonOptions);
            using var stream = new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.WriteLine(line);
        });
    }

    public static IReadOnlyList<OperationHistoryEntry> LoadAll(string? path = null)
    {
        var source = ResolvePath(path);
        return WithMutex(source, () => LoadAllCore(source));
    }

    public static bool RemoveById(Guid id, string? path = null)
    {
        return RemoveByIds([id], path) > 0;
    }

    public static int RemoveByIds(IEnumerable<Guid> ids, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var idSet = ids as HashSet<Guid> ?? new HashSet<Guid>(ids);
        if (idSet.Count == 0)
            return 0;

        var target = ResolvePath(path);
        return WithMutex(target, () =>
        {
            if (!File.Exists(target))
                return 0;

            var entries = LoadAllCore(target);
            var kept = new List<OperationHistoryEntry>(entries.Count);
            var removed = 0;

            foreach (var entry in entries)
            {
                if (idSet.Contains(entry.Id))
                    removed++;
                else
                    kept.Add(entry);
            }

            if (removed == 0)
                return 0;

            // Preserve chronological order on disk (oldest first)
            kept.Reverse();
            WriteAllAtomic(target, kept);
            return removed;
        });
    }

    public static void Clear(string? path = null)
    {
        var target = ResolvePath(path);
        WithMutex(target, () =>
        {
            if (File.Exists(target))
                File.Delete(target);
        });
    }

    /// <summary>判断台账中是否已存在指定操作类型与目标路径的记录（target 不区分大小写）。</summary>
    public static bool Exists(OperationKind kind, string target, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var resolved = ResolvePath(path);
        return WithMutex(resolved, () => LoadAllCore(resolved)
            .Any(e => e.Kind == kind && string.Equals(e.Target, target, StringComparison.OrdinalIgnoreCase)));
    }

    public static OperationStatus VerifyStatus(OperationHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        try
        {
            return entry.Kind switch
            {
                OperationKind.Dedup => OperationStatus.AuditOnly,
                OperationKind.Junction => VerifyJunction(entry),
                OperationKind.HardlinkFile => VerifyHardlinkFile(entry),
                OperationKind.Clone => VerifyClone(entry),
                OperationKind.FileLink => VerifyFileLink(entry),
                _ => OperationStatus.Unknown,
            };
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return OperationStatus.Unknown;
        }
    }

    private static OperationStatus VerifyJunction(OperationHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Target))
            return OperationStatus.Unknown;

        var info = Win32Junction.Read(entry.Target);
        if (info is null)
            return OperationStatus.Removed;

        return info.IsTargetMissing ? OperationStatus.Dangling : OperationStatus.Healthy;
    }

    private static OperationStatus VerifyHardlinkFile(OperationHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Target))
            return OperationStatus.Unknown;

        if (!File.Exists(entry.Target))
            return OperationStatus.Removed;

        var targetInfo = Win32Hardlink.GetFileInformation(entry.Target);
        if (targetInfo.HardLinkCount <= 1)
            return OperationStatus.PartialBroken;

        if (!string.IsNullOrWhiteSpace(entry.Source) && File.Exists(entry.Source))
        {
            var sourceInfo = Win32Hardlink.GetFileInformation(entry.Source);
            if (targetInfo.VolumeSerialNumber != sourceInfo.VolumeSerialNumber
                || targetInfo.FileIndex != sourceInfo.FileIndex)
            {
                return OperationStatus.PartialBroken;
            }
        }

        return OperationStatus.Healthy;
    }

    private static OperationStatus VerifyClone(OperationHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Target))
            return OperationStatus.Unknown;

        if (!Directory.Exists(entry.Target))
            return OperationStatus.Removed;

        var sampledFiles = EnumerateSampleFiles(entry.Target, maxCount: 20);
        if (sampledFiles.Count == 0)
            return (entry.Stats?.FilesLinked ?? 0) > 0
                ? OperationStatus.PartialBroken
                : OperationStatus.Healthy;

        // 以「与源文件的硬链接身份是否一致」为主判据。目标目录里可能存在克隆前就有的
        // 普通文件，或 FilesFailed 留下的真实副本，它们天然是单链接，不能据此判为损坏。
        var source = string.IsNullOrWhiteSpace(entry.Source) ? null : entry.Source;
        var hasSource = source is not null;
        var verifiedLinked = 0;

        foreach (var file in sampledFiles)
        {
            string? sourceFile = null;
            if (source is not null)
            {
                var relative = Path.GetRelativePath(entry.Target, file);
                var candidate = Path.Combine(source, relative);
                if (File.Exists(candidate))
                    sourceFile = candidate;
            }

            if (sourceFile is null)
            {
                // 源侧不存在同名文件：这是目标目录自带的额外文件，不属于本次克隆的链接集合。
                // 仅在完全无法比对源时退化为链接数判断。
                if (hasSource)
                    continue;

                if (Win32Hardlink.GetFileInformation(file).HardLinkCount <= 1)
                    return OperationStatus.PartialBroken;

                continue;
            }

            var targetInfo = Win32Hardlink.GetFileInformation(file);
            var sourceInfo = Win32Hardlink.GetFileInformation(sourceFile);
            if (targetInfo.VolumeSerialNumber != sourceInfo.VolumeSerialNumber
                || targetInfo.FileIndex != sourceInfo.FileIndex)
            {
                return OperationStatus.PartialBroken;
            }

            verifiedLinked++;
        }

        if (hasSource && verifiedLinked == 0)
        {
            // 采样到的全是额外文件，无法确认链接集合是否仍在；不误报为损坏。
            return OperationStatus.Unknown;
        }

        return OperationStatus.Healthy;
    }

    private static OperationStatus VerifyFileLink(OperationHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Target))
            return OperationStatus.Unknown;

        try
        {
            if (!Win32SymbolicLink.PathExists(entry.Target))
                return OperationStatus.Removed;

            var info = Win32SymbolicLink.Read(entry.Target);
            if (info is null || info.IsDirectory)
                return OperationStatus.PartialBroken;

            return info.IsTargetMissing ? OperationStatus.Dangling : OperationStatus.Healthy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return OperationStatus.Unknown;
        }
    }

    private static List<string> EnumerateSampleFiles(string rootDir, int maxCount)
    {
        var results = new List<string>(maxCount);
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0 && results.Count < maxCount)
        {
            var currentDir = stack.Pop();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (results.Count >= maxCount)
                    break;

                try
                {
                    var attrs = File.GetAttributes(file);
                    if (attrs.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    results.Add(file);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Skip inaccessible files
                }
            }

            if (results.Count >= maxCount)
                break;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                try
                {
                    var attrs = File.GetAttributes(subDir);
                    if (attrs.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    stack.Push(subDir);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Skip inaccessible directories
                }
            }
        }

        return results;
    }

    private static List<OperationHistoryEntry> LoadAllCore(string source)
    {
        if (!File.Exists(source))
            return [];

        var entries = new List<OperationHistoryEntry>();
        using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                var entry = JsonSerializer.Deserialize<OperationHistoryEntry>(line, JsonOptions);
                if (entry is not null)
                    entries.Add(entry);
            }
            catch (JsonException)
            {
                // Skip corrupted JSON lines
            }
        }

        // 按时间倒序（最新在前）。用稳定的 OrderByDescending 并以磁盘行号作次级键，
        // 避免并发写入产生相同 TimestampUtc 时相对顺序不确定。
        return entries
            .Select((entry, index) => (Entry: entry, Index: index))
            .OrderByDescending(x => x.Entry.TimestampUtc)
            .ThenByDescending(x => x.Index)
            .Select(x => x.Entry)
            .ToList();
    }

    private static void WriteAllAtomic(string target, IReadOnlyList<OperationHistoryEntry> entries)
    {
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = target + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            foreach (var entry in entries)
                writer.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));
        }

        if (File.Exists(target))
            File.Replace(tmp, target, destinationBackupFileName: null);
        else
            File.Move(tmp, target);
    }

    private static string ResolvePath(string? path) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? DefaultHistoryFilePath : path);

    private static string GetMutexName(string resolvedPath)
    {
        var defaultResolved = Path.GetFullPath(DefaultHistoryFilePath);
        if (string.Equals(resolvedPath, defaultResolved, StringComparison.OrdinalIgnoreCase))
            return DefaultMutexName;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(resolvedPath.ToUpperInvariant()));
        return $@"Local\PowerLink.OperationHistory.{Convert.ToHexString(hash)[..16]}";
    }

    private static void WithMutex(string resolvedPath, Action action)
    {
        WithMutex(resolvedPath, () =>
        {
            action();
            return 0;
        });
    }

    private static T WithMutex<T>(string resolvedPath, Func<T> func)
    {
        using var mutex = new Mutex(initiallyOwned: false, name: GetMutexName(resolvedPath));
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(MutexTimeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                throw new TimeoutException("等待操作台账锁超时。");

            return func();
        }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }
}
