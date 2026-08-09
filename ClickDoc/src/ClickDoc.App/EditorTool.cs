namespace ClickDoc.App.ViewModels;

/// <summary>
/// 编辑器画布的工具。Select 表示仅查看/不绘制；
/// 其余对应可手绘的标注图形（对齐常用截图软件：矩形/椭圆/直线/箭头/文字/高亮/自由画笔/气泡/模糊）。
/// </summary>
public enum EditorTool
{
    Select,
    Rect,
    Ellipse,
    Line,
    Arrow,
    Text,
    Highlight,
    Pen,
    Callout,
    Blur,
}
