using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClickDoc.App.Views;
using ClickDoc.Core.Models;

namespace ClickDoc.App.Services;

/// <summary>基于 WPF 原生对话框的 <see cref="IDialogService"/> 实现。</summary>
public sealed class DialogService : IDialogService
{
    public Task<string?> PickSaveFileAsync(string defaultName, string filter)
    {
        var dlg = new SaveFileDialog
        {
            FileName = defaultName,
            Filter = filter,
            AddExtension = true,
        };

        bool? ok = dlg.ShowDialog();
        return Task.FromResult(ok == true ? dlg.FileName : null);
    }

    public void ShowMessage(string message) => MessageBox.Show(message, "ClickDoc");

    public Task<string?> PromptTextAsync(string title, string defaultText)
    {
        var tcs = new TaskCompletionSource<string?>();

        var textBox = new TextBox
        {
            Text = defaultText,
            Margin = new Thickness(0, 8, 0, 12),
            Padding = new Thickness(8, 6, 8, 6),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE6, 0xEC)),
            FontSize = 14,
        };

        var ok = new Button
        {
            Content = "确定",
            Width = 88,
            Height = 34,
            Margin = new Thickness(6, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0xE8, 0x59, 0x0C)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
        };

        var cancel = new Button
        {
            Content = "取消",
            Width = 88,
            Height = 34,
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE6, 0xEC)),
            BorderThickness = new Thickness(1.5),
        };

        var panel = new StackPanel { Margin = new Thickness(16, 16, 16, 12) };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 4),
        });
        panel.Children.Add(textBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);

        var win = new Window
        {
            Title = "ClickDoc",
            Width = 380,
            Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            Content = panel,
        };

        if (Application.Current.MainWindow is Window owner)
        {
            win.Owner = owner;
        }

        ok.Click += (_, _) =>
        {
            win.DialogResult = true;
            win.Close();
        };
        cancel.Click += (_, _) =>
        {
            win.DialogResult = false;
            win.Close();
        };
        textBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                win.DialogResult = true;
                win.Close();
            }
        };

        bool? result = win.ShowDialog();
        tcs.SetResult(result == true ? textBox.Text : null);
        return tcs.Task;
    }

    public Task<bool> ConfirmAsync(string message, string? title = null)
    {
        MessageBoxResult result = MessageBox.Show(
            message,
            title ?? "ClickDoc",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        return Task.FromResult(result == MessageBoxResult.Yes);
    }

    public Task<string?> PickFolderAsync()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择导出文件夹",
            Multiselect = false,
        };

        bool? ok = dlg.ShowDialog();
        return Task.FromResult(ok == true ? dlg.FolderName : null);
    }

    public Task<RectI?> PickRegionAsync()
    {
        var tcs = new TaskCompletionSource<RectI?>();
        var win = new RegionPickerWindow();
        if (Application.Current.MainWindow is Window owner)
        {
            win.Owner = owner;
        }

        bool? ok = win.ShowDialog();
        tcs.SetResult(ok == true ? win.SelectedRegion : null);
        return tcs.Task;
    }
}
