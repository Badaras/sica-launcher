using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SicaLauncher.Services;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;

namespace SicaLauncher.Dialogs;

public enum MissingToolsAction
{
    Skip,
    DownloadAutomatic,
    OpenOfficialPages
}

public partial class MissingToolsDialog : Window
{
    private readonly List<(OfficialToolInfo Tool, CheckBox Box)> _items = new();

    public MissingToolsAction ChosenAction { get; private set; } = MissingToolsAction.Skip;
    public List<OfficialToolInfo> SelectedTools => _items.Where(x => x.Box.IsChecked == true).Select(x => x.Tool).ToList();

    public MissingToolsDialog(IEnumerable<OfficialToolInfo> missingTools)
    {
        InitializeComponent();
        WindowThemeHelper.ApplyDarkTitleBar(this);

        foreach (var tool in missingTools)
        {
            var cb = new CheckBox
            {
                IsChecked = true,
                Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Content = $"{tool.DisplayName}  ({tool.SizeHint})",
                VerticalContentAlignment = VerticalAlignment.Center
            };

            var sub = new TextBlock
            {
                Text = $"Fonte oficial: {tool.OfficialPageUrl}  →  {tool.DestinationHint}",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 11,
                Margin = new Thickness(24, 2, 0, 8),
                TextWrapping = TextWrapping.Wrap
            };

            ToolsListPanel.Children.Add(cb);
            ToolsListPanel.Children.Add(sub);
            _items.Add((tool, cb));
        }
    }

    private void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        ChosenAction = MissingToolsAction.DownloadAutomatic;
        DialogResult = true;
    }

    private void BtnOpenSites_Click(object sender, RoutedEventArgs e)
    {
        ChosenAction = MissingToolsAction.OpenOfficialPages;
        DialogResult = true;
    }

    private void BtnSkip_Click(object sender, RoutedEventArgs e)
    {
        ChosenAction = MissingToolsAction.Skip;
        DialogResult = false;
    }
}
