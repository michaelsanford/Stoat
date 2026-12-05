using Avalonia.Controls;
using Avalonia.Interactivity;
using Stoat.App.ViewModels;

namespace Stoat.App.Views;

/// <summary>The results pane under the editor: Results (grid and states), Messages, Plan and History.</summary>
public sealed partial class ResultsPaneView : UserControl
{
    public ResultsPaneView()
    {
        InitializeComponent();
    }

    private void OnPickResultSet(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ResultSetViewModel set } && DataContext is MainWindowViewModel { Execution.Current: { } run })
        {
            run.SelectedResultSet = set;
        }
    }
}
