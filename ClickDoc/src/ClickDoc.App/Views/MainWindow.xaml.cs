using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ClickDoc.App;
using ClickDoc.App.ViewModels;
using ClickDoc.App.Views;
using ClickDoc.App.Services;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace ClickDoc.App.Views;

/// <summary>
/// 主窗口。组合层：DataContext 来自 DI；仅在此处理画布的鼠标交互与坐标换算，
/// 业务规则（创建标注、持久化、渲染）一律交给 <see cref="MainViewModel"/>。
/// 托盘「关闭到后台」与打开设置/历史窗口也在此收口。
/// </summary>
public partial class MainWindow : Window
{
    private bool _drawing;
    private Point _startPoint;
    private EditorTool _activeTool;
    private readonly List<Point> _penPoints = new();

    /// <summary>真正退出标志。托盘「退出」置 true 后 Shutdown，普通关闭只是最小化到托盘。</summary>
    public bool ForceClose { get; private set; }

    private readonly TrayIconService _tray;

    public MainWindow(MainViewModel viewModel, TrayIconService tray)
    {
        InitializeComponent();
        DataContext = viewModel;
        _tray = tray ?? throw new ArgumentNullException(nameof(tray));
    }

    // ---------- 托盘菜单 / 双击 ----------
    private void TrayIcon_TrayMouseDoubleClick(object? sender, RoutedEventArgs e) => _tray.ShowMainWindow();
    private void TrayMenuShow_Click(object sender, RoutedEventArgs e) => _tray.ShowMainWindow();
    private void TrayMenuSettings_Click(object sender, RoutedEventArgs e) => _tray.OpenSettings();
    private void TrayMenuExit_Click(object sender, RoutedEventArgs e) => _tray.Exit();

    private MainViewModel VM => (MainViewModel)DataContext;

    /// <summary>关闭窗口 → 默认最小化到托盘（除非是强制退出）。</summary>
    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (!ForceClose)
        {
            e.Cancel = true;
            // 最小化到托盘：摘掉任务栏条目，避免"关了却还占着任务栏"的割裂感
            ShowInTaskbar = false;
            Hide();
        }
    }

    /// <summary>托盘「退出」调用：解除关闭拦截并终止应用。</summary>
    public void ForceCloseAndExit()
    {
        ForceClose = true;
        Application.Current.Shutdown();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsWindow? existing = Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault();
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        if (App.Services is { } services)
        {
            SettingsWindow win = services.GetRequiredService<SettingsWindow>();
            win.Owner = this;
            win.Show();
        }
    }

    private void OpenHistory_Click(object sender, RoutedEventArgs e)
    {
        HistoryWindow? existing = Application.Current.Windows.OfType<HistoryWindow>().FirstOrDefault();
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        if (App.Services is { } services)
        {
            IGuideRepository repo = services.GetRequiredService<IGuideRepository>();
            IDialogService dialog = services.GetRequiredService<IDialogService>();
            var win = new HistoryWindow(repo, dialog, VM)
            {
                Owner = this,
            };
            win.Show();
        }
    }

    private bool IsRectTool(EditorTool t) =>
        t is EditorTool.Rect or EditorTool.Ellipse or EditorTool.Highlight or EditorTool.Callout or EditorTool.Blur;

    private void DrawCanvas_OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (VM.ActiveTool == EditorTool.Select || StepImage.Source is null)
        {
            return;
        }

        _drawing = true;
        _activeTool = VM.ActiveTool;
        _startPoint = e.GetPosition(DrawCanvas);
        DrawCanvas.CaptureMouse();

        if (_activeTool == EditorTool.Line || _activeTool == EditorTool.Arrow)
        {
            LinePreview.X1 = _startPoint.X;
            LinePreview.Y1 = _startPoint.Y;
            LinePreview.X2 = _startPoint.X;
            LinePreview.Y2 = _startPoint.Y;
            LinePreview.Visibility = Visibility.Visible;
        }
        else if (_activeTool == EditorTool.Pen)
        {
            _penPoints.Clear();
            _penPoints.Add(_startPoint);
            PenPreview.Points.Clear();
            PenPreview.Points.Add(_startPoint);
            PenPreview.Visibility = Visibility.Visible;
        }
        else // 矩形类：Rect / Ellipse / Highlight / Callout / Blur
        {
            ShapePreview.CornerRadius = _activeTool == EditorTool.Ellipse
                ? new CornerRadius(9999)
                : new CornerRadius(0);
            Canvas.SetLeft(ShapePreview, _startPoint.X);
            Canvas.SetTop(ShapePreview, _startPoint.Y);
            ShapePreview.Width = 0;
            ShapePreview.Height = 0;
            ShapePreview.Visibility = Visibility.Visible;
        }
    }

    private void DrawCanvas_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_drawing)
        {
            return;
        }

        Point p = e.GetPosition(DrawCanvas);

        if (_activeTool == EditorTool.Line || _activeTool == EditorTool.Arrow)
        {
            LinePreview.X2 = p.X;
            LinePreview.Y2 = p.Y;
            return;
        }

        if (_activeTool == EditorTool.Pen)
        {
            _penPoints.Add(p);
            PenPreview.Points.Add(p);
            return;
        }

        double left = Math.Min(_startPoint.X, p.X);
        double top = Math.Min(_startPoint.Y, p.Y);
        double w = Math.Abs(p.X - _startPoint.X);
        double h = Math.Abs(p.Y - _startPoint.Y);
        Canvas.SetLeft(ShapePreview, left);
        Canvas.SetTop(ShapePreview, top);
        ShapePreview.Width = w;
        ShapePreview.Height = h;
    }

    private async void DrawCanvas_OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_drawing)
        {
            return;
        }

        _drawing = false;
        DrawCanvas.ReleaseMouseCapture();
        ShapePreview.Visibility = Visibility.Collapsed;
        LinePreview.Visibility = Visibility.Collapsed;
        PenPreview.Visibility = Visibility.Collapsed;

        Point end = e.GetPosition(DrawCanvas);
        PointI startRaw = ToRawPoint(_startPoint);
        PointI endRaw = ToRawPoint(end);

        switch (_activeTool)
        {
            case EditorTool.Pen:
                var rawPoints = _penPoints
                    .Select(ToRawPoint)
                    .Where(pt => pt.X >= 0 && pt.Y >= 0)
                    .ToList();
                _penPoints.Clear();
                await VM.AddFreehandAsync(rawPoints).ConfigureAwait(false);
                break;

            case EditorTool.Callout:
                await VM.AddCalloutAsync(startRaw, endRaw).ConfigureAwait(false);
                break;

            case EditorTool.Blur:
                await VM.AddRedactionAsync(startRaw, endRaw).ConfigureAwait(false);
                break;

            default:
                await VM.AddShapeAsync(_activeTool, startRaw, endRaw).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// 画布坐标（相对 DrawCanvas）→ 渲染图像素坐标 → raw 图像坐标。
    /// DrawCanvas 与 Image 同框居中，Image 用 Uniform 缩放，因此先减去图像在画布中的居中偏移，
    /// 再按显示尺寸归一化到渲染图像素，最后交给 VM 反算 raw（含裁剪框偏移与缩放）。
    /// </summary>
    private PointI ToRawPoint(Point canvasPoint)
    {
        var bmp = (BitmapSource)StepImage.Source;
        double offX = (DrawCanvas.ActualWidth - StepImage.ActualWidth) / 2d;
        double offY = (DrawCanvas.ActualHeight - StepImage.ActualHeight) / 2d;

        double ix = canvasPoint.X - offX;
        double iy = canvasPoint.Y - offY;

        // 夹到图像范围内，避免越界产生荒谬坐标
        ix = Math.Clamp(ix, 0, StepImage.ActualWidth);
        iy = Math.Clamp(iy, 0, StepImage.ActualHeight);

        double renderedX = ix / StepImage.ActualWidth * bmp.PixelWidth;
        double renderedY = iy / StepImage.ActualHeight * bmp.PixelHeight;

        return VM.DisplayToRawPoint(renderedX, renderedY);
    }
}
