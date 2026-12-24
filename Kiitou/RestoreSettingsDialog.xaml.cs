using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Kiitou.Services;

namespace Kiitou;

/// <summary>Lists the saved copies of the settings and returns the one chosen.</summary>
public partial class RestoreSettingsDialog : Window
{
    public sealed class Row
    {
        public required SafetyCopy Copy { get; init; }
        public string Description => Copy.Description;
        public string When => Copy.CreatedUtc.ToLocalTime().ToString("dddd d MMMM yyyy, HH:mm", CultureInfo.CurrentCulture);
    }

    public SafetyCopy? Chosen { get; private set; }

    public RestoreSettingsDialog(IReadOnlyList<SafetyCopy> copies)
    {
        InitializeComponent();
        var rows = copies.Select(c => new Row { Copy = c }).ToList();
        CopyList.ItemsSource = rows;
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CopyList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RestoreButton.IsEnabled = CopyList.SelectedItem is Row;

    private void CopyList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CopyList.SelectedItem is Row) Restore_Click(sender, e);
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (CopyList.SelectedItem is not Row row) return;
        Chosen = row.Copy;
        DialogResult = true;
    }
}
