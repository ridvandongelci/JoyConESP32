using System.Windows;
using System.Windows.Controls;
using JoyConEsp.Companion.App.Infrastructure;
using Microsoft.Win32;
using Wpf.Ui;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace JoyConEsp.Companion.App.Services;

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK", string cancelText = "Cancel", bool destructive = false);

    Task ShowMessageAsync(string title, string message, string closeText = "OK");

    /// <summary>An error with optional technical details (expandable, copyable).</summary>
    Task ShowErrorAsync(string title, string message, string? details = null);

    /// <summary>Asks for a line of text; null if cancelled. <paramref name="validate"/> returns an error message or null.</summary>
    Task<string?> PromptAsync(string title, string label, string initial, Func<string, string?>? validate = null);

    /// <summary>Shows custom content; returns the pressed button.</summary>
    Task<ContentDialogResult> ShowCustomAsync(string title, object content, string primaryText, string? secondaryText, string closeText);

    string[] PickFiles(string title, string filter, bool multiple);

    string? PickSaveFile(string title, string filter, string defaultFileName);
}

/// <summary>WPF-UI content dialogs (in-window, themed) and the standard file pickers.</summary>
public sealed class DialogService : IDialogService
{
    private readonly ContentDialogService _dialogs;
    private readonly IAppShell _shell;
    private readonly SemaphoreSlim _one = new(1, 1);

    public DialogService(ContentDialogService dialogs, IAppShell shell)
    {
        _dialogs = dialogs;
        _shell = shell;
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK", string cancelText = "Cancel", bool destructive = false)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = Wrap(message),
            PrimaryButtonText = confirmText,
            CloseButtonText = cancelText,
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
            PrimaryButtonAppearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary,
        };
        return await ShowAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message, string closeText = "OK")
    {
        var dialog = new ContentDialog { Title = title, Content = Wrap(message), CloseButtonText = closeText };
        await ShowAsync(dialog).ConfigureAwait(true);
    }

    public async Task ShowErrorAsync(string title, string message, string? details = null)
    {
        var panel = new StackPanel { MaxWidth = 520 };
        panel.Children.Add(Wrap(message));
        if (!string.IsNullOrWhiteSpace(details))
        {
            var box = new TextBox
            {
                Text = details,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 160,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 12,
            };
            var copy = new System.Windows.Controls.Button { Content = "Copy details", Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            copy.Click += (_, _) => { try { Clipboard.SetText(details); } catch (Exception) { } };
            var inner = new StackPanel();
            inner.Children.Add(box);
            inner.Children.Add(copy);
            panel.Children.Add(new Expander { Header = "Technical details", Content = inner, Margin = new Thickness(0, 12, 0, 0) });
        }

        var dialog = new ContentDialog { Title = title, Content = panel, CloseButtonText = "Close" };
        await ShowAsync(dialog).ConfigureAwait(true);
    }

    public async Task<string?> PromptAsync(string title, string label, string initial, Func<string, string?>? validate = null)
    {
        var box = new TextBox { Text = initial, MinWidth = 320 };
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.IndianRed, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(box);
        panel.Children.Add(error);
        System.Windows.Automation.AutomationProperties.SetName(box, label);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        void Validate()
        {
            string? problem = string.IsNullOrWhiteSpace(box.Text) ? "Enter a name." : validate?.Invoke(box.Text.Trim());
            error.Text = problem ?? "";
            error.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = problem is null;
        }

        box.TextChanged += (_, _) => Validate();
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        Validate();
        return await ShowAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }

    public async Task<ContentDialogResult> ShowCustomAsync(string title, object content, string primaryText, string? secondaryText, string closeText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText ?? "",
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Primary,
        };
        return await ShowAsync(dialog).ConfigureAwait(true);
    }

    public string[] PickFiles(string title, string filter, bool multiple)
    {
        var dlg = new OpenFileDialog { Title = title, Filter = filter, Multiselect = multiple, CheckFileExists = true };
        return dlg.ShowDialog(_shell.MainWindow) == true ? dlg.FileNames : [];
    }

    public string? PickSaveFile(string title, string filter, string defaultFileName)
    {
        var dlg = new SaveFileDialog { Title = title, Filter = filter, FileName = defaultFileName, OverwritePrompt = true, AddExtension = true };
        return dlg.ShowDialog(_shell.MainWindow) == true ? dlg.FileName : null;
    }

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        // Dialogs live inside the window: make sure it's visible first.
        if (!_shell.IsWindowVisible) _shell.ShowMainWindow();
        await _one.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_dialogs.GetDialogHostEx() is null)
            {
                // No host yet (very early): fall back to a message box.
                var r = System.Windows.MessageBox.Show(_shell.MainWindow!, dialog.Content?.ToString() ?? "", dialog.Title?.ToString() ?? AppInfo.ProductName,
                    string.IsNullOrEmpty(dialog.PrimaryButtonText) ? System.Windows.MessageBoxButton.OK : System.Windows.MessageBoxButton.OKCancel);
                return r == System.Windows.MessageBoxResult.OK && !string.IsNullOrEmpty(dialog.PrimaryButtonText) ? ContentDialogResult.Primary : ContentDialogResult.None;
            }
            return await _dialogs.ShowAsync(dialog, CancellationToken.None).ConfigureAwait(true);
        }
        finally
        {
            _one.Release();
        }
    }

    private static TextBlock Wrap(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
}
