using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using PowerLink.Core.State;
using Windows.UI;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace PowerLink.App.ViewModels;

/// <summary>
/// 单条链接台账记录的行视图模型。
/// <see cref="OperationHistoryEntry"/> 是不可变记录，状态核验结果由行视图模型承载。
/// </summary>
public partial class HistoryRecordViewModel : ObservableObject
{
    public HistoryRecordViewModel(OperationHistoryEntry entry, OperationStatus status)
    {
        Entry = entry;
        Status = status;
    }

    public OperationHistoryEntry Entry { get; }

    public Guid Id => Entry.Id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    [NotifyPropertyChangedFor(nameof(IsErrorStatus))]
    [NotifyPropertyChangedFor(nameof(StatusBadgeBackground))]
    [NotifyPropertyChangedFor(nameof(StatusBadgeBorderBrush))]
    public partial OperationStatus Status { get; set; }

    /// <summary>本次会话内是否已执行过状态核验。用于区分「还没核验」与「核验了但无法判定」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    public partial bool HasVerified { get; set; }

    public string KindText => Entry.Kind switch
    {
        OperationKind.Clone => "克隆",
        OperationKind.Junction => "目录联接",
        OperationKind.Dedup => "去重",
        OperationKind.HardlinkFile => "硬链接",
        OperationKind.FileLink => "文件连接",
        _ => "未知操作",
    };

    public string TimeText => Entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public string SourceText =>
        string.IsNullOrWhiteSpace(Entry.Source) ? "（无源路径）" : Entry.Source!;

    public string TargetText => Entry.Target is { Length: > 0 } target
        ? target
        : Entry.Sources is { Count: > 0 } sources
            ? $"（去重范围：{sources.Count:N0} 个文件夹）"
            : "（无目标路径）";

    /// <summary>源路径当前是否存在（用于禁用「打开源目录」）。</summary>
    [ObservableProperty] public partial bool CanOpenSource { get; set; }

    /// <summary>目标路径当前是否存在（用于禁用「打开目标目录」）。</summary>
    [ObservableProperty] public partial bool CanOpenTarget { get; set; }

    internal static bool PathExists(string? p) =>
        !string.IsNullOrWhiteSpace(p) && (Directory.Exists(p) || File.Exists(p));

    /// <summary>失效 / 已删除 用红色徽标警示。</summary>
    public bool IsErrorStatus => Status is OperationStatus.Removed or OperationStatus.Dangling;

    private static readonly SolidColorBrush ErrorBadgeBackground = new(Color.FromArgb(0x55, 0xE8, 0x11, 0x23));
    private static readonly SolidColorBrush ErrorBadgeBorder = new(Color.FromArgb(0xFF, 0xE8, 0x11, 0x23));
    private static readonly SolidColorBrush TransparentBadge = new(Color.FromArgb(0x00, 0x00, 0x00, 0x00));

    public Brush StatusBadgeBackground => IsErrorStatus ? ErrorBadgeBackground : TransparentBadge;
    public Brush StatusBadgeBorderBrush => IsErrorStatus ? ErrorBadgeBorder : TransparentBadge;

    public string StatusText => Status switch
    {
        OperationStatus.Healthy => "正常",
        OperationStatus.Dangling => "失效",
        OperationStatus.PartialBroken => "部分损坏",
        OperationStatus.Removed => "已删除",
        OperationStatus.AuditOnly => "仅审计",
        // Unknown：区分「还没核验」与「核验过了但无法判定」。
        _ => HasVerified ? "无法核验" : "未核验",
    };

    /// <summary>状态徽标的悬停提示，说明「未核验 / 无法核验」的区别与原因。</summary>
    public string StatusTooltip => Status switch
    {
        OperationStatus.Unknown when HasVerified
            => "核验时源目录可能已变动，或源里找不到同名文件，无法判定链接关系。",
        OperationStatus.Unknown
            => "尚未核验。点击右上角「刷新并核验」查看当前状态。",
        _ => string.Empty,
    };

    /// <summary>「打开源目录」按钮是否可见（源路径为空时隐藏）。</summary>
    public Visibility SourceVisibility =>
        string.IsNullOrWhiteSpace(Entry.Source) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>「打开目标目录」按钮是否可见（目标路径为空时隐藏，例如去重记录没有单一目标）。</summary>
    public Visibility TargetVisibility =>
        string.IsNullOrWhiteSpace(Entry.Target) ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>
/// 「链接台账」页视图模型：读取操作台账、按类型/状态/路径筛选、按需核验状态、
/// 打开记录对应目录、从台账移除记录。所有磁盘访问都经 Core 的
/// <see cref="OperationHistoryStore"/>，本类只做编排与绑定。
/// </summary>
public partial class HistoryViewModel : ObservableObject
{
    private readonly List<HistoryRecordViewModel> _all = new();

    public HistoryViewModel()
    {
        StatusText = "正在读取台账…";
        SearchText = string.Empty;
    }

    /// <summary>当前筛选结果，绑定到页面列表。</summary>
    public ObservableCollection<HistoryRecordViewModel> Records { get; } = new();

    [ObservableProperty] public partial string StatusText { get; set; }

    [ObservableProperty] public partial string SearchText { get; set; }

    /// <summary>0 全部 / 1 克隆 / 2 目录联接 / 3 去重 / 4 硬链接 / 5 文件连接。</summary>
    [ObservableProperty] public partial int KindFilterIndex { get; set; }

    /// <summary>0 全部 / 1 正常 / 2 失效 / 3 部分损坏 / 4 已删除 / 5 仅审计。</summary>
    [ObservableProperty] public partial int StatusFilterIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyVisibility))]
    [NotifyPropertyChangedFor(nameof(BusyVisibility))]
    [NotifyPropertyChangedFor(nameof(EmptyText))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial bool IsBusy { get; set; }

    public Visibility EmptyVisibility =>
        !IsBusy && Records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;

    public string EmptyText => _all.Count == 0
        ? "暂无操作记录。执行一次克隆、去重、创建目录联接或文件连接后，记录会出现在这里。"
        : "没有符合条件的记录。调整筛选条件或搜索关键词后再试。";

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnKindFilterIndexChanged(int value) => ApplyFilter();

    partial void OnStatusFilterIndexChanged(int value) => ApplyFilter();

    /// <summary>重新读取台账并逐条核验状态。进入页面与点击「刷新并核验」都走这里。</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            StatusText = "正在读取台账…";

            IReadOnlyList<OperationHistoryEntry> entries;
            try
            {
                entries = await Task.Run(() => OperationHistoryStore.LoadAll());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusText = $"读取台账失败：{ex.Message}";
                return;
            }

            _all.Clear();
            foreach (var entry in entries)
            {
                // 去重只做审计记录，状态与磁盘无关，无需访问文件系统。
                var initial = entry.Kind == OperationKind.Dedup
                    ? OperationStatus.AuditOnly
                    : OperationStatus.Unknown;
                _all.Add(new HistoryRecordViewModel(entry, initial));
            }

            ApplyFilter();

            if (_all.Count == 0)
            {
                StatusText = "台账中暂无操作记录。";
                return;
            }

            await VerifyAllAsync();
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(EmptyVisibility));
        }
    }

    private bool CanRefresh() => !IsBusy;

    /// <summary>逐条核验状态。核验会读磁盘（目录联接重解析点、文件存在性等），
    /// 因此每条都在线程池执行，避免阻塞 UI 线程。</summary>
    private async Task VerifyAllAsync()
    {
        var rows = _all.ToList();
        var done = 0;

        foreach (var row in rows)
        {
            var entry = row.Entry;
            row.CanOpenSource = HistoryRecordViewModel.PathExists(entry.Source);
            row.CanOpenTarget = HistoryRecordViewModel.PathExists(entry.Target);

            if (entry.Kind != OperationKind.Dedup)
            {
                row.Status = await Task.Run(() => OperationHistoryStore.VerifyStatus(entry));
                row.HasVerified = true;
            }

            done++;
            StatusText = $"正在核验状态…（{done:N0}/{rows.Count:N0}）";

            // 状态筛选生效时，核验结果会改变某条记录是否可见。
            if (StatusFilterIndex != 0)
                ApplyFilter();
        }

        ApplyFilter();
        StatusText = $"共 {_all.Count:N0} 条记录，当前显示 {Records.Count:N0} 条。";
    }

    /// <summary>打开该记录的源目录 / 源文件（不修改任何文件）。</summary>
    [RelayCommand]
    private void OpenSourceDirectory(HistoryRecordViewModel? row) => OpenInExplorer(row?.Entry.Source);

    /// <summary>打开该记录的目标目录 / 目标文件（不修改任何文件）。</summary>
    [RelayCommand]
    private void OpenTargetDirectory(HistoryRecordViewModel? row) => OpenInExplorer(row?.Entry.Target);

    /// <summary>在资源管理器中打开目录（文件则定位到该文件）。不修改任何文件。</summary>
    private void OpenInExplorer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            StatusText = "该记录没有可打开的路径。";
            return;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{path}\"",
                    UseShellExecute = true,
                });
                StatusText = $"已在资源管理器中打开：{path}";
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true,
                });
                StatusText = $"已定位到文件：{path}";
            }
            else
            {
                StatusText = $"路径不存在，可能已被移动或删除：{path}";
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            StatusText = $"打开目录失败：{ex.Message}";
        }
    }

    /// <summary>仅从台账移除记录，不触碰磁盘文件。</summary>
    [RelayCommand]
    private void Remove(HistoryRecordViewModel? row)
    {
        if (row is null)
            return;

        bool removed;
        try
        {
            removed = OperationHistoryStore.RemoveById(row.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"移除记录失败：{ex.Message}";
            return;
        }

        _all.Remove(row);
        ApplyFilter();

        StatusText = removed
            ? "已从台账移除该记录。磁盘上的文件与目录未受影响。"
            : "该记录已不在台账中（可能已被其他进程移除）。";
    }

    private void ApplyFilter()
    {
        var search = SearchText?.Trim() ?? string.Empty;

        Records.Clear();
        foreach (var row in _all)
        {
            if (!MatchesKind(row, KindFilterIndex))
                continue;
            if (!MatchesStatus(row, StatusFilterIndex))
                continue;
            if (search.Length > 0 && !MatchesSearch(row, search))
                continue;
            Records.Add(row);
        }

        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(EmptyText));
    }

    private static bool MatchesKind(HistoryRecordViewModel row, int index) => index switch
    {
        1 => row.Entry.Kind == OperationKind.Clone,
        2 => row.Entry.Kind == OperationKind.Junction,
        3 => row.Entry.Kind == OperationKind.Dedup,
        4 => row.Entry.Kind == OperationKind.HardlinkFile,
        5 => row.Entry.Kind == OperationKind.FileLink,
        _ => true,
    };

    private static bool MatchesStatus(HistoryRecordViewModel row, int index) => index switch
    {
        1 => row.Status == OperationStatus.Healthy,
        2 => row.Status == OperationStatus.Dangling,
        3 => row.Status == OperationStatus.PartialBroken,
        4 => row.Status == OperationStatus.Removed,
        5 => row.Status == OperationStatus.AuditOnly,
        _ => true,
    };

    private static bool MatchesSearch(HistoryRecordViewModel row, string search)
    {
        if (Contains(row.Entry.Source, search) || Contains(row.Entry.Target, search))
            return true;

        if (row.Entry.Sources is { Count: > 0 } sources)
        {
            foreach (var source in sources)
            {
                if (Contains(source, search))
                    return true;
            }
        }

        return false;
    }

    private static bool Contains(string? text, string search) =>
        !string.IsNullOrEmpty(text) && text.Contains(search, StringComparison.OrdinalIgnoreCase);
}
