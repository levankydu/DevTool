using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PathwayDevTool.Services.Ui;

public class AvaloniaDialogService : IDialogService
{
    private static Window? GetMainWindow()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            return desktop.MainWindow;
        return null;
    }

    public async Task<string?> OpenFolderAsync(string title)
    {
        var window = GetMainWindow();
        if (window == null) return null;

        var results = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    public async Task<string?> OpenFileAsync(string title, string filterName, string patterns, string startPath)
    {
        var window = GetMainWindow();
        if (window == null) return null;

        var options = new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(filterName)
                {
                    Patterns = patterns.Split('|')
                }
            ]
        };

        var files = await window.StorageProvider.OpenFilePickerAsync(options);
        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    public async Task ShowMessageAsync(string message, string title, MessageIcon icon = MessageIcon.Info)
    {
        var owner = GetMainWindow();
        var dialog = BuildDialog(title, message, icon, confirm: false);
        if (owner != null)
            await dialog.ShowDialog(owner);
        else
            dialog.Show();
    }

    public async Task<bool> ConfirmAsync(string message, string title)
    {
        var owner = GetMainWindow();
        var dialog = BuildDialog(title, message, MessageIcon.Question, confirm: true);
        bool confirmed = false;
        dialog.Tag = (Action<bool>)(r => confirmed = r);
        if (owner != null)
            await dialog.ShowDialog(owner);
        else
            dialog.Show();
        return confirmed;
    }

    private static Window BuildDialog(string title, string message, MessageIcon icon, bool confirm)
    {
        // Colors come from the "dialog-icon" / "dialog" styles in App.axaml so the dialog follows the active theme.
        var (symbol, severityClass) = icon switch
        {
            MessageIcon.Warning => (FluentIcons.Common.Icon.Warning, "warning"),
            MessageIcon.Error => (FluentIcons.Common.Icon.ErrorCircle, "error"),
            MessageIcon.Question => (FluentIcons.Common.Icon.QuestionCircle, "question"),
            MessageIcon.Success => (FluentIcons.Common.Icon.CheckmarkCircle, "success"),
            _ => (FluentIcons.Common.Icon.Info, "info")
        };

        var glyph = new FluentIcons.Avalonia.FluentIcon
        {
            Icon = symbol,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        glyph.Classes.Add("md");

        var iconBorder = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(9),
            VerticalAlignment = VerticalAlignment.Top,
            Child = glyph
        };
        iconBorder.Classes.Add("dialog-icon");
        iconBorder.Classes.Add(severityClass);

        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };

        var messageBlock = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Margin = new Thickness(0, 7, 0, 0)
        };
        messageBlock.Classes.Add("subtitle");

        var textStack = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(messageBlock);

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        header.Children.Add(iconBorder);
        Grid.SetColumn(textStack, 1);
        header.Children.Add(textStack);

        var okButton = new Button
        {
            Content = "OK",
            MinWidth = 88,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        okButton.Classes.Add("primary");

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 22, 0, 0)
        };

        Button? cancelButton = null;
        if (confirm)
        {
            cancelButton = new Button
            {
                Content = "Cancel",
                MinWidth = 88,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            buttons.Children.Add(cancelButton);
        }
        buttons.Children.Add(okButton);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.Children.Add(header);
        Grid.SetRow(buttons, 1);
        content.Children.Add(buttons);

        var window = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Padding = new Thickness(24),
            Content = content
        };
        window.Classes.Add("dialog");

        window.Opened += (_, _) => WindowChrome.ApplyTitleBar(window);

        okButton.Click += (_, _) =>
        {
            if (window.Tag is Action<bool> cb) cb(true);
            window.Close();
        };

        if (cancelButton != null)
        {
            cancelButton.Click += (_, _) =>
            {
                if (window.Tag is Action<bool> cb) cb(false);
                window.Close();
            };
        }

        return window;
    }
}
