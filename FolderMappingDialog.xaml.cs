using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ClaudeCodeExplorer;

/// <summary>
/// Lets the user assign a destination on this machine to each source folder of an incoming
/// bundle that does not exist here. A row left with an empty destination means "skip the
/// sessions in that folder". Shows a warning before OK when at least one row is unmapped.
/// </summary>
public partial class FolderMappingDialog : Window
{
    private sealed record Row(string Source, int Sessions, TextBox TargetBox);

    private readonly List<Row> _rows = new();

    /// <summary>
    /// The user's choices, keyed by source folder; only rows with a non-empty destination
    /// are included (unmapped rows are left out). <c>null</c> when cancelled.
    /// </summary>
    public Dictionary<string, string>? Result { get; private set; }

    private FolderMappingDialog(IReadOnlyList<(string Source, int Sessions)> rows)
    {
        InitializeComponent();

        // Header row: column titles.
        RowsGrid.RowDefinitions.Add(new RowDefinition());
        var headerSource = HeaderCell("Source folder", new Thickness(2, 0, 8, 6));
        Grid.SetColumn(headerSource, 0);
        RowsGrid.Children.Add(headerSource);
        var headerTarget = HeaderCell("Destination on this machine", new Thickness(8, 0, 8, 6));
        Grid.SetColumn(headerTarget, 1);
        RowsGrid.Children.Add(headerTarget);

        foreach (var (source, sessions) in rows)
        {
            RowsGrid.RowDefinitions.Add(new RowDefinition());
            var rowIndex = RowsGrid.RowDefinitions.Count - 1;

            var sourceBox = CreateBox(source, readOnly: true);
            Grid.SetColumn(sourceBox, 0);
            RowsGrid.Children.Add(sourceBox);

            var targetBox = CreateBox("", readOnly: false);
            Grid.SetColumn(targetBox, 1);
            targetBox.TextChanged += (_, _) =>
                ApplyUnmappedHighlight(targetBox, targetBox.Text.Trim().Length == 0);
            RowsGrid.Children.Add(targetBox);

            var browse = new Button
            {
                Content = "Browse…",
                Width = 76,
                Margin = new Thickness(8, 0, 0, 6),
                VerticalAlignment = VerticalAlignment.Center,
            };
            browse.Click += (_, _) => BrowseFor(targetBox);
            Grid.SetColumn(browse, 2);
            RowsGrid.Children.Add(browse);

            ApplyUnmappedHighlight(targetBox, unmapped: true);
            _rows.Add(new Row(source, sessions, targetBox));
        }

        Loaded += (_, _) =>
        {
            if (_rows.Count > 0)
            {
                _rows[0].TargetBox.Focus();
                _rows[0].TargetBox.SelectAll();
            }
        };
    }

    /// <summary>
    /// Shows the dialog and returns the source-to-destination choices (unmapped rows excluded),
    /// or <c>null</c> when the user cancels — the caller aborts the whole import in that case.
    /// </summary>
    public static Dictionary<string, string>? Show(IReadOnlyList<(string Source, int Sessions)> rows)
    {
        var dialog = new FolderMappingDialog(rows);
        var owner = Application.Current?.MainWindow;
        if (owner is { IsVisible: true })
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var unmapped = _rows.Where(r => r.TargetBox.Text.Trim().Length == 0).ToList();
        if (unmapped.Count > 0)
        {
            var affected = unmapped.Sum(r => r.Sessions);
            var answer = MessageBox.Show(this,
                $"{affected} session{(affected == 1 ? "" : "s")} in {unmapped.Count} " +
                $"folder{(unmapped.Count == 1 ? "" : "s")} have no destination and will not " +
                "be imported.\n\nContinue anyway?",
                "Claude Code Explorer",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
                return; // stay open: the user can still fill in a destination or cancel
        }

        Result = _rows
            .Where(r => r.TargetBox.Text.Trim().Length > 0)
            .ToDictionary(r => r.Source, r => r.TargetBox.Text.Trim());
        DialogResult = true;
    }

    private void BrowseFor(TextBox targetBox)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select destination folder",
            InitialDirectory = targetBox.Text.Length > 0 ? targetBox.Text : null,
        };
        if (dlg.ShowDialog(this) == true)
            targetBox.Text = dlg.FolderName;
    }

    private void ApplyUnmappedHighlight(TextBox box, bool unmapped)
        => box.BorderBrush = unmapped
            ? (Brush)TryFindResource("Accent")
            : (Brush)TryFindResource("ControlBorder");

    private static TextBlock HeaderCell(string text, Thickness margin)
        => new()
        {
            Text = text,
            FontSize = 11,
            Foreground = (Brush)Application.Current.TryFindResource("TextMuted"),
            Margin = margin,
            VerticalAlignment = VerticalAlignment.Center,
        };

    private static TextBox CreateBox(string text, bool readOnly)
        => new()
        {
            Text = text,
            IsReadOnly = readOnly,
            Height = 30,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(0, 0, 8, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.TryFindResource("SearchBackground"),
            Foreground = (Brush)Application.Current.TryFindResource("TextPrimary"),
            CaretBrush = (Brush)Application.Current.TryFindResource("TextPrimary"),
            BorderBrush = (Brush)Application.Current.TryFindResource("ControlBorder"),
            BorderThickness = new Thickness(1),
        };
}
