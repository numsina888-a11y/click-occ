using ClickDoc.Core.Models;

namespace ClickDoc.App.Services;

/// <summary>UI 与文件系统的隔离层。ViewModel 不直接引用 System.Windows，弹窗/选文件走这里。</summary>
public interface IDialogService
{
    /// <summary>弹出"保存文件"对话框，返回用户选中的完整路径；取消返回 null。</summary>
    Task<string?> PickSaveFileAsync(string defaultName, string filter);

    /// <summary>简单的信息提示框。</summary>
    void ShowMessage(string message);

    /// <summary>弹出文本输入框，返回用户输入；取消返回 null。</summary>
    Task<string?> PromptTextAsync(string title, string defaultText);

    /// <summary>全屏拖拽选择录制区域，返回虚拟桌面物理像素矩形；取消返回 null。</summary>
    Task<RectI?> PickRegionAsync();

    /// <summary>选择输出文件夹（批量图片导出用）。返回文件夹路径；取消返回 null。</summary>
    Task<string?> PickFolderAsync();

    /// <summary>是/否确认框。返回用户选择（true=是）。</summary>
    Task<bool> ConfirmAsync(string message, string? title = null);
}
