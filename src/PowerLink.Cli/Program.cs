using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using PowerLink.Core.Clone;
using PowerLink.Core.Dedup;
using PowerLink.Core.Models;
using PowerLink.Core.Native;
using PowerLink.Core.Scanning;
using PowerLink.Core.State;

namespace PowerLink.Cli;

public static class Program
{
    public static Task<int> Main(string[] args)
    {
        var root = new RootCommand("PowerLink-CN —— 基于 NTFS 的硬链接去重与目录克隆。");
        root.Add(BuildScanCommand());
        root.Add(BuildDedupCommand());
        root.Add(BuildCloneCommand());
        root.Add(BuildPickCommand());
        root.Add(BuildDropCommand());
        root.Add(BuildDropJunctionCommand());
        root.Add(BuildShowLinksCommand());
        root.Add(BuildJunctionCommand());
        root.Add(BuildHistoryCommand());
        root.Add(BuildInstallOverlayCommand());
        root.Add(BuildUninstallOverlayCommand());
        return root.Parse(args).InvokeAsync();
    }

    private static Command BuildScanCommand()
    {
        var pathsArg = new Argument<string[]>("paths")
        {
            Description = "要扫描的一个或多个目录。",
            Arity = ArgumentArity.OneOrMore,
        };
        var minSizeOpt = new Option<long>("--min-size", "-m")
        {
            Description = "最小文件大小，单位为字节（默认 1 MiB）。",
            DefaultValueFactory = _ => 1L * 1024 * 1024,
        };

        var cmd = new Command("scan", "扫描目录并报告重复文件。");
        cmd.Add(pathsArg);
        cmd.Add(minSizeOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var paths = parseResult.GetValue(pathsArg) ?? Array.Empty<string>();
            var minSize = parseResult.GetValue(minSizeOpt);
            return await ScanAsync(paths, minSize, ct);
        });

        return cmd;
    }

    private static Command BuildDedupCommand()
    {
        var pathsArg = new Argument<string[]>("paths")
        {
            Description = "要去重的一个或多个目录。",
            Arity = ArgumentArity.OneOrMore,
        };
        var minSizeOpt = new Option<long>("--min-size", "-m")
        {
            Description = "最小文件大小，单位为字节（默认 1 MiB）。",
            DefaultValueFactory = _ => 1L * 1024 * 1024,
        };
        var executeOpt = new Option<bool>("--execute")
        {
            Description = "实际执行去重（默认为试运行）。",
        };
        var verifyContentOpt = new Option<bool>("--verify-content")
        {
            Description = "删除前重新计算两个文件的哈希（偏执模式）。默认仅在修改时间触发时重新哈希。",
        };

        var cmd = new Command("dedup", "扫描并用 NTFS 硬链接替换重复文件。");
        cmd.Add(pathsArg);
        cmd.Add(minSizeOpt);
        cmd.Add(executeOpt);
        cmd.Add(verifyContentOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var paths = parseResult.GetValue(pathsArg) ?? Array.Empty<string>();
            var minSize = parseResult.GetValue(minSizeOpt);
            var execute = parseResult.GetValue(executeOpt);
            var verifyContent = parseResult.GetValue(verifyContentOpt);
            return await DedupAsync(paths, minSize, execute, verifyContent, ct);
        });

        return cmd;
    }

    private static Command BuildCloneCommand()
    {
        var sourceArg = new Argument<string>("source") { Description = "源目录。" };
        var destArg = new Argument<string>("dest") { Description = "目标目录（必须与源位于同一卷）。" };
        var dryRunOpt = new Option<bool>("--dry-run") { Description = "报告将要克隆的内容，不实际改动文件系统。" };

        var cmd = new Command("clone", "通过创建硬链接（而非复制）来克隆目录树。");
        cmd.Add(sourceArg);
        cmd.Add(destArg);
        cmd.Add(dryRunOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var source = parseResult.GetValue(sourceArg)!;
            var dest = parseResult.GetValue(destArg)!;
            var dryRun = parseResult.GetValue(dryRunOpt);
            return await CloneAsync(source, dest, dryRun, ct);
        });

        return cmd;
    }

    private static Command BuildPickCommand()
    {
        var pathArg = new Argument<string>("path") { Description = "要记住作为链接源的文件或文件夹。" };
        var cmd = new Command("pick", "记住一个路径，作为后续 drop 的链接源。");
        cmd.Add(pathArg);
        cmd.SetAction((parseResult, _) => Task.FromResult(Pick(parseResult.GetValue(pathArg)!)));
        return cmd;
    }

    private static Command BuildDropCommand()
    {
        var targetArg = new Argument<string>("target") { Description = "创建硬链接（或克隆目录树）的目标目录。" };
        var cmd = new Command("drop", "使用先前选定的源，在 <target> 处创建硬链接（文件）或克隆的硬链接目录树（目录）。");
        cmd.Add(targetArg);
        cmd.SetAction((parseResult, ct) => DropAsync(parseResult.GetValue(targetArg)!, ct));
        return cmd;
    }

    private static Command BuildDropJunctionCommand()
    {
        var targetArg = new Argument<string>("target") { Description = "创建目录联接的目标目录。" };
        var cmd = new Command("drop-junction",
            "在 <target> 处创建指向先前选定文件夹的目录联接。仅适用于文件夹源 —— 目录联接不适用于文件。");
        cmd.Add(targetArg);
        cmd.SetAction((parseResult, _) => Task.FromResult(DropJunction(parseResult.GetValue(targetArg)!)));
        return cmd;
    }

    private static int DropJunction(string target)
    {
        var picked = PickedSourceStore.TryLoad();
        if (picked is null)
        {
            ShellUi.ReportError("PowerLink-CN: 在此创建目录联接",
                "尚未选取任何内容。请先右键单击一个文件夹，选择“PowerLink-CN: 选为链接源”。");
            return 2;
        }

        if (!picked.IsDirectory)
        {
            ShellUi.ReportError("PowerLink-CN: 在此创建目录联接",
                $"已选取的源是文件而非文件夹。目录联接仅适用于文件夹。\n\n已选取：{picked.Path}");
            return 1;
        }

        var targetFull = Path.GetFullPath(target);
        if (!Directory.Exists(targetFull))
        {
            ShellUi.ReportError("PowerLink-CN: 在此创建目录联接", $"未找到目标文件夹：{targetFull}");
            return 1;
        }

        if (!Directory.Exists(picked.Path))
        {
            ShellUi.ReportError("PowerLink-CN: 在此创建目录联接", $"已选取的源已不存在：{picked.Path}");
            return 3;
        }

        var linkName = Path.GetFileName(picked.Path.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var linkPath = Path.Combine(targetFull, linkName);

        try
        {
            Win32Junction.Create(linkPath, picked.Path);
            try
            {
                OperationHistoryStore.Append(new OperationHistoryEntry
                {
                    Kind = OperationKind.Junction,
                    EntryPoint = OperationEntryPoint.ShellExt,
                    Source = Path.GetFullPath(picked.Path),
                    Target = Path.GetFullPath(linkPath),
                });
            }
            catch { }
            Console.WriteLine($"已创建目录联接：{linkPath} -> {picked.Path}");
            return 0;
        }
        catch (Exception ex)
        {
            ShellUi.ReportError("PowerLink-CN: 在此创建目录联接", ex.Message);
            return 1;
        }
    }

    private static Command BuildShowLinksCommand()
    {
        var pathArg = new Argument<string>("path") { Description = "要列出硬链接的文件。" };
        var cmd = new Command("show-links", "列出磁盘上共享此文件数据的每一个路径。");
        cmd.Add(pathArg);
        cmd.SetAction((parseResult, _) => Task.FromResult(ShowLinks(parseResult.GetValue(pathArg)!)));
        return cmd;
    }

    private static Command BuildJunctionCommand()
    {
        var group = new Command("junction", "创建、查看、修复或删除 NTFS 目录联接。");

        // junction create <link> <target> [--force]
        var createLink = new Argument<string>("link") { Description = "新目录联接的路径（必须不存在）。" };
        var createTarget = new Argument<string>("target") { Description = "目录联接应指向的目录。" };
        var createForce = new Option<bool>("--force")
        {
            Description = "跳过目标存在性预检（目标暂时不可访问时使用；系统仍会拒绝真正不存在的目标）。",
        };
        var create = new Command("create", "创建一个新的目录联接。");
        create.Add(createLink);
        create.Add(createTarget);
        create.Add(createForce);
        create.SetAction((parseResult, _) => Task.FromResult(JunctionCreate(
            parseResult.GetValue(createLink)!,
            parseResult.GetValue(createTarget)!,
            parseResult.GetValue(createForce))));
        group.Add(create);

        // junction info <path>
        var infoPath = new Argument<string>("path") { Description = "要查看的路径。" };
        var info = new Command("info", "打印目录联接的目标以及它是否已失效。");
        info.Add(infoPath);
        info.SetAction((parseResult, _) => Task.FromResult(JunctionInfo(parseResult.GetValue(infoPath)!)));
        group.Add(info);

        // junction delete <path>
        var deletePath = new Argument<string>("path") { Description = "要删除的目录联接（不会改动其目标）。" };
        var delete = new Command("delete", "删除目录联接，不影响其目标。");
        delete.Add(deletePath);
        delete.SetAction((parseResult, _) => Task.FromResult(JunctionDelete(parseResult.GetValue(deletePath)!)));
        group.Add(delete);

        // junction repair <path> <new-target>
        var repairPath = new Argument<string>("path") { Description = "将要改写目标的目录联接。" };
        var repairTarget = new Argument<string>("new-target") { Description = "目录联接要指向的新目录。" };
        var repairForce = new Option<bool>("--force")
        {
            Description = "跳过目标存在性预检（目标暂时不可访问时使用；系统仍会拒绝真正不存在的目标）。",
        };
        var repair = new Command("repair", "原地更改现有目录联接的目标。");
        repair.Add(repairPath);
        repair.Add(repairTarget);
        repair.Add(repairForce);
        repair.SetAction((parseResult, _) => Task.FromResult(JunctionRepair(
            parseResult.GetValue(repairPath)!,
            parseResult.GetValue(repairTarget)!,
            parseResult.GetValue(repairForce))));
        group.Add(repair);

        return group;
    }

    private static int JunctionCreate(string link, string target, bool force)
    {
        try
        {
            Win32Junction.Create(link, target, allowMissingTarget: force);
            var resolvedLink = Path.GetFullPath(link);
            var resolvedTarget = Path.GetFullPath(target);
            try
            {
                OperationHistoryStore.Append(new OperationHistoryEntry
                {
                    Kind = OperationKind.Junction,
                    EntryPoint = OperationEntryPoint.Cli,
                    Source = resolvedTarget,
                    Target = resolvedLink,
                });
            }
            catch { }
            Console.WriteLine($"已创建目录联接：{resolvedLink} -> {resolvedTarget}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or DirectoryNotFoundException)
        {
            Console.Error.WriteLine($"创建目录联接失败：{ex.Message}");
            return 1;
        }
    }

    private static int JunctionInfo(string path)
    {
        try
        {
            var info = Win32Junction.Read(path);
            if (info is null)
            {
                Console.Error.WriteLine($"不是目录联接：{Path.GetFullPath(path)}");
                return 1;
            }
            Console.WriteLine($"目录联接：{info.LinkPath}");
            Console.WriteLine($"目标：    {info.TargetPath}");
            Console.WriteLine($"状态：    {(info.IsTargetMissing ? "失效（目标不存在）" : "正常")}");
            return info.IsTargetMissing ? 2 : 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            Console.Error.WriteLine($"读取目录联接信息失败：{ex.Message}");
            return 1;
        }
    }

    private static int JunctionDelete(string path)
    {
        try
        {
            Win32Junction.Delete(path);
            Console.WriteLine($"已删除目录联接：{Path.GetFullPath(path)}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            Console.Error.WriteLine($"删除目录联接失败：{ex.Message}");
            return 1;
        }
    }

    private static int JunctionRepair(string path, string newTarget, bool force)
    {
        try
        {
            Win32Junction.Repair(path, newTarget, allowMissingTarget: force);
            Console.WriteLine($"已修复目录联接：{Path.GetFullPath(path)} -> {Path.GetFullPath(newTarget)}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or DirectoryNotFoundException)
        {
            Console.Error.WriteLine($"修复目录联接失败：{ex.Message}");
            return 1;
        }
    }

    private static Command BuildHistoryCommand()
    {
        var limitOpt = new Option<int>("--limit", "-l")
        {
            Description = "只显示最近 N 条记录（0 表示不限制）。",
            DefaultValueFactory = _ => 0,
        };
        var kindOpt = new Option<string?>("--type", "-t")
        {
            Description = "按操作类型筛选：clone、junction、dedup、hardlink、filelink。",
        };
        var searchOpt = new Option<string?>("--search", "-s")
        {
            Description = "按路径关键词筛选（不区分大小写），同时匹配来源与目标。",
        };
        var verifyOpt = new Option<bool>("--verify")
        {
            Description = "对每条记录按当前磁盘状态重新核验（只读，不改动任何文件）。",
        };
        var jsonOpt = new Option<bool>("--json")
        {
            Description = "输出 JSON 数组而不是表格。",
        };
        var removeOpt = new Option<string?>("--remove")
        {
            Description = "按 id 移除一条台账记录（仅台账，磁盘文件不受影响）。",
        };
        var clearOpt = new Option<bool>("--clear")
        {
            Description = "清空整个台账（仅台账，磁盘文件不受影响）。需配合 --yes。",
        };
        var missingOnlyOpt = new Option<bool>("--missing-only")
        {
            Description = "配合 --clear 使用：只清理目标已不存在的失效记录。",
        };
        var yesOpt = new Option<bool>("--yes", "-y")
        {
            Description = "确认 --clear 这一破坏性操作。",
        };

        var cmd = new Command("history",
            "查看操作台账：列出、筛选、核验、移除与清空记录。");
        cmd.Add(limitOpt);
        cmd.Add(kindOpt);
        cmd.Add(searchOpt);
        cmd.Add(verifyOpt);
        cmd.Add(jsonOpt);
        cmd.Add(removeOpt);
        cmd.Add(clearOpt);
        cmd.Add(missingOnlyOpt);
        cmd.Add(yesOpt);
        cmd.SetAction((parseResult, _) => Task.FromResult(History(
            parseResult.GetValue(limitOpt),
            parseResult.GetValue(kindOpt),
            parseResult.GetValue(searchOpt),
            parseResult.GetValue(verifyOpt),
            parseResult.GetValue(jsonOpt),
            parseResult.GetValue(removeOpt),
            parseResult.GetValue(clearOpt),
            parseResult.GetValue(missingOnlyOpt),
            parseResult.GetValue(yesOpt))));
        return cmd;
    }

    private static Command BuildInstallOverlayCommand()
    {
        var dllArg = new Argument<string>("dll-path")
        {
            Description = "PowerLink.ShellExt.dll 的路径。",
        };
        var cmd = new Command("install-overlay",
            "在 HKLM 中注册硬链接覆盖图标处理程序。需要管理员权限。");
        cmd.Add(dllArg);
        cmd.SetAction((parseResult, _) => Task.FromResult(InstallOverlay(parseResult.GetValue(dllArg)!)));
        return cmd;
    }

    private static Command BuildUninstallOverlayCommand()
    {
        var cmd = new Command("uninstall-overlay",
            "从 HKLM 中注销硬链接覆盖图标处理程序。需要管理员权限。");
        cmd.SetAction((_, _) => Task.FromResult(UninstallOverlay()));
        return cmd;
    }

    private static int InstallOverlay(string dllPath)
    {
        if (!OverlayInstaller.IsElevated())
        {
            Console.Error.WriteLine("install-overlay 必须以管理员身份运行。");
            return 2;
        }
        try
        {
            var fullPath = Path.GetFullPath(dllPath);
            OverlayInstaller.Install(fullPath);
            Console.WriteLine($"已注册覆盖图标处理程序：{fullPath}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"install-overlay 执行失败：{ex.Message}");
            return 1;
        }
    }

    private static int UninstallOverlay()
    {
        if (!OverlayInstaller.IsElevated())
        {
            Console.Error.WriteLine("uninstall-overlay 必须以管理员身份运行。");
            return 2;
        }
        try
        {
            OverlayInstaller.Uninstall();
            Console.WriteLine("已注销覆盖图标处理程序。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"uninstall-overlay 执行失败：{ex.Message}");
            return 1;
        }
    }

    private static int ShowLinks(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            ShellUi.ReportError("PowerLink-CN: 显示硬链接", $"未找到文件：{full}");
            return 1;
        }
        try
        {
            var links = Win32Hardlink.EnumerateHardLinks(full);
            var name = Path.GetFileName(full);
            if (links.Count <= 1)
            {
                ShellUi.ReportInfo("PowerLink-CN: 硬链接",
                    $"“{name}”没有其他硬链接 —— 它是磁盘上指向该数据的唯一路径。");
                return 0;
            }
            var body = $"“{name}”与其他 {links.Count - 1} 个路径共享同一份数据：\n\n" +
                       string.Join(Environment.NewLine, links);
            ShellUi.ReportInfo("PowerLink-CN: 硬链接", body);
            return 0;
        }
        catch (Exception ex)
        {
            ShellUi.ReportError("PowerLink-CN: 显示硬链接", ex.Message);
            return 1;
        }
    }

    private static readonly JsonSerializerOptions HistoryJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static int History(
        int limit,
        string? kind,
        string? search,
        bool verify,
        bool json,
        string? remove,
        bool clear,
        bool missingOnly,
        bool yes)
    {
        if (remove is not null && clear)
        {
            ShellUi.ReportError("PowerLink-CN: 操作记录", "--remove 与 --clear 不能同时使用。");
            return 1;
        }

        if (missingOnly && !clear)
        {
            ShellUi.ReportError("PowerLink-CN: 操作记录", "--missing-only 只能与 --clear 一起使用。");
            return 1;
        }

        if (!TryParseOperationKind(kind, out var kindFilter))
        {
            ShellUi.ReportError("PowerLink-CN: 操作记录",
                $"未知的操作类型：{kind}。可用值：clone、junction、dedup、hardlink、filelink。");
            return 1;
        }

        try
        {
            if (remove is not null)
            {
                if (!Guid.TryParse(remove, out var id))
                {
                    ShellUi.ReportError("PowerLink-CN: 操作记录", $"无效的记录 ID：{remove}");
                    return 1;
                }
                if (!OperationHistoryStore.RemoveById(id))
                {
                    ShellUi.ReportError("PowerLink-CN: 操作记录", $"未找到该记录（ID：{id}）。");
                    return 1;
                }
                Console.WriteLine("已删除 1 条记录（仅台账，磁盘文件未受影响）。");
                return 0;
            }

            if (clear)
            {
                if (!yes)
                {
                    ShellUi.ReportError("PowerLink-CN: 操作记录",
                        "清空台账不可撤销。确认请加 --yes 重新执行（仅清空台账，磁盘文件不受影响）。");
                    return 1;
                }

                if (missingOnly)
                {
                    // 只清理目标已不存在的记录：逐条核验后再按 id 批量移除。
                    var all = OperationHistoryStore.LoadAll();
                    var stale = all
                        .Where(e => OperationHistoryStore.VerifyStatus(e)
                            is OperationStatus.Removed or OperationStatus.Dangling)
                        .Select(e => e.Id)
                        .ToList();
                    var removedCount = OperationHistoryStore.RemoveByIds(stale);
                    Console.WriteLine(
                        $"已清理 {removedCount:N0} 条失效记录（仅台账，磁盘文件未受影响）。");
                    return 0;
                }

                var total = OperationHistoryStore.LoadAll().Count;
                OperationHistoryStore.Clear();
                Console.WriteLine($"已清空 {total:N0} 条记录（仅台账，磁盘文件未受影响）。");
                return 0;
            }

            var entries = OperationHistoryStore.LoadAll();

            if (kindFilter is not null)
                entries = entries.Where(e => e.Kind == kindFilter.Value).ToList();

            if (!string.IsNullOrWhiteSpace(search))
            {
                var keyword = search.Trim();
                entries = entries.Where(e =>
                        ContainsKeyword(e.Source, keyword) ||
                        ContainsKeyword(e.Target, keyword) ||
                        (e.Sources is not null && e.Sources.Any(s => ContainsKeyword(s, keyword))))
                    .ToList();
            }

            if (limit > 0 && entries.Count > limit)
                entries = entries.Take(limit).ToList();

            if (json)
            {
                if (verify)
                {
                    var projected = entries.Select(e => new
                    {
                        e.Id,
                        e.TimestampUtc,
                        e.Kind,
                        e.EntryPoint,
                        e.Source,
                        e.Sources,
                        e.Target,
                        e.Stats,
                        Status = OperationHistoryStore.VerifyStatus(e),
                    }).ToList();
                    Console.WriteLine(JsonSerializer.Serialize(projected, HistoryJsonOptions));
                }
                else
                {
                    Console.WriteLine(JsonSerializer.Serialize(entries, HistoryJsonOptions));
                }
                return 0;
            }

            if (entries.Count == 0)
            {
                Console.WriteLine("暂无操作记录。");
                return 0;
            }

            var rows = new List<string[]>(entries.Count)
            {
                new[] { "时间", "操作", "状态", "来源", "目标" },
            };
            foreach (var entry in entries)
            {
                var status = verify
                    ? OperationStatusLabel(OperationHistoryStore.VerifyStatus(entry))
                    : "未校验";
                rows.Add(new[]
                {
                    entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    OperationKindLabel(entry.Kind),
                    status,
                    DescribeSource(entry),
                    string.IsNullOrWhiteSpace(entry.Target) ? "—" : entry.Target,
                });
            }

            var widths = new int[rows[0].Length];
            foreach (var row in rows)
                for (var i = 0; i < row.Length; i++)
                    widths[i] = Math.Max(widths[i], DisplayWidth(row[i]));

            var lines = new List<string>(rows.Count + 3)
            {
                $"共 {entries.Count:N0} 条记录（最新在前）：",
                string.Empty,
            };
            for (var r = 0; r < rows.Count; r++)
            {
                var cells = new string[rows[r].Length];
                for (var i = 0; i < cells.Length; i++)
                {
                    var text = i == cells.Length - 1 ? rows[r][i] : PadToWidth(rows[r][i], widths[i]);
                    cells[i] = text;
                }
                lines.Add(string.Join("  ", cells).TrimEnd());
                if (r == 0)
                    lines.Add(string.Join("  ", widths.Select(w => new string('-', w))));
            }
            lines.Add(string.Empty);
            lines.Add(verify
                ? "状态已按当前磁盘情况现场校验。"
                : "状态为台账记录（未校验），加 --verify 可按当前磁盘情况现场校验。");

            ShellUi.ReportInfo("PowerLink-CN: 操作记录", string.Join(Environment.NewLine, lines));
            return 0;
        }
        catch (Exception ex)
        {
            ShellUi.ReportError("PowerLink-CN: 操作记录", ex.Message);
            return 1;
        }
    }

    private static bool ContainsKeyword(string? value, string keyword) =>
        !string.IsNullOrEmpty(value) && value.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private static bool TryParseOperationKind(string? value, out OperationKind? kind)
    {
        kind = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        switch (value.Trim().ToLowerInvariant())
        {
            case "clone": kind = OperationKind.Clone; return true;
            case "junction": kind = OperationKind.Junction; return true;
            case "dedup": kind = OperationKind.Dedup; return true;
            case "hardlink": kind = OperationKind.HardlinkFile; return true;
            case "filelink": kind = OperationKind.FileLink; return true;
            default: return false;
        }
    }

    private static string OperationKindLabel(OperationKind kind) => kind switch
    {
        OperationKind.Clone => "克隆",
        OperationKind.Junction => "目录联接",
        OperationKind.Dedup => "去重",
        OperationKind.HardlinkFile => "硬链接",
        OperationKind.FileLink => "文件连接",
        _ => kind.ToString(),
    };

    private static string OperationStatusLabel(OperationStatus status) => status switch
    {
        OperationStatus.Healthy => "正常",
        OperationStatus.Dangling => "目标缺失",
        OperationStatus.PartialBroken => "部分失效",
        OperationStatus.Removed => "已移除",
        OperationStatus.AuditOnly => "仅审计",
        _ => "未知",
    };

    private static string DescribeSource(OperationHistoryEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Source)) return entry.Source;
        if (entry.Sources is { Count: > 0 }) return string.Join("; ", entry.Sources);
        return "—";
    }

    private static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var ch in text)
            width += ch >= 0x2E80 ? 2 : 1;
        return width;
    }

    private static string PadToWidth(string text, int width)
    {
        var padding = width - DisplayWidth(text);
        return padding > 0 ? text + new string(' ', padding) : text;
    }

    private static int Pick(string path)
    {
        var full = Path.GetFullPath(path);
        var isDir = Directory.Exists(full);
        var isFile = File.Exists(full);

        if (!isDir && !isFile)
        {
            ShellUi.ReportError("PowerLink-CN: 选取失败", $"未找到路径：{full}");
            return 1;
        }

        var picked = new PickedSource
        {
            Path = full,
            PickedAtUtc = DateTime.UtcNow,
            IsDirectory = isDir,
        };
        PickedSourceStore.Save(picked);
        Console.WriteLine($"已选取{(isDir ? "文件夹" : "文件")}：{full}");
        return 0;
    }

    private static async Task<int> DropAsync(string target, CancellationToken ct)
    {
        var picked = PickedSourceStore.TryLoad();
        if (picked is null)
        {
            ShellUi.ReportError("PowerLink-CN: 创建硬链接失败",
                "尚未选取任何内容。请先右键单击一个文件或文件夹，选择“PowerLink-CN: 选为链接源”。");
            return 2;
        }

        var targetFull = Path.GetFullPath(target);
        if (!Directory.Exists(targetFull))
        {
            ShellUi.ReportError("PowerLink-CN: 创建硬链接失败", $"未找到目标文件夹：{targetFull}");
            return 1;
        }

        if (!File.Exists(picked.Path) && !Directory.Exists(picked.Path))
        {
            ShellUi.ReportError("PowerLink-CN: 创建硬链接失败", $"已选取的源已不存在：{picked.Path}");
            return 3;
        }

        try
        {
            if (picked.IsDirectory)
            {
                Console.WriteLine($"正在以硬链接方式克隆 {picked.Path} -> {targetFull}…");
                var engine = new CloneEngine();
                var progress = new ConsoleProgress();
                var result = await engine.CloneAsync(picked.Path, targetFull, dryRun: false, ct, progress);
                if (result.FilesLinked > 0 || result.DirectoriesCreated > 0)
                {
                    try
                    {
                        OperationHistoryStore.Append(new OperationHistoryEntry
                        {
                            Kind = OperationKind.Clone,
                            EntryPoint = OperationEntryPoint.ShellExt,
                            Source = Path.GetFullPath(picked.Path),
                            Target = result.EffectiveDestPath,
                            Stats = new OperationStats
                            {
                                DirectoriesCreated = result.DirectoriesCreated,
                                FilesLinked = result.FilesLinked,
                                FilesFailed = result.FilesFailed,
                            },
                        });
                    }
                    catch { }
                }
                Console.Error.WriteLine();
                Console.WriteLine($"已链接到：{result.EffectiveDestPath}");
                Console.WriteLine($"目录：{result.DirectoriesCreated:N0}，已链接文件：{result.FilesLinked:N0}，失败：{result.FilesFailed:N0}。");
                return result.FilesFailed == 0 ? 0 : 1;
            }
            else
            {
                if (!Win32Hardlink.AreSameVolume(picked.Path, targetFull))
                {
                    ShellUi.ReportError("PowerLink-CN: 创建硬链接失败",
                        "源和目标必须位于同一 NTFS 卷。硬链接不能跨卷。");
                    return 1;
                }
                var linkPath = Path.Combine(targetFull, Path.GetFileName(picked.Path));
                if (File.Exists(linkPath))
                {
                    ShellUi.ReportError("PowerLink-CN: 创建硬链接失败",
                        $"目标位置已存在同名文件“{Path.GetFileName(picked.Path)}”。");
                    return 1;
                }
                Win32Hardlink.CreateHardLink(linkPath, picked.Path);
                try
                {
                    OperationHistoryStore.Append(new OperationHistoryEntry
                    {
                        Kind = OperationKind.HardlinkFile,
                        EntryPoint = OperationEntryPoint.ShellExt,
                        Source = Path.GetFullPath(picked.Path),
                        Target = Path.GetFullPath(linkPath),
                        Stats = new OperationStats { FilesLinked = 1 },
                    });
                }
                catch { }
                Console.WriteLine($"已创建硬链接：{linkPath} -> {picked.Path}");
                return 0;
            }
        }
        catch (Exception ex)
        {
            ShellUi.ReportError("PowerLink-CN: 创建硬链接失败", ex.Message);
            return 1;
        }
    }

    private static async Task<int> ScanAsync(string[] paths, long minSize, CancellationToken ct)
    {
        try
        {
            Console.WriteLine($"正在扫描 {paths.Length} 个位置（最小大小 {FormatBytes(minSize)}）…");

            var scanner = new FileScanner();
            var progress = new ConsoleProgress();

            var records = await scanner.ScanAsync(paths, minSize, ct, progress);
            Console.Error.WriteLine();
            Console.WriteLine($"共找到 {records.Count:N0} 个文件，合计 {FormatBytes(records.Sum(r => r.SizeBytes))}。");

            var engine = new DedupEngine();
            var result = await engine.AnalyzeAsync(records, ct, progress);
            Console.Error.WriteLine();

            PrintReport(result);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"扫描失败：{ex.Message}");
            return 1;
        }
    }

    private static async Task<int> DedupAsync(string[] paths, long minSize, bool execute, bool verifyContent, CancellationToken ct)
    {
        try
        {
            Console.WriteLine($"正在扫描 {paths.Length} 个位置（最小大小 {FormatBytes(minSize)}）…");

            var scanner = new FileScanner();
            var progress = new ConsoleProgress();

            var records = await scanner.ScanAsync(paths, minSize, ct, progress);
            Console.Error.WriteLine();

            var engine = new DedupEngine();
            var result = await engine.AnalyzeAsync(records, ct, progress);
            Console.Error.WriteLine();

            PrintReport(result);

            var plan = DedupEngine.CreatePlan(result);
            if (plan.ActionCount == 0)
            {
                Console.WriteLine("没有可执行的操作。");
                return 0;
            }

            if (!execute)
            {
                Console.WriteLine();
                Console.WriteLine($"试运行 —— 将执行 {plan.ActionCount:N0} 个操作，可回收 {FormatBytes(plan.TotalBytesToRecover)}。");
                Console.WriteLine("加 --execute 重新运行以实际执行。");
                return 0;
            }

            Console.WriteLine();
            Console.WriteLine($"正在执行 {plan.ActionCount:N0} 个操作{(verifyContent ? "（含内容重新校验）" : string.Empty)}…");
            var executor = new DedupExecutor();
            var execResult = await executor.ExecuteAsync(
                plan, ct, progress, options: new DedupExecutorOptions { AlwaysVerifyContent = verifyContent });
            if (execute && execResult.SuccessCount > 0)
            {
                try
                {
                    var fullPaths = paths.Select(Path.GetFullPath).ToList();
                    OperationHistoryStore.Append(new OperationHistoryEntry
                    {
                        Kind = OperationKind.Dedup,
                        EntryPoint = OperationEntryPoint.Cli,
                        Source = fullPaths.FirstOrDefault(),
                        Sources = fullPaths,
                        Stats = new OperationStats
                        {
                            FilesLinked = execResult.SuccessCount,
                            FilesFailed = execResult.FailureCount,
                            BytesRecovered = execResult.BytesRecovered,
                        },
                    });
                }
                catch { }
            }
            Console.Error.WriteLine();
            var prefix = execResult.WasCancelled ? "已停止。部分完成 —— " : "完成。";
            var alreadyLinked = execResult.AlreadyLinkedCount > 0
                ? $"，已链接：{execResult.AlreadyLinkedCount:N0}"
                : string.Empty;
            Console.WriteLine($"{prefix}成功：{execResult.SuccessCount:N0}，失败：{execResult.FailureCount:N0}{alreadyLinked}，已回收：{FormatBytes(execResult.BytesRecovered)}。");
            foreach (var failure in execResult.Failures.Take(20))
                Console.WriteLine($"  失败 {failure.DuplicatePath}：{failure.Reason}");

            return execResult.FailureCount == 0 ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"去重失败：{ex.Message}");
            return 1;
        }
    }

    private static async Task<int> CloneAsync(string source, string dest, bool dryRun, CancellationToken ct)
    {
        try
        {
            Console.WriteLine($"{(dryRun ? "[试运行] " : string.Empty)}正在克隆 '{source}' -> '{dest}'…");

            var engine = new CloneEngine();
            var progress = new ConsoleProgress();
            var result = await engine.CloneAsync(source, dest, dryRun, ct, progress);
            if (!dryRun && (result.FilesLinked > 0 || result.DirectoriesCreated > 0))
            {
                try
                {
                    OperationHistoryStore.Append(new OperationHistoryEntry
                    {
                        Kind = OperationKind.Clone,
                        EntryPoint = OperationEntryPoint.Cli,
                        Source = Path.GetFullPath(source),
                        Target = result.EffectiveDestPath,
                        Stats = new OperationStats
                        {
                            DirectoriesCreated = result.DirectoriesCreated,
                            FilesLinked = result.FilesLinked,
                            FilesFailed = result.FilesFailed,
                        },
                    });
                }
                catch { }
            }
            Console.Error.WriteLine();
            Console.WriteLine($"已克隆到：{result.EffectiveDestPath}");
            Console.WriteLine($"目录：{result.DirectoriesCreated:N0}，已链接文件：{result.FilesLinked:N0}，失败：{result.FilesFailed:N0}。");
            foreach (var f in result.Failures.Take(20))
                Console.WriteLine($"  失败 {f}");
            return result.FilesFailed == 0 ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"克隆失败：{ex.Message}");
            return 1;
        }
    }

    private static void PrintReport(ScanResult result)
    {
        Console.WriteLine($"已扫描 {result.TotalFilesScanned:N0} 个文件，用时 {result.ScanDuration.TotalSeconds:F1}s。");
        Console.WriteLine($"重复分组：{result.Groups.Count:N0}");
        Console.WriteLine($"重复文件：{result.TotalDuplicates:N0}");
        Console.WriteLine($"可回收：{FormatBytes(result.TotalWastedBytes)}");

        if (result.Groups.Count == 0) return;

        Console.WriteLine();
        Console.WriteLine("重复最多的分组：");
        foreach (var group in result.Groups.Take(20))
        {
            var dupCount = group.Duplicates.Count();
            Console.WriteLine($"  [{FormatBytes(group.FileSize)} \u00d7 {group.Files.Count}] 可节省 {FormatBytes(group.WastedBytes)}");
            Console.WriteLine($"    保留：{group.Canonical.FullPath}");
            foreach (var dup in group.Duplicates.Take(5))
                Console.WriteLine($"    重复：{dup.FullPath}");
            if (dupCount > 5)
                Console.WriteLine($"    …… 还有 {dupCount - 5:N0} 个");
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:F2} {units[unit]}";
    }

    private sealed class ConsoleProgress : IProgress<ScanProgress>
    {
        private ScanPhase _lastPhase = (ScanPhase)(-1);
        // Interactivity is gated on stderr (where progress goes), not stdout —
        // a user piping `dedup ... | tee log.txt` still wants the live spinner
        // on their terminal, not a flood of WriteLines polluting the log.
        private readonly bool _isInteractive = !Console.IsErrorRedirected;

        public void Report(ScanProgress value)
        {
            if (value.Phase != _lastPhase)
            {
                if ((int)_lastPhase >= 0) Console.Error.WriteLine();
                _lastPhase = value.Phase;
            }

            var current = value.CurrentFile is null ? string.Empty : $" {Truncate(value.CurrentFile, 60)}";
            var suffix = value.TotalFiles > 0
                ? $"{PhaseLabel(value.Phase)}：{value.FilesProcessed:N0} / {value.TotalFiles:N0}{current}"
                : $"{PhaseLabel(value.Phase)}：{value.FilesProcessed:N0}{current}";

            if (_isInteractive)
            {
                var width = TryGetWindowWidth();
                var padded = suffix.Length > width ? suffix[..width] : suffix.PadRight(width);
                Console.Error.Write("\r" + padded);
            }
            else
            {
                Console.Error.WriteLine(suffix);
            }
        }

        private static int TryGetWindowWidth()
        {
            try
            {
                var w = Console.WindowWidth;
                return w > 0 ? w - 1 : 120;
            }
            catch (IOException)
            {
                return 120;
            }
        }

        private static string Truncate(string s, int max) =>
            s.Length <= max ? s : "..." + s[^(max - 3)..];

        private static string PhaseLabel(ScanPhase phase) => phase switch
        {
            ScanPhase.Enumerating => "枚举中",
            ScanPhase.PrefixHashing => "前缀哈希中",
            ScanPhase.FullHashing => "完整哈希中",
            ScanPhase.Planning => "规划中",
            ScanPhase.Executing => "执行中",
            _ => phase.ToString(),
        };
    }
}
