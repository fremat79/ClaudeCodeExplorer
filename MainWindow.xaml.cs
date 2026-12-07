using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ClaudeCodeExplorer.Models;
using ClaudeCodeExplorer.ViewModels;

namespace ClaudeCodeExplorer;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
    }

    /// <summary>The tile's category button opens the category menu right under it.</summary>
    private void OnCategoryButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ConversationInfo c } button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        FillCategoryMenu(menu.Items, c);
        menu.IsOpen = true;
    }

    /// <summary>Fills the "Save to category" submenu of the tile's right-click menu just before it opens.</summary>
    private void OnTileContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ConversationInfo c, ContextMenu: { } menu }
            && LogicalTreeHelper.FindLogicalNode(menu, "CategoryMenuItem") is MenuItem categoryItem)
            FillCategoryMenu(categoryItem.Items, c);
    }

    /// <summary>
    /// Builds the category menu on demand, since the categories are user-defined: one entry per
    /// category (the current one checked — picking it again takes the conversation out), then
    /// "New category…". Favorites is not listed: that is the star's job.
    /// </summary>
    private void FillCategoryMenu(ItemCollection items, ConversationInfo c)
    {
        if (DataContext is not MainViewModel vm) return;
        items.Clear();

        foreach (var name in vm.CustomCategoryNames)
            items.Add(new MenuItem
            {
                Header = AccessTextSafe(name),
                IsChecked = name == c.PinCategory,
                Command = vm.ToggleCategoryCommand,
                CommandParameter = (c, name),
            });
        if (items.Count > 0) items.Add(new Separator());

        items.Add(new MenuItem { Header = "New category…", Command = vm.MoveToNewCategoryCommand, CommandParameter = c });
        if (c.IsInCustomCategory)
            items.Add(new MenuItem
            {
                Header = AccessTextSafe($"Remove from {c.PinCategory}"),
                Command = vm.UnpinCommand,
                CommandParameter = c,
            });
    }

    /// <summary>Doubles underscores so a category name isn't read as an access key ("_" mnemonic).</summary>
    private static string AccessTextSafe(string text) => text.Replace("_", "__");
}
