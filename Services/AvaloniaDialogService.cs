using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PathwayDevTool.Services;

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
        var dialog = BuildDialog(title, message, MessageIcon.Info, confirm: true);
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
        var (glyph, color, tint) = icon switch
        {
            MessageIcon.Warning => ("!", "#F5C542", "#332A14"),
            MessageIcon.Error => ("\u2715", "#FF8A8A", "#331C1F"),
            _ => ("i", "#60CDFF", "#12303F")
        };

        var iconBorder = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.Parse(tint)),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = glyph,
                FontSize = 17,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse(color)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#F1F4F7")),
            TextWrapping = TextWrapping.Wrap
        };

        var messageBlock = new TextBlock
        {
            Text = message,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#A8B2BE")),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Margin = new Thickness(0, 7, 0, 0)
        };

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
            Background = new SolidColorBrush(Color.Parse("#181C21")),
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Content = content
        };

        window.Opened += (_, _) => WindowChrome.ApplyDarkTitleBar(window);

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
