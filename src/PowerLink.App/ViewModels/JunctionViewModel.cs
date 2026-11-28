using Microsoft.UI.Xaml;
using PowerLink.Core.Native;

namespace PowerLink.App.ViewModels;

public record JunctionViewModel
{
    public required string LinkPath { get; init; }
    public required string TargetPath { get; init; }
    public required bool IsTargetMissing { get; init; }

    public bool InLedger { get; init; }
    public string AddToLedgerText => InLedger ? "已在台账" : "加入台账";
    public bool CanAddToLedger => !InLedger;

    /// <summary>已在台账时隐藏「加入台账」按钮、改为显示「已在台账」文字。</summary>
    public Visibility AddButtonVisibility => InLedger ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InLedgerTextVisibility => InLedger ? Visibility.Visible : Visibility.Collapsed;

    public string StatusText => IsTargetMissing
        ? "悬空 —— 目标不存在"
        : "正常";

    public string Arrow => IsTargetMissing ? "\u26A0 \u2192" : "\u2192";

    public static JunctionViewModel FromInfo(JunctionInfo info, bool inLedger = false) => new()
    {
        LinkPath = info.LinkPath,
        TargetPath = info.TargetPath,
        IsTargetMissing = info.IsTargetMissing,
        InLedger = inLedger,
    };
}
