using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClickDoc.App.ViewModels;
using ClickDoc.App.Services;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;

namespace ClickDoc.App.Views;

public partial class HistoryWindow : Window
{
    public HistoryWindow(IGuideRepository repository, IDialogService dialog, MainViewModel mainVm)
    {
        InitializeComponent();

        var vm = new HistoryViewModel(repository, dialog)
        {
            OnOpen = summary =>
            {
                _ = mainVm.LoadExistingGuideAsync(summary.Directory);
                Close();
            },
        };
        DataContext = vm;
        Loaded += async (_, _) => await vm.LoadAsync();
    }

    private void ListView_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListView lv && lv.SelectedItem is GuideSummary s)
        {
            ((HistoryViewModel)DataContext).Open(s);
        }
    }
}
