using PowerLink.Core.Native;
using PowerLink.Core.State;
using PowerLink.Core.Tests.TestHelpers;

namespace PowerLink.Core.Tests;

[Trait("Category", "Integration")]
public class OperationHistoryStoreTests
{
    private static string HistoryPath(TempDirectory temp) =>
        Path.Combine(temp.Path, "history.jsonl");

    // ---------- 追加与读取 ----------

    [Fact]
    public void AppendThenLoadAll_RoundTripsAllFields()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var timestamp = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
        var entry = new OperationHistoryEntry
        {
            Id = Guid.NewGuid(),
            TimestampUtc = timestamp,
            Kind = OperationKind.Clone,
            EntryPoint = OperationEntryPoint.Cli,
            Source = @"D:\source",
            Target = @"D:\target",
            Stats = new OperationStats
            {
                DirectoriesCreated = 3,
                FilesLinked = 12,
                FilesFailed = 1,
                BytesRecovered = 9876543210L,
            },
        };

        OperationHistoryStore.Append(entry, path);

        var loaded = OperationHistoryStore.LoadAll(path);
        var single = Assert.Single(loaded);
        Assert.Equal(entry.Id, single.Id);
        Assert.Equal(timestamp, single.TimestampUtc);
        Assert.Equal(OperationKind.Clone, single.Kind);
        Assert.Equal(OperationEntryPoint.Cli, single.EntryPoint);
        Assert.Equal(@"D:\source", single.Source);
        Assert.Equal(@"D:\target", single.Target);
        Assert.Null(single.Sources);
        Assert.NotNull(single.Stats);
        Assert.Equal(3, single.Stats!.DirectoriesCreated);
        Assert.Equal(12, single.Stats.FilesLinked);
        Assert.Equal(1, single.Stats.FilesFailed);
        Assert.Equal(9876543210L, single.Stats.BytesRecovered);
    }

    [Fact]
    public void AppendThenLoadAll_RoundTripsSourcesList()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var entry = new OperationHistoryEntry
        {
            Kind = OperationKind.Dedup,
            EntryPoint = OperationEntryPoint.App,
            Source = @"D:\a",
            Sources = [@"D:\a", @"D:\b", @"D:\c"],
            Stats = new OperationStats { FilesLinked = 2, BytesRecovered = 4096 },
        };

        OperationHistoryStore.Append(entry, path);

        var single = Assert.Single(OperationHistoryStore.LoadAll(path));
        Assert.NotNull(single.Sources);
        Assert.Equal(3, single.Sources!.Count);
        Assert.Equal([@"D:\a", @"D:\b", @"D:\c"], single.Sources);
    }

    [Fact]
    public void Append_WritesSingleLineJsonWithStringEnums()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);

        OperationHistoryStore.Append(
            new OperationHistoryEntry { Kind = OperationKind.Junction, EntryPoint = OperationEntryPoint.ShellExt },
            path);
        OperationHistoryStore.Append(
            new OperationHistoryEntry { Kind = OperationKind.HardlinkFile, EntryPoint = OperationEntryPoint.Imported },
            path);

        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"kind\":\"Junction\"", lines[0]);
        Assert.Contains("\"entryPoint\":\"ShellExt\"", lines[0]);
        Assert.Contains("\"kind\":\"HardlinkFile\"", lines[1]);
        // 空字段按 WhenWritingNull 省略，不写出 "source":null
        Assert.DoesNotContain("\"source\":null", lines[0]);
    }

    [Fact]
    public void Append_CreatesMissingDirectories()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "nested", "deep", "history.jsonl");

        OperationHistoryStore.Append(new OperationHistoryEntry { Kind = OperationKind.Dedup }, path);

        Assert.True(File.Exists(path));
        Assert.Single(OperationHistoryStore.LoadAll(path));
    }

    [Fact]
    public void LoadAll_MissingFile_ReturnsEmpty()
    {
        using var temp = new TempDirectory();

        var loaded = OperationHistoryStore.LoadAll(Path.Combine(temp.Path, "absent.jsonl"));

        Assert.Empty(loaded);
    }

    [Fact]
    public void LoadAll_SkipsCorruptAndBlankLines()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var good1 = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(1) };
        var good2 = new OperationHistoryEntry { Kind = OperationKind.Clone, TimestampUtc = Utc(2) };

        // Write the two good entries through the store so the on-disk shape
        // (camelCase names + string enums) matches what LoadAll expects, then
        // splice the corrupt and blank lines in around them.
        OperationHistoryStore.Append(good1, path);
        OperationHistoryStore.Append(good2, path);

        var goodLines = File.ReadAllLines(path);
        var lines = new[]
        {
            "{ not json at all",
            goodLines[0],
            string.Empty,
            "   ",
            goodLines[1],
            "{\"kind\":\"Clone\",\"stats\":\"wrong-shape\"}",
        };
        File.WriteAllLines(path, lines);

        var loaded = OperationHistoryStore.LoadAll(path);

        Assert.Equal(2, loaded.Count);
        Assert.Equal(good2.Id, loaded[0].Id);
        Assert.Equal(good1.Id, loaded[1].Id);
    }

    [Fact]
    public void LoadAll_ReturnsNewestFirst()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var oldest = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(1) };
        var middle = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(2) };
        var newest = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(3) };

        OperationHistoryStore.Append(oldest, path);
        OperationHistoryStore.Append(middle, path);
        OperationHistoryStore.Append(newest, path);

        var loaded = OperationHistoryStore.LoadAll(path);

        Assert.Equal([newest.Id, middle.Id, oldest.Id], loaded.Select(e => e.Id));
    }

    [Fact]
    public void LoadAll_EqualTimestamps_UsesDiskOrderAsTiebreaker()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var stamp = Utc(5);
        var first = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = stamp };
        var second = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = stamp };
        var third = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = stamp };

        OperationHistoryStore.Append(first, path);
        OperationHistoryStore.Append(second, path);
        OperationHistoryStore.Append(third, path);

        var loaded = OperationHistoryStore.LoadAll(path);

        // 同一时间戳时后写入的行排在前面，排序必须稳定
        Assert.Equal([third.Id, second.Id, first.Id], loaded.Select(e => e.Id));
    }

    // ---------- 删除与清空 ----------

    [RequiresAtomicReplaceFact]
    public void RemoveById_RemovesOnlyTargetedEntry()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var keep = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(1) };
        var drop = new OperationHistoryEntry { Kind = OperationKind.Clone, TimestampUtc = Utc(2) };

        OperationHistoryStore.Append(keep, path);
        OperationHistoryStore.Append(drop, path);

        Assert.True(OperationHistoryStore.RemoveById(drop.Id, path));

        var loaded = OperationHistoryStore.LoadAll(path);
        var single = Assert.Single(loaded);
        Assert.Equal(keep.Id, single.Id);
    }

    [Fact]
    public void RemoveById_UnknownId_ReturnsFalseAndKeepsFile()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var entry = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(1) };
        OperationHistoryStore.Append(entry, path);

        Assert.False(OperationHistoryStore.RemoveById(Guid.NewGuid(), path));
        Assert.Single(OperationHistoryStore.LoadAll(path));
    }

    [Fact]
    public void RemoveByIds_EmptySet_ReturnsZero()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        OperationHistoryStore.Append(new OperationHistoryEntry { Kind = OperationKind.Dedup }, path);

        Assert.Equal(0, OperationHistoryStore.RemoveByIds([], path));
        Assert.Single(OperationHistoryStore.LoadAll(path));
    }

    [Fact]
    public void RemoveByIds_MissingFile_ReturnsZero()
    {
        using var temp = new TempDirectory();

        var removed = OperationHistoryStore.RemoveByIds([Guid.NewGuid()], Path.Combine(temp.Path, "absent.jsonl"));

        Assert.Equal(0, removed);
    }

    [RequiresAtomicReplaceFact]
    public void RemoveByIds_PreservesChronologicalOrderOnDisk()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var oldest = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(1) };
        var middle = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(2) };
        var newest = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(3) };

        OperationHistoryStore.Append(oldest, path);
        OperationHistoryStore.Append(middle, path);
        OperationHistoryStore.Append(newest, path);

        Assert.Equal(1, OperationHistoryStore.RemoveByIds([middle.Id], path));

        // 磁盘上必须保持「旧 → 新」，否则后续读取的稳定排序会失真
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        // 按 camelCase 读取原始 id（与存储层序列化一致）；默认选项会把 id 读丢成随机 Guid。
        var onDiskIds = lines
            .Select(l =>
            {
                using var doc = System.Text.Json.JsonDocument.Parse(l);
                return doc.RootElement.GetProperty("id").GetGuid();
            })
            .ToList();
        Assert.Equal([oldest.Id, newest.Id], onDiskIds);

        var loaded = OperationHistoryStore.LoadAll(path);
        Assert.Equal([newest.Id, oldest.Id], loaded.Select(e => e.Id));
    }

    [RequiresAtomicReplaceFact]
    public void RemoveByIds_RemovesMultipleInOnePass()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        var a = new OperationHistoryEntry { Kind = OperationKind.Dedup, TimestampUtc = Utc(1) };
        var b = new OperationHistoryEntry { Kind = OperationKind.Clone, TimestampUtc = Utc(2) };
        var c = new OperationHistoryEntry { Kind = OperationKind.Junction, TimestampUtc = Utc(3) };

        OperationHistoryStore.Append(a, path);
        OperationHistoryStore.Append(b, path);
        OperationHistoryStore.Append(c, path);

        Assert.Equal(2, OperationHistoryStore.RemoveByIds([a.Id, c.Id, Guid.NewGuid()], path));

        var single = Assert.Single(OperationHistoryStore.LoadAll(path));
        Assert.Equal(b.Id, single.Id);
    }

    [Fact]
    public void Clear_RemovesFileAndYieldsEmptyList()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        OperationHistoryStore.Append(new OperationHistoryEntry { Kind = OperationKind.Dedup }, path);

        OperationHistoryStore.Clear(path);

        Assert.False(File.Exists(path));
        Assert.Empty(OperationHistoryStore.LoadAll(path));
    }

    [Fact]
    public void Clear_MissingFile_DoesNotThrow()
    {
        using var temp = new TempDirectory();

        OperationHistoryStore.Clear(Path.Combine(temp.Path, "absent.jsonl"));

        Assert.Empty(OperationHistoryStore.LoadAll(Path.Combine(temp.Path, "absent.jsonl")));
    }

    // ---------- 存在性查询 ----------

    [Fact]
    public void Exists_MatchesKindAndTarget()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        OperationHistoryStore.Append(
            new OperationHistoryEntry { Kind = OperationKind.Dedup, Target = @"D:\a" },
            path);

        Assert.True(OperationHistoryStore.Exists(OperationKind.Dedup, @"D:\a", path));
    }

    [Fact]
    public void Exists_DifferentKind_ReturnsFalse()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        OperationHistoryStore.Append(
            new OperationHistoryEntry { Kind = OperationKind.Dedup, Target = @"D:\a" },
            path);

        Assert.False(OperationHistoryStore.Exists(OperationKind.Clone, @"D:\a", path));
    }

    [Fact]
    public void Exists_DifferentTarget_ReturnsFalse()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        OperationHistoryStore.Append(
            new OperationHistoryEntry { Kind = OperationKind.Dedup, Target = @"D:\a" },
            path);

        Assert.False(OperationHistoryStore.Exists(OperationKind.Dedup, @"D:\b", path));
    }

    [Fact]
    public void Exists_TargetIsCaseInsensitive()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        OperationHistoryStore.Append(
            new OperationHistoryEntry { Kind = OperationKind.Dedup, Target = @"D:\a" },
            path);

        Assert.True(OperationHistoryStore.Exists(OperationKind.Dedup, @"d:\A", path));
    }

    [Fact]
    public void Exists_MissingFile_ReturnsFalse()
    {
        using var temp = new TempDirectory();

        Assert.False(OperationHistoryStore.Exists(
            OperationKind.Dedup, @"D:\a", Path.Combine(temp.Path, "absent.jsonl")));
    }

    [Fact]
    public void Exists_EmptyLedger_ReturnsFalse()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        // 台账文件存在但没有任何记录
        File.WriteAllText(path, string.Empty);

        Assert.False(OperationHistoryStore.Exists(OperationKind.Dedup, @"D:\a", path));
    }

    // ---------- 并发 ----------

    [Fact]
    public async Task ConcurrentAppends_WriteEveryEntryWithoutCorruption()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);
        const int writerCount = 8;
        const int perWriter = 2;
        var ids = new Guid[writerCount * perWriter];

        var tasks = Enumerable.Range(0, writerCount).Select(writer => Task.Run(() =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                var index = writer * perWriter + i;
                var entry = new OperationHistoryEntry
                {
                    Kind = OperationKind.Dedup,
                    TimestampUtc = Utc(index),
                    Target = $@"D:\target-{index}",
                };
                ids[index] = entry.Id;
                OperationHistoryStore.Append(entry, path);
            }
        })).ToArray();

        var all = Task.WhenAll(tasks);
        var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(60)));
        Assert.True(ReferenceEquals(all, finished), "并发追加超时");
        await all;

        // 每行都必须是完整可解析的 JSON，没有半行或交错写入
        var lines = File.ReadAllLines(path);
        Assert.Equal(writerCount * perWriter, lines.Length);
        foreach (var line in lines)
        {
            // Read the raw property instead of round-tripping into the record:
            // the store persists camelCase, so a default-options deserialize
            // would silently yield a fresh random Id and prove nothing.
            using var document = System.Text.Json.JsonDocument.Parse(line);
            var id = document.RootElement.GetProperty("id").GetGuid();
            Assert.Contains(id, ids);
        }

        var loaded = OperationHistoryStore.LoadAll(path);
        Assert.Equal(writerCount * perWriter, loaded.Count);
        Assert.Equal(ids.Length, loaded.Select(e => e.Id).Distinct().Count());
    }

    // ---------- 状态核验：目录联接 ----------

    [Fact]
    public void VerifyStatus_JunctionHealthy()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");
        temp.CreateFile(@"target\payload.bin", "x");
        var link = Path.Combine(temp.Path, "link");

        Win32Junction.Create(link, target);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Junction,
            Source = target,
            Target = link,
        });

        Assert.Equal(OperationStatus.Healthy, status);
    }

    [Fact]
    public void VerifyStatus_JunctionDanglingWhenTargetMissing()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");
        var link = Path.Combine(temp.Path, "link");
        Win32Junction.Create(link, target, allowMissingTarget: true);
        Directory.Delete(target, recursive: true);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Junction,
            Source = target,
            Target = link,
        });

        Assert.Equal(OperationStatus.Dangling, status);
    }

    [Fact]
    public void VerifyStatus_JunctionRemovedWhenLinkGone()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Junction,
            Target = Path.Combine(temp.Path, "gone"),
        });

        Assert.Equal(OperationStatus.Removed, status);
    }

    [Fact]
    public void VerifyStatus_JunctionUnknownWhenTargetBlank()
    {
        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Junction,
            Target = "   ",
        });

        Assert.Equal(OperationStatus.Unknown, status);
    }

    // ---------- 状态核验：单文件硬链接 ----------

    [Fact]
    public void VerifyStatus_HardlinkFileHealthy()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32Hardlink.CreateHardLink(link, source);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.HardlinkFile,
            Source = source,
            Target = link,
        });

        Assert.Equal(OperationStatus.Healthy, status);
    }

    [Fact]
    public void VerifyStatus_HardlinkFileRemovedWhenTargetGone()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.HardlinkFile,
            Source = source,
            Target = Path.Combine(temp.Path, "gone.bin"),
        });

        Assert.Equal(OperationStatus.Removed, status);
    }

    [Fact]
    public void VerifyStatus_HardlinkFilePartialBrokenWhenLinkCountDropsToOne()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32Hardlink.CreateHardLink(link, source);
        // 删除源，链接数回落到 1，说明链接关系已断
        File.Delete(source);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.HardlinkFile,
            Source = source,
            Target = link,
        });

        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [Fact]
    public void VerifyStatus_HardlinkFilePartialBrokenWhenIdentityDiffers()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "source-payload");
        var target = temp.CreateFile("target.bin", "target-payload");
        // 让目标自身链接数大于 1，绕过链接数判据，逼出身份比对分支
        Win32Hardlink.CreateHardLink(Path.Combine(temp.Path, "target-alias.bin"), target);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.HardlinkFile,
            Source = source,
            Target = target,
        });

        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [Fact]
    public void VerifyStatus_HardlinkFileUnknownWhenTargetBlank()
    {
        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.HardlinkFile,
            Source = @"D:\source.bin",
        });

        Assert.Equal(OperationStatus.Unknown, status);
    }

    // ---------- 状态核验：克隆目录 ----------

    [Fact]
    public void VerifyStatus_CloneHealthyWhenAllSampledFilesAreLinked()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateSubDirectory("source");
        temp.CreateFile(@"source\a.bin", "a");
        temp.CreateFile(@"source\sub\b.bin", "b");
        var target = temp.CreateSubDirectory("target");
        BuildLinkedClone(source, target);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Source = source,
            Target = target,
            Stats = new OperationStats { FilesLinked = 2, DirectoriesCreated = 1 },
        });

        Assert.Equal(OperationStatus.Healthy, status);
    }

    [Fact]
    public void VerifyStatus_CloneRemovedWhenTargetGone()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateSubDirectory("source");
        temp.CreateFile(@"source\a.bin", "a");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Source = source,
            Target = Path.Combine(temp.Path, "gone"),
        });

        Assert.Equal(OperationStatus.Removed, status);
    }

    [Fact]
    public void VerifyStatus_ClonePartialBrokenWhenSampledFileIsRealCopy()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateSubDirectory("source");
        var sourceFile = temp.CreateFile(@"source\a.bin", "a");
        var target = temp.CreateSubDirectory("target");
        // 目标侧是真实副本（不同 FileIndex），说明链接关系已丢失
        File.Copy(sourceFile, Path.Combine(target, "a.bin"));

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Source = source,
            Target = target,
            Stats = new OperationStats { FilesLinked = 1 },
        });

        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [Fact]
    public void VerifyStatus_ClonePartialBrokenWhenEmptyTargetButStatsClaimLinkedFiles()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateSubDirectory("source");
        temp.CreateFile(@"source\a.bin", "a");
        var target = temp.CreateSubDirectory("target");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Source = source,
            Target = target,
            Stats = new OperationStats { FilesLinked = 4 },
        });

        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [Fact]
    public void VerifyStatus_CloneHealthyWhenEmptyTargetAndNoLinkedFilesRecorded()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateSubDirectory("source");
        var target = temp.CreateSubDirectory("target");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Source = source,
            Target = target,
        });

        Assert.Equal(OperationStatus.Healthy, status);
    }

    [Fact]
    public void VerifyStatus_CloneUnknownWhenOnlyExtraFilesSampled()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateSubDirectory("source");
        temp.CreateFile(@"source\a.bin", "a");
        var target = temp.CreateSubDirectory("target");
        // 目标里只有克隆前就存在的额外文件，源侧没有同名文件
        temp.CreateFile(@"target\extra.bin", "extra");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Source = source,
            Target = target,
            Stats = new OperationStats { FilesLinked = 1 },
        });

        // 无法比对到任何链接集合，不误报为损坏
        Assert.Equal(OperationStatus.Unknown, status);
    }

    [Fact]
    public void VerifyStatus_ClonePartialBrokenWhenNoSourceAndSingleLinkFile()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");
        temp.CreateFile(@"target\orphan.bin", "orphan");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Target = target,
        });

        // 没有源可比对时退化为链接数判断
        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [Fact]
    public void VerifyStatus_CloneUnknownWhenTargetBlank()
    {
        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Clone,
            Source = @"D:\source",
        });

        Assert.Equal(OperationStatus.Unknown, status);
    }

    // ---------- 状态核验：去重 ----------

    [Fact]
    public void VerifyStatus_DedupIsAuditOnly()
    {
        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.Dedup,
            Source = @"D:\source",
            Target = @"D:\target",
            Stats = new OperationStats { FilesLinked = 10, BytesRecovered = 1024 },
        });

        Assert.Equal(OperationStatus.AuditOnly, status);
    }

    // ---------- 状态核验：文件连接 ----------

    [RequiresSymbolicLinkFact]
    public void VerifyStatus_FileLinkHealthy()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32SymbolicLink.CreateFileLink(link, source);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Source = source,
            Target = link,
        });

        Assert.Equal(OperationStatus.Healthy, status);
    }

    [RequiresSymbolicLinkFact]
    public void VerifyStatus_FileLinkDanglingWhenTargetMissing()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32SymbolicLink.CreateFileLink(link, source);
        File.Delete(source);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Source = source,
            Target = link,
        });

        Assert.Equal(OperationStatus.Dangling, status);
    }

    [Fact]
    public void VerifyStatus_FileLinkRemovedWhenLinkGone()
    {
        using var temp = new TempDirectory();

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Target = Path.Combine(temp.Path, "gone.bin"),
        });

        Assert.Equal(OperationStatus.Removed, status);
    }

    [Fact]
    public void VerifyStatus_FileLinkPartialBrokenWhenReplacedByRegularFile()
    {
        using var temp = new TempDirectory();
        var link = temp.CreateFile("link.bin", "now a plain file");

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Target = link,
        });

        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [Fact]
    public void VerifyStatus_FileLinkPartialBrokenWhenLinkIsJunction()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");
        var link = Path.Combine(temp.Path, "link");
        Win32Junction.Create(link, target);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Target = link,
        });

        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [RequiresSymbolicLinkFact]
    public void VerifyStatus_FileLinkPartialBrokenWhenLinkIsDirectorySymlink()
    {
        using var temp = new TempDirectory();
        var target = temp.CreateSubDirectory("target");
        var link = Path.Combine(temp.Path, "link");
        SymbolicLinkTestHelper.CreateDirectorySymbolicLink(link, target);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Target = link,
        });

        Assert.Equal(OperationStatus.PartialBroken, status);
    }

    [Fact]
    public void VerifyStatus_FileLinkUnknownWhenTargetBlank()
    {
        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Target = "   ",
        });

        Assert.Equal(OperationStatus.Unknown, status);
    }

    [Fact]
    public void VerifyStatus_FileLinkUnknownOnInvalidPath()
    {
        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Target = "\0bad",
        });

        Assert.Equal(OperationStatus.Unknown, status);
    }

    [RequiresSymbolicLinkFact]
    public void VerifyStatus_FileLinkDoesNotModifyDisk()
    {
        using var temp = new TempDirectory();
        var source = temp.CreateFile("source.bin", "payload");
        var link = Path.Combine(temp.Path, "link.bin");
        Win32SymbolicLink.CreateFileLink(link, source);
        var before = File.GetAttributes(link);

        var status = OperationHistoryStore.VerifyStatus(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            Source = source,
            Target = link,
        });

        Assert.Equal(OperationStatus.Healthy, status);
        Assert.Equal(before, File.GetAttributes(link));
        Assert.Equal("payload", File.ReadAllText(link));
        Assert.Equal("payload", File.ReadAllText(source));
    }

    [Fact]
    public void Append_FileLinkSerializesAsString()
    {
        using var temp = new TempDirectory();
        var path = HistoryPath(temp);

        OperationHistoryStore.Append(new OperationHistoryEntry
        {
            Kind = OperationKind.FileLink,
            EntryPoint = OperationEntryPoint.App,
            Source = @"D:\data\a.bin",
            Target = @"D:\links\a.bin",
        }, path);

        var line = Assert.Single(File.ReadAllLines(path));
        Assert.Contains("\"kind\":\"FileLink\"", line);
        Assert.DoesNotContain("HardlinkFile", line);

        var loaded = Assert.Single(OperationHistoryStore.LoadAll(path));
        Assert.Equal(OperationKind.FileLink, loaded.Kind);
    }

    [Fact]
    public void OperationKind_FileLinkIsAppendedAtEnd()
    {
        Assert.Equal(0, (int)OperationKind.Clone);
        Assert.Equal(1, (int)OperationKind.Junction);
        Assert.Equal(2, (int)OperationKind.Dedup);
        Assert.Equal(3, (int)OperationKind.HardlinkFile);
        Assert.Equal(4, (int)OperationKind.FileLink);
    }

    // ---------- 辅助 ----------

    private static DateTime Utc(int minuteOffset) =>
        new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minuteOffset);

    // 按克隆引擎的产物结构手工搭一棵「目录树 + 硬链接文件」的目标树
    private static void BuildLinkedClone(string sourceRoot, string targetRoot)
    {
        foreach (var dir in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceRoot, dir);
            Directory.CreateDirectory(Path.Combine(targetRoot, relative));
        }

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceRoot, file);
            var link = Path.Combine(targetRoot, relative);
            var parent = Path.GetDirectoryName(link);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            Win32Hardlink.CreateHardLink(link, file);
        }
    }
}
