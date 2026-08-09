using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using ClickDoc.Capture.Screen;
using ClickDoc.Core.Models;

namespace ClickDoc.App.Views;

/// <summary>
/// 全屏透明遮罩，拖拽画框选择录制区域。
/// 返回的坐标为虚拟桌面物理像素（与 <see cref="RecordingStartOptions.CaptureRegion"/> 一致），
/// 通过当前窗口 DPI 缩放把 WPF 逻辑坐标换算回物理像素。
/// </summary>
public partial class RegionPickerWindow : Window
{
    private bool _dragging;
    private Point _start;
    private RectI? _result;

    public RegionPickerWindow()
    {
        InitializeComponent();
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    public RectI? SelectedRegion => _result;

    private void Root_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _start = e.GetPosition(Root);
        Canvas.SetLeft(Selection, _start.X);
        Canvas.SetTop(Selection, _start.Y);
        Selection.Width = 0;
        Selection.Height = 0;
        Selection.Visibility = Visibility.Visible;
        Root.CaptureMouse();
        _ = Focus();
    }

    private void Root_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        Point p = e.GetPosition(Root);
        double x = Math.Min(p.X, _start.X);
        double y = Math.Min(p.Y, _start.Y);
        double w = Math.Abs(p.X - _start.X);
        double h = Math.Abs(p.Y - _start.Y);
        Canvas.SetLeft(Selection, x);
        Canvas.SetTop(Selection, y);
        Selection.Width = w;
        Selection.Height = h;
    }

    private void Root_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        Root.ReleaseMouseCapture();
    }

    private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
        }
        else if (e.Key == Key.Enter)
        {
            Confirm();
        }
    }

    private void Confirm()
    {
        if (Selection.Visibility != Visibility.Visible || Selection.Width < 8 || Selection.Height < 8)
        {
            DialogResult = false;
            return;
        }

        _result = ToPhysicalRect(Canvas.GetLeft(Selection), Canvas.GetTop(Selection), Selection.Width, Selection.Height);
        DialogResult = true;
    }

    /// <summary>WPF 逻辑坐标 → 虚拟桌面物理像素（与 CaptureService 的 monitorOrigin 口径一致）。</summary>
    private RectI ToPhysicalRect(double x, double y, double w, double h)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        double scale = DpiHelper.GetScaleForWindow(hwnd);
        // PointToScreen 返回虚拟桌面逻辑坐标（96dpi 基线），乘 DPI 缩放得到物理像素
        Point topLeft = PointToScreen(new Point(0, 0));
        int px = (int)Math.Round((topLeft.X + x) * scale);
        int py = (int)Math.Round((topLeft.Y + y) * scale);
        int pw = (int)Math.Round(w * scale);
        int ph = (int)Math.Round(h * scale);
        return new RectI(px, py, pw, ph);
    }
}
