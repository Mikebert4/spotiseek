using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SpotifySeek.Native.Core;

namespace SpotifySeek_Native;

public sealed partial class MainWindow
{
    private NativeConnectionSettings? _connectionSettings;
    private Task? _connectionSettingsTask;

    private void OnConnectionSettingsRequested(object? sender, EventArgs args)
    {
        if (_isClosing || _workerDataLease is null || _startupTask is not null || _connectionSettingsTask is not null ||
            _folderPickerOpen || _activeContentDialog is not null || RootFrame.Content is not MainPage page) return;
        _connectionSettingsTask = ShowConnectionSettingsAsync(page);
    }

    private async Task ShowConnectionSettingsAsync(MainPage page)
    {
        await Task.Yield();
        if (_isClosing)
        {
            _connectionSettingsTask = null;
            return;
        }

        var current = _connectionSettings;
        var engineReady = _workerSupervisor.State == WorkerState.Ready;
        var clientId = new TextBox { Header = "Spotify Client ID", Text = current?.SpotifyClientId ?? "", MaxLength = 512 };
        var user = new TextBox { Header = "Soulseek username", Text = current?.SoulseekUser ?? "", MaxLength = 512 };
        var password = new PasswordBox
        {
            Header = "Soulseek password",
            PlaceholderText = current is null ? "" : "Leave blank to keep your saved password",
            MaxLength = 512,
            PasswordRevealMode = PasswordRevealMode.Hidden
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(clientId, "ConnectionSpotifyClientId");
        AutomationProperties.SetAutomationId(user, "ConnectionSoulseekUser");
        AutomationProperties.SetAutomationId(password, "ConnectionSoulseekPassword");
        AutomationProperties.SetAutomationId(error, "ConnectionSettingsValidation");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        var fields = new StackPanel { Spacing = 12 };
        fields.Children.Add(new TextBlock
        {
            Text = "In your Spotify developer app, register http://127.0.0.1 as the Redirect URI, then enter its Client ID here.",
            TextWrapping = TextWrapping.Wrap
        });
        fields.Children.Add(clientId);
        fields.Children.Add(user);
        fields.Children.Add(password);
        fields.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = RootFrame.XamlRoot,
            Title = "Connection settings",
            Content = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = engineReady ? "Save for next launch" : "Save and start",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        NativeConnectionSettings? saved = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var secret = password.Password;
                saved = new NativeConnectionSettings(clientId.Text, user.Text,
                    secret.Length == 0 && current is not null ? current.SoulseekPassword : secret);
            }
            catch (ArgumentException exception)
            {
                args.Cancel = true;
                error.Text = exception.Message;
            }
        };

        try
        {
            _activeContentDialog = dialog;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || saved is null || _isClosing) return;
            _activeContentDialog = null;
            await _connectionSettingsStore.SaveAsync(saved, _windowLifetime.Token);
            _connectionSettings = saved;
            if (engineReady)
                page.ShowConnectionSettingsStatus("Connection settings saved. They’ll take effect the next time SpotifySeek starts.");
            else
            {
                _connectionSettingsTask = null;
                QueueWorkerStartup();
            }
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (!_isClosing)
                page.ShowConnectionSettingsStatus("Connection settings could not be saved. Open Connection settings to try again.");
        }
        finally
        {
            password.Password = "";
            if (ReferenceEquals(_activeContentDialog, dialog)) _activeContentDialog = null;
            _connectionSettingsTask = null;
            if (!_isClosing && _reviewPromptCoordinator.TryTakeDeferredPrompt())
                _ = PromptNeedsCheckingAsync();
        }
    }
}
