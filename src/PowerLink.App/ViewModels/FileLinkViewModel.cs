using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerLink.App.Services;
using PowerLink.Core.FileLink;

namespace PowerLink.App.ViewModels;

public partial class FileLinkViewModel : ObservableObject
{
    [ObservableProperty] public partial string? SourcePath { get; set; }

    [ObservableProperty] public partial string? LinkPath { get; set; }

    [ObservableProperty] public partial string StatusText { get; set; }

    [ObservableProperty] public partial string? SummaryText { get; set; }

    public FileLinkViewModel()
    {
        StatusText = "请选择要连接的源文件，并填写要创建的链接位置。";
    }

    [RelayCommand]
    private async Task PickSourceAsync()
    {
        var path = await PickerService.PickFileAsync();
        if (path is not null) SourcePath = path;
    }

    [RelayCommand]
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
        }
        catch (Exception ex)
        {
            StatusText = $"创建失败：{ex.Message}";
            SummaryText = null;
        }
    }

    [RelayCommand]
    private void Reset()
    {
        SourcePath = null;
        LinkPath = null;
        SummaryText = null;
        StatusText = "请选择要连接的源文件，并填写要创建的链接位置。";
    }
}
