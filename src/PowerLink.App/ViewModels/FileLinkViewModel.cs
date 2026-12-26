using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerLink.App.Services;
using PowerLink.Core.FileLink;

namespace PowerLink.App.ViewModels;

public partial class FileLinkViewModel : ObservableObject
{
    public const string DefaultStatusText = "请选择要连接的源文件，并填写要创建的链接位置。";

    [ObservableProperty] public partial string? SourcePath { get; set; }

    [ObservableProperty] public partial string? LinkPath { get; set; }

    [ObservableProperty] public partial string StatusText { get; set; }

    [ObservableProperty] public partial string? SummaryText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkedMessage))]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial bool IsAlreadyLinked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkedMessage))]
    public partial string? ExistingLinkPath { get; set; }

    /// <summary>「已链接」提示条文案。</summary>
    public string LinkedMessage => string.IsNullOrWhiteSpace(ExistingLinkPath)
        ? "该文件已链接，已阻止重复创建。"
        : $"该文件已链接：{ExistingLinkPath}。已阻止重复创建。";

    public FileLinkViewModel()
    {
        StatusText = DefaultStatusText;
    }

    // 选中 / 粘贴源文件后立即查台账：已链接就提示并禁用「创建」。
    partial void OnSourcePathChanged(string? value)
    {
        UpdateLinkedState();
        StatusText = IsAlreadyLinked ? LinkedMessage : DefaultStatusText;
    }

    [RelayCommand]
    private async Task PickSourceAsync()
    {
        try
        {
            var path = await PickerService.PickFileAsync();
            if (path is not null) SourcePath = path;
        }
        catch (Exception ex)
        {
            StatusText = $"选择文件失败：{ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private void Create()
    {
        if (string.IsNullOrWhiteSpace(SourcePath) || string.IsNullOrWhiteSpace(LinkPath))
        {
            StatusText = "请先选择源文件并填写链接位置。";
            SummaryText = null;
            return;
        }

        try
        {
            var result = FileLinkService.Create(SourcePath, LinkPath);
            StatusText = result.Message;
            if (result.Success)
                SummaryText = $"{LinkPath}  →  {SourcePath}";
            else
                SummaryText = null;

            // 创建后立刻刷新，避免同一文件再次被创建。
            UpdateLinkedState();
        }
        catch (Exception ex)
        {
            StatusText = $"创建失败：{ex.Message}";
            SummaryText = null;
        }
    }

    private void UpdateLinkedState()
    {
        var existing = FileLinkService.FindLiveLink(SourcePath);
        ExistingLinkPath = existing;
        IsAlreadyLinked = existing is not null;
    }

    private bool CanCreate() => !IsAlreadyLinked;

    [RelayCommand]
    private void Reset()
    {
        SourcePath = null;
        LinkPath = null;
        SummaryText = null;
        ExistingLinkPath = null;
        IsAlreadyLinked = false;
        StatusText = DefaultStatusText;
    }
}
