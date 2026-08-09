using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClickDoc.App.ViewModels;

/// <summary>
/// 历史记录的按时间筛选范围。默认最近 7 天。
/// </summary>
public enum HistoryRange
{
    Last7Days,
    Last30Days,
    Last90Days,
    ThisYear,
    All,
}

/// <summary>时间范围下拉项（值 + 中文标签）。</summary>
public sealed class HistoryRangeOption
{
    public HistoryRange Value { get; }

    public string Label { get; }

    public HistoryRangeOption(HistoryRange value, string label)
    {
        Value = value;
        Label = label;
    }

    public override string ToString() => Label;
}

/// <summary>
/// 历史记录窗口 VM。列出 <see cref="IGuideRepository"/> 中的指南，
/// 双击 / 「打开」回调交给主窗口载入编辑器；删除前弹确认框，确认后走回收站。
/// 列表按时间筛选，默认「最近 7 天」。
/// </summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly IGuideRepository _repository;
    private readonly IDialogService _dialog;

    public ObservableCollection<GuideSummary> Items { get; } = new();

    /// <summary>时间范围下拉项（与 XAML 的 TimeRangeOptions / TimeRange 绑定对齐）。</summary>
    public ObservableCollection<HistoryRangeOption> TimeRangeOptions { get; } = new()
    {
        new HistoryRangeOption(HistoryRange.Last7Days, "最近 7 天"),
        new HistoryRangeOption(HistoryRange.Last30Days, "最近 30 天"),
        new HistoryRangeOption(HistoryRange.Last90Days, "最近 90 天"),
        new HistoryRangeOption(HistoryRange.ThisYear, "今年"),
        new HistoryRangeOption(HistoryRange.All, "全部"),
    };

    [ObservableProperty]
    private HistoryRange _timeRange = HistoryRange.Last7Days;

    /// <summary>双击或点「打开」时触发，参数为选中的指南摘要。</summary>
    public Action<GuideSummary>? OnOpen { get; set; }

    public HistoryViewModel(IGuideRepository repository, IDialogService dialog)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _dialog = dialog ?? throw new ArgumentNullException(nameof(dialog));
    }

    partial void OnTimeRangeChanged(HistoryRange value) => _ = LoadAsync();

    /// <summary>根据当前选择的时间范围算出自 <paramref name="since"/> 起的阈值（null = 不限）。</summary>
    private DateTimeOffset? ComputeSince()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        return _timeRange switch
        {
            HistoryRange.Last7Days => now.AddDays(-7),
            HistoryRange.Last30Days => now.AddDays(-30),
            HistoryRange.Last90Days => now.AddDays(-90),
            HistoryRange.ThisYear => new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, now.Offset),
            HistoryRange.All => null,
            _ => null,
        };
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        Items.Clear();
        DateTimeOffset? since = ComputeSince();
        IReadOnlyList<GuideSummary> list = await _repository.ListAsync(null, since, CancellationToken.None);
        foreach (GuideSummary s in list)
        {
            Items.Add(s);
        }
    }

    [RelayCommand]
    public void Open(GuideSummary? summary)
    {
        if (summary is not null)
        {
            OnOpen?.Invoke(summary);
        }
    }

    [RelayCommand]
    public async Task DeleteAsync(GuideSummary summary)
    {
        if (summary is null)
        {
            return;
        }

        bool ok = await _dialog.ConfirmAsync(
            $"确定删除「{summary.Title}」？\n该指南会移入回收站（可在回收站恢复）。",
            "删除确认");
        if (!ok)
        {
            return;
        }

        await _repository.DeleteAsync(summary.Directory, true, CancellationToken.None);
        Items.Remove(summary);
    }
}
