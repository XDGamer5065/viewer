using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Viewer.Models;
using Viewer.Services;

namespace Viewer;

public partial class MainWindow : Window
{
    private static readonly HttpClient RemoteClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(25) };

    private readonly List<ViewerTab> _tabs = [];
    private readonly BookmarkStore _bookmarkStore = new();
    private readonly UpdateService _updateService = new();
    private List<Bookmark> _bookmarks = [];
    private ViewerTab? _activeTab;
    private bool _startupUpdateCheckStarted;
    private bool _updateInProgress;

    public MainWindow()
    {
        InitializeComponent();
        _bookmarks = _bookmarkStore.Load();
        RenderBookmarks();
        AddTab();
    }

    private void AddTab()
    {
        var tab = new ViewerTab();
        tab.History.Add("viewer://newtab");
        tab.HistoryIndex = 0;
        _tabs.Add(tab);
        _activeTab = tab;
        RenderTabStrip();
        RenderActiveTab();
    }

    private void ActivateTab(ViewerTab tab)
    {
        if (!_tabs.Contains(tab)) return;
        _activeTab = tab;
        RenderTabStrip();
        RenderActiveTab();
    }

    private void CloseTab(ViewerTab tab)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        tab.NavigationCancellation?.Cancel();
        tab.NavigationCancellation?.Dispose();
        _tabs.RemoveAt(index);
        if (_tabs.Count == 0) { AddTab(); return; }
        if (ReferenceEquals(_activeTab, tab))
            _activeTab = _tabs[Math.Clamp(index - 1, 0, _tabs.Count - 1)];
        RenderTabStrip();
        RenderActiveTab();
    }

    private void RenderTabStrip()
    {
        TabStrip.Children.Clear();
        foreach (var tab in _tabs)
        {
            var panel = new DockPanel { LastChildFill = true };
            var close = new Button
            {
                Content = "×", FontSize = 15, Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(1), BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, ToolTip = "Close tab"
            };
            close.Click += (_, _) => CloseTab(tab);
            DockPanel.SetDock(close, Dock.Right);
            panel.Children.Add(close);

            var select = new Button
            {
                Content = GetTabTitle(tab), Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0), BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Left,
                MinWidth = 104, MaxWidth = 220, ToolTip = tab.Address
            };
            select.Click += (_, _) => ActivateTab(tab);
            panel.Children.Add(select);

            TabStrip.Children.Add(new Border
            {
                Child = panel,
                Background = ReferenceEquals(tab, _activeTab) ? Brushes.White : new SolidColorBrush(Color.FromRgb(225, 231, 240)),
                BorderBrush = ReferenceEquals(tab, _activeTab) ? new SolidColorBrush(Color.FromRgb(205, 214, 226)) : Brushes.Transparent,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Margin = new Thickness(2, 0, 2, 0)
            });
        }
    }

    private static string GetTabTitle(ViewerTab tab)
    {
        if (!Uri.TryCreate(tab.Address, UriKind.Absolute, out var uri)) return "Viewer";
        if (uri.Scheme == "viewer") return "New tab";
        if (uri.IsFile) return Path.GetFileName(uri.LocalPath) is { Length: > 0 } name ? name : "File";
        return uri.Host.Length > 0 ? uri.Host : "Viewer";
    }

    private void RenderActiveTab()
    {
        if (_activeTab is null) return;
        AddressBox.Text = _activeTab.Address;
        PageMessageText.Text = _activeTab.Message;
        FetchStatusText.Visibility = string.IsNullOrWhiteSpace(_activeTab.Status) ? Visibility.Collapsed : Visibility.Visible;
        FetchStatusText.Text = _activeTab.Status ?? "";
        FetchStatusText.Foreground = _activeTab.StatusIsError
            ? new SolidColorBrush(Color.FromRgb(190, 48, 48))
            : _activeTab.Status == "Fetch success"
                ? new SolidColorBrush(Color.FromRgb(34, 130, 78))
                : new SolidColorBrush(Color.FromRgb(89, 103, 123));
        UpdateNavigationControls();
    }

    private void UpdateNavigationControls()
    {
        if (_activeTab is null) return;
        BackButton.IsEnabled = _activeTab.HistoryIndex > 0;
        ForwardButton.IsEnabled = _activeTab.HistoryIndex >= 0 && _activeTab.HistoryIndex < _activeTab.History.Count - 1;
        BookmarkButton.Content = IsBookmarked(_activeTab.Address) ? "★" : "☆";
    }

    private bool IsBookmarked(string url) => _bookmarks.Any(b =>
        string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));

    private void SetTabView(ViewerTab tab, string? status, string message, bool isError = false)
    {
        tab.Status = status;
        tab.Message = message;
        tab.StatusIsError = isError;
        if (ReferenceEquals(tab, _activeTab)) RenderActiveTab();
        RenderTabStrip();
    }

    private async Task NavigateAsync(string input, bool addHistory = true)
    {
        if (_activeTab is null) return;
        if (!TryNormalizeAddress(input, out var address, out var error))
        {
            SetTabView(_activeTab, null, error);
            return;
        }

        var tab = _activeTab;
        var normalized = address!.AbsoluteUri;
        if (addHistory)
        {
            if (tab.HistoryIndex >= 0 &&
                string.Equals(tab.History[tab.HistoryIndex], normalized, StringComparison.OrdinalIgnoreCase))
                tab.Address = normalized;
            else
            {
                if (tab.HistoryIndex < tab.History.Count - 1)
                    tab.History.RemoveRange(tab.HistoryIndex + 1, tab.History.Count - tab.HistoryIndex - 1);
                tab.History.Add(normalized);
                tab.HistoryIndex = tab.History.Count - 1;
                tab.Address = normalized;
            }
        }
        else tab.Address = normalized;

        if (ReferenceEquals(tab, _activeTab)) AddressBox.Text = normalized;
        await LoadAddressContentAsync(tab, address);
        UpdateNavigationControls();
    }

    private static bool TryNormalizeAddress(string input, out Uri? address, out string error)
    {
        address = null;
        error = "Enter an address.";
        var value = input.Trim();
        if (value.Length == 0) return false;

        try
        {
            if (File.Exists(value) || Directory.Exists(value))
                value = new Uri(Path.GetFullPath(value)).AbsoluteUri;
            else if (!HasUriScheme(value))
                value = "https://" + value;

            if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
            {
                error = "That address is not valid.";
                return false;
            }

            switch (parsed.Scheme.ToLowerInvariant())
            {
                case "viewer":
                    if (!parsed.Host.Equals("newtab", StringComparison.OrdinalIgnoreCase) ||
                        parsed.AbsolutePath.Length > 1 || !string.IsNullOrEmpty(parsed.Query) ||
                        !string.IsNullOrEmpty(parsed.Fragment))
                    { error = "Unknown Viewer address."; return false; }
                    address = new Uri("viewer://newtab");
                    return true;
                case "file":
                    if (!parsed.IsFile) { error = "That local file address is not valid."; return false; }
                    address = parsed;
                    return true;
                case "http":
                case "https":
                    if (string.IsNullOrWhiteSpace(parsed.Host)) { error = "That web address is not valid."; return false; }
                    address = parsed;
                    return true;
                default:
                    error = "Supported addresses: viewer://, file://, http://, and https://.";
                    return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or NotSupportedException)
        {
            error = "That address could not be opened.";
            return false;
        }
    }

    private static bool HasUriScheme(string value)
    {
        var colon = value.IndexOf(':');
        if (colon <= 0 || !char.IsAsciiLetter(value[0])) return false;
        for (var i = 1; i < colon; i++)
            if (!char.IsAsciiLetterOrDigit(value[i]) && value[i] is not '+' and not '-' and not '.')
                return false;
        return true;
    }

    private async Task LoadAddressContentAsync(ViewerTab tab, Uri address)
    {
        tab.NavigationCancellation?.Cancel();
        tab.NavigationCancellation?.Dispose();
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        tab.NavigationCancellation = cancellation;

        if (address.Scheme == "viewer")
        {
            SetTabView(tab, null, "Placeholder");
            return;
        }
        if (address.IsFile)
        {
            SetTabView(tab, null, "No library yet");
            return;
        }
        if (address.Scheme is "http" or "https")
        {
            SetTabView(tab, "Fetching...", "No library yet");
            var succeeded = false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.UserAgent.ParseAdd("Viewer/0.1.0");
                request.Headers.Accept.ParseAdd("*/*");
                using var response = await RemoteClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                    var probe = new byte[1024];
                    _ = await stream.ReadAsync(probe.AsMemory(), cancellation.Token);
                    succeeded = true;
                }
            }
            catch (OperationCanceledException) { succeeded = false; }
            catch (HttpRequestException) { succeeded = false; }
            catch (IOException) { succeeded = false; }

            if (tab.NavigationCancellation != cancellation) return;
            SetTabView(tab, succeeded ? "Fetch success" : "Failed to fetch", "No library yet", !succeeded);
        }
    }

    private void RenderBookmarks()
    {
        BookmarkStrip.Children.Clear();
        foreach (var bookmark in _bookmarks)
        {
            var button = new Button
            {
                Content = bookmark.Title, Tag = bookmark.Url, Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(2), ToolTip = bookmark.Url, MaxWidth = 220
            };
            button.Click += async (_, _) => await NavigateAsync(bookmark.Url);
            BookmarkStrip.Children.Add(button);
        }
    }

    private static string CreateBookmarkTitle(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (uri.IsFile) return Path.GetFileName(uri.LocalPath);
        if (uri.Scheme is "http" or "https") return uri.Host;
        return "New tab";
    }

    private void ToggleBookmark()
    {
        if (_activeTab is null) return;
        var existing = _bookmarks.FirstOrDefault(b => string.Equals(b.Url, _activeTab.Address, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) _bookmarks.Remove(existing);
        else _bookmarks.Add(new Bookmark { Url = _activeTab.Address, Title = CreateBookmarkTitle(_activeTab.Address) });

        try
        {
            _bookmarkStore.Save(_bookmarks);
            RenderBookmarks();
            UpdateNavigationControls();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The bookmark could not be saved.\n\n{ex.Message}", "Viewer",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task GoBackAsync()
    {
        if (_activeTab is null || _activeTab.HistoryIndex <= 0) return;
        _activeTab.HistoryIndex--;
        await NavigateAsync(_activeTab.History[_activeTab.HistoryIndex], false);
    }

    private async Task GoForwardAsync()
    {
        if (_activeTab is null || _activeTab.HistoryIndex >= _activeTab.History.Count - 1) return;
        _activeTab.HistoryIndex++;
        await NavigateAsync(_activeTab.History[_activeTab.HistoryIndex], false);
    }

    private async Task RefreshAsync()
    {
        if (_activeTab is not null && Uri.TryCreate(_activeTab.Address, UriKind.Absolute, out var uri))
            await LoadAddressContentAsync(_activeTab, uri);
    }

    private async void GoButton_Click(object sender, RoutedEventArgs e) => await NavigateAsync(AddressBox.Text);
    private async void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await NavigateAsync(AddressBox.Text);
    }
    private void NewTabButton_Click(object sender, RoutedEventArgs e) => AddTab();
    private async void BackButton_Click(object sender, RoutedEventArgs e) => await GoBackAsync();
    private async void ForwardButton_Click(object sender, RoutedEventArgs e) => await GoForwardAsync();
    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void BookmarkButton_Click(object sender, RoutedEventArgs e) => ToggleBookmark();

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var update = new MenuItem { Header = "Check for updates..." };
        update.Click += async (_, _) => await CheckForUpdatesAsync(true);
        menu.Items.Add(update);
        var about = new MenuItem { Header = "About Viewer" };
        about.Click += (_, _) => MessageBox.Show(this,
            $"Viewer {UpdateService.CurrentVersion.ToString(3)}\nA native Windows file and web-resource viewer.\n\nNo browser engine is embedded.",
            "About Viewer", MessageBoxButton.OK, MessageBoxImage.Information);
        menu.Items.Add(about);
        MoreButton.ContextMenu = menu;
        menu.PlacementTarget = MoreButton;
        menu.IsOpen = true;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_startupUpdateCheckStarted) return;
        _startupUpdateCheckStarted = true;
        await CheckForUpdatesAsync(false);
    }

    private async Task CheckForUpdatesAsync(bool showErrors)
    {
        if (_updateInProgress) return;
        try
        {
            var update = await _updateService.CheckForUpdateAsync(CancellationToken.None);
            if (update is null)
            {
                if (showErrors) MessageBox.Show(this, "You're using the latest available version of Viewer.",
                    "Viewer updates", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var answer = MessageBox.Show(this,
                $"Viewer {update.Version} is available.\n\nCurrent version: {UpdateService.CurrentVersion.ToString(3)}\n\nDownload and install the update now?",
                "Viewer update available", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes) return;

            _updateInProgress = true;
            await _updateService.DownloadAndLaunchUpdaterAsync(update, Environment.ProcessId);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            if (showErrors) MessageBox.Show(this, $"Viewer couldn't check for or install an update.\n\n{ex.Message}",
                "Viewer updates", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _updateInProgress = false; }
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            switch (e.Key)
            {
                case Key.L: AddressBox.Focus(); AddressBox.SelectAll(); e.Handled = true; return;
                case Key.T: AddTab(); e.Handled = true; return;
                case Key.W: if (_activeTab is not null) CloseTab(_activeTab); e.Handled = true; return;
                case Key.R: await RefreshAsync(); e.Handled = true; return;
                case Key.D: ToggleBookmark(); e.Handled = true; return;
            }
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && e.Key == Key.Left)
        { await GoBackAsync(); e.Handled = true; }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && e.Key == Key.Right)
        { await GoForwardAsync(); e.Handled = true; }
    }
}
