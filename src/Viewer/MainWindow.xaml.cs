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
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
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

    private static readonly string ThemePreferencePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Viewer",
        "theme.txt");

    private readonly List<ViewerTab> _tabs = [];
    private readonly BookmarkStore _bookmarkStore = new();
    private readonly UpdateService _updateService = new();
    private List<Bookmark> _bookmarks = [];
    private ViewerTab? _activeTab;
    private bool _startupUpdateCheckStarted;
    private bool _updateInProgress;
    private bool _isDarkMode;
    private Bookmark? _contextBookmark;

    public MainWindow()
    {
        InitializeComponent();
        _isDarkMode = LoadDarkModePreference();
        ApplyTheme();
        InitializeMediaUi();

        _bookmarks = _bookmarkStore.Load();
        RenderBookmarks();
        AddTab();
        UpdateWindowStateButton();
    }

    private static bool LoadDarkModePreference()
    {
        try
        {
            return File.Exists(ThemePreferencePath) &&
                   string.Equals(File.ReadAllText(ThemePreferencePath).Trim(), "dark", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void SaveThemePreference()
    {
        try
        {
            var directory = Path.GetDirectoryName(ThemePreferencePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(ThemePreferencePath, _isDarkMode ? "dark" : "light");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var value = hex.TrimStart('#');
        if (value.Length != 6)
            throw new ArgumentException("Theme colors must use #RRGGBB format.", nameof(hex));

        var brush = new SolidColorBrush(Color.FromRgb(
            Convert.ToByte(value.Substring(0, 2), 16),
            Convert.ToByte(value.Substring(2, 2), 16),
            Convert.ToByte(value.Substring(4, 2), 16)));
        brush.Freeze();
        return brush;
    }

    private void ApplyTheme()
    {
        var colors = _isDarkMode
            ? new Dictionary<string, string>
            {
                ["WindowBackgroundBrush"] = "#17191E",
                ["TopBarBrush"] = "#20232A",
                ["ToolbarBrush"] = "#1C1F25",
                ["BookmarkBarBrush"] = "#1B1E24",
                ["SurfaceBrush"] = "#22262E",
                ["SurfaceBorderBrush"] = "#343B47",
                ["TextBrush"] = "#E8ECF3",
                ["MutedTextBrush"] = "#AAB4C2",
                ["ButtonBackgroundBrush"] = "#2A303A",
                ["ButtonForegroundBrush"] = "#E8ECF3",
                ["ButtonBorderBrush"] = "#3B4553",
                ["ButtonHoverBrush"] = "#343D49",
                ["ButtonPressedBrush"] = "#414C5A",
                ["TextBoxBackgroundBrush"] = "#252A33",
                ["TextBoxBorderBrush"] = "#3A4350",
                ["PopupBackgroundBrush"] = "#252A33",
                ["ActiveTabBrush"] = "#2B3039",
                ["InactiveTabBrush"] = "#22262E",
                ["ActiveTabBorderBrush"] = "#424B59",
                ["InactiveTabBorderBrush"] = "#22262E",
                ["StatusSuccessBrush"] = "#65D69A",
                ["StatusErrorBrush"] = "#FF7777",
                ["AccentBrush"] = "#78A9F5",
                ["MenuSeparatorBrush"] = "#3B4553"
            }
            : new Dictionary<string, string>
            {
                ["WindowBackgroundBrush"] = "#F3F5F8",
                ["TopBarBrush"] = "#E9EDF3",
                ["ToolbarBrush"] = "#F3F5F8",
                ["BookmarkBarBrush"] = "#FFFFFF",
                ["SurfaceBrush"] = "#FFFFFF",
                ["SurfaceBorderBrush"] = "#E1E5EC",
                ["TextBrush"] = "#252A33",
                ["MutedTextBrush"] = "#59677B",
                ["ButtonBackgroundBrush"] = "#FFFFFF",
                ["ButtonForegroundBrush"] = "#20242B",
                ["ButtonBorderBrush"] = "#D8DEE8",
                ["ButtonHoverBrush"] = "#EAF0F8",
                ["ButtonPressedBrush"] = "#DCE6F3",
                ["TextBoxBackgroundBrush"] = "#FFFFFF",
                ["TextBoxBorderBrush"] = "#D8DEE8",
                ["PopupBackgroundBrush"] = "#FFFFFF",
                ["ActiveTabBrush"] = "#FFFFFF",
                ["InactiveTabBrush"] = "#E1E7F0",
                ["ActiveTabBorderBrush"] = "#CDD6E2",
                ["InactiveTabBorderBrush"] = "#E1E7F0",
                ["StatusSuccessBrush"] = "#22824E",
                ["StatusErrorBrush"] = "#BE3030",
                ["AccentBrush"] = "#2869C7",
                ["MenuSeparatorBrush"] = "#E1E5EC"
            };

        foreach (var item in colors)
            Resources[item.Key] = CreateBrush(item.Value);

        RenderTabStrip();
        RenderBookmarks();
        RenderActiveTab();
        UpdateMenuState();
    }

    private Brush ThemeBrush(string key) => (Brush)Resources[key];

    private void ToggleDarkMode(bool enabled)
    {
        _isDarkMode = enabled;
        ApplyTheme();
        SaveThemePreference();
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
        DisposeMediaSession(tab);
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
                Content = CreateVectorIcon("M 3,3 L 13,13 M 13,3 L 3,13", 13, 13, 1.35),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(1), BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
                Foreground = ThemeBrush("TextBrush"), ToolTip = "Close tab"
            };
            if (close.Content is System.Windows.Shapes.Path closeIcon)
                closeIcon.Stroke = ThemeBrush("TextBrush");
            close.Click += (_, _) => CloseTab(tab);
            DockPanel.SetDock(close, Dock.Right);
            panel.Children.Add(close);

            var select = new Button
            {
                Content = GetTabTitle(tab), Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0), BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
                Foreground = ThemeBrush("TextBrush"), HorizontalContentAlignment = HorizontalAlignment.Left,
                MinWidth = 104, MaxWidth = 220, ToolTip = tab.Address
            };
            select.Click += (_, _) => ActivateTab(tab);
            panel.Children.Add(select);

            var active = ReferenceEquals(tab, _activeTab);
            TabStrip.Children.Add(new Border
            {
                Child = panel,
                Background = ThemeBrush(active ? "ActiveTabBrush" : "InactiveTabBrush"),
                BorderBrush = ThemeBrush(active ? "ActiveTabBorderBrush" : "InactiveTabBorderBrush"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Margin = new Thickness(2, 0, 2, 0)
            });
        }
    }

    private static string GetTabTitle(ViewerTab tab)
    {
        if (!Uri.TryCreate(tab.Address, UriKind.Absolute, out var uri)) return "Viewer";
        if (uri.Scheme == "viewer")
            return uri.Host.Equals("about", StringComparison.OrdinalIgnoreCase) ? "About Viewer" : "New tab";
        if (uri.IsFile)
            return Path.GetFileName(uri.LocalPath) is { Length: > 0 } name ? name : "File";
        return uri.Host.Length > 0 ? uri.Host : "Viewer";
    }

    private void RenderActiveTab()
    {
        if (_activeTab is null) return;

        AddressBox.Text = _activeTab.Address;
        var isAboutPage = IsAboutAddress(_activeTab.Address);
        var isMediaPage = _activeTab.MediaSession is not null;
        PageContentPanel.Visibility = isAboutPage || isMediaPage ? Visibility.Collapsed : Visibility.Visible;
        AboutPanel.Visibility = isAboutPage ? Visibility.Visible : Visibility.Collapsed;
        MediaPlayerPanel.Visibility = isMediaPage ? Visibility.Visible : Visibility.Collapsed;
        AboutVersionText.Text = $"Version {UpdateService.CurrentVersion.ToString(3)}";

        if (isMediaPage)
            UpdateMediaPlayerUi(_activeTab);

        PageMessageText.Text = _activeTab.Message;
        FetchStatusText.Visibility = string.IsNullOrWhiteSpace(_activeTab.Status) ? Visibility.Collapsed : Visibility.Visible;
        FetchStatusText.Text = _activeTab.Status ?? "";
        FetchStatusText.Foreground = _activeTab.StatusIsError
            ? ThemeBrush("StatusErrorBrush")
            : _activeTab.Status == "Fetch success"
                ? ThemeBrush("StatusSuccessBrush")
                : ThemeBrush("MutedTextBrush");
        UpdateNavigationControls();
    }

    private void UpdateNavigationControls()
    {
        if (_activeTab is null) return;
        BackButton.IsEnabled = _activeTab.HistoryIndex > 0;
        ForwardButton.IsEnabled = _activeTab.HistoryIndex >= 0 && _activeTab.HistoryIndex < _activeTab.History.Count - 1;
        var isBookmarked = IsBookmarked(_activeTab.Address);
        BookmarkIconPath.Fill = isBookmarked ? ThemeBrush("AccentBrush") : Brushes.Transparent;
        BookmarkIconPath.Stroke = ThemeBrush("TextBrush");
    }

    private bool IsBookmarked(string url) => _bookmarks.Any(b =>
        AreSameBookmarkAddress(b.Url, url));

    private static bool AreSameBookmarkAddress(string first, string second)
    {
        if (!Uri.TryCreate(first, UriKind.Absolute, out var left) ||
            !Uri.TryCreate(second, UriKind.Absolute, out var right))
            return string.Equals(first.Trim(), second.Trim(), StringComparison.Ordinal);

        if (left.IsFile && right.IsFile)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(left.LocalPath),
                    Path.GetFullPath(right.LocalPath),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        if (!string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase) ||
            left.Port != right.Port ||
            !string.Equals(left.UserInfo, right.UserInfo, StringComparison.Ordinal))
            return false;

        var leftPath = left.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, UriFormat.SafeUnescaped);
        var rightPath = right.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, UriFormat.SafeUnescaped);
        return string.Equals(leftPath, rightPath, StringComparison.Ordinal);
    }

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
        if (ReferenceEquals(tab, _activeTab))
            RenderActiveTab();
        UpdateNavigationControls();
        RenderTabStrip();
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
                    var route = parsed.Host.ToLowerInvariant();
                    if ((route != "newtab" && route != "about") ||
                        parsed.AbsolutePath.Length > 1 || !string.IsNullOrEmpty(parsed.Query) ||
                        !string.IsNullOrEmpty(parsed.Fragment))
                    {
                        error = "Unknown Viewer address.";
                        return false;
                    }
                    address = new Uri($"viewer://{route}");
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
        DisposeMediaSession(tab);
        tab.NavigationCancellation?.Cancel();
        tab.NavigationCancellation?.Dispose();
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        tab.NavigationCancellation = cancellation;

        if (address.Scheme == "viewer")
        {
            SetTabView(tab, null, IsAboutAddress(address.AbsoluteUri) ? string.Empty : "Placeholder");
            return;
        }
        if (address.IsFile)
        {
            if (MediaPlaybackSession.IsSupportedMediaFile(address.LocalPath))
            {
                OpenMediaFile(tab, address.LocalPath);
                return;
            }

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
                Content = bookmark.Title, Tag = bookmark, Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(2), ToolTip = bookmark.Url, MaxWidth = 220
            };
            button.Click += async (_, _) => await NavigateAsync(bookmark.Url);
            button.PreviewMouseRightButtonUp += BookmarkButton_PreviewMouseRightButtonUp;
            BookmarkStrip.Children.Add(button);
        }

        BookmarkBarBorder.Visibility = _bookmarks.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void BookmarkButton_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button { Tag: Bookmark bookmark })
            return;

        _contextBookmark = bookmark;
        BookmarkContextPopup.IsOpen = true;
        e.Handled = true;
    }

    private void DeleteBookmarkMenuButton_Click(object sender, RoutedEventArgs e)
    {
        BookmarkContextPopup.IsOpen = false;
        if (_contextBookmark is null)
            return;

        _bookmarks.Remove(_contextBookmark);
        _contextBookmark = null;

        try
        {
            _bookmarkStore.Save(_bookmarks);
            RenderBookmarks();
            UpdateNavigationControls();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The bookmark could not be deleted.\\n\\n{ex.Message}", "Viewer",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static System.Windows.Shapes.Path CreateVectorIcon(
        string geometry,
        double width,
        double height,
        double strokeThickness)
    {
        return new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            Width = width,
            Height = height,
            Stretch = Stretch.Uniform,
            Stroke = Brushes.Gray,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
    }

    private static bool IsAboutAddress(string address)
    {
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
               uri.Scheme.Equals("viewer", StringComparison.OrdinalIgnoreCase) &&
               uri.Host.Equals("about", StringComparison.OrdinalIgnoreCase);
    }

    private static string CreateBookmarkTitle(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (uri.IsFile) return Path.GetFileName(uri.LocalPath);
        if (uri.Scheme is "http" or "https") return uri.Host;
        return uri.Host.Equals("about", StringComparison.OrdinalIgnoreCase) ? "About Viewer" : "New tab";
    }

    private void ToggleBookmark()
    {
        if (_activeTab is null) return;
        var existing = _bookmarks.FirstOrDefault(b => AreSameBookmarkAddress(b.Url, _activeTab.Address));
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
        UpdateMenuState();
        MoreMenuPopup.IsOpen = !MoreMenuPopup.IsOpen;
        e.Handled = true;
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (BookmarkContextPopup.IsOpen && !BookmarkContextPopup.IsMouseOver)
            BookmarkContextPopup.IsOpen = false;

        if (!MoreMenuPopup.IsOpen || MoreButton.IsMouseOver)
            return;

        MoreMenuPopup.IsOpen = false;
    }

    private void UpdateMenuState()
    {
        if (DarkModeCheckIcon is not null)
            DarkModeCheckIcon.Visibility = _isDarkMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void UpdateMenuButton_Click(object sender, RoutedEventArgs e)
    {
        MoreMenuPopup.IsOpen = false;
        await CheckForUpdatesAsync(true);
    }

    private void DarkModeMenuButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleDarkMode(!_isDarkMode);
        UpdateMenuState();
    }

    private async void AboutMenuButton_Click(object sender, RoutedEventArgs e)
    {
        MoreMenuPopup.IsOpen = false;
        AddTab();
        await NavigateAsync("viewer://about");
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateWindowStateButton();
    }

    private void CloseWindowButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e) => UpdateWindowStateButton();

    private void UpdateWindowStateButton()
    {
        if (MaximizeButton is null) return;
        MaximizeIconPath.Data = Geometry.Parse(
            WindowState == WindowState.Maximized
                ? "M 6,2 L 14,2 L 14,10 M 2,6 L 10,6 L 10,14 L 2,14 Z"
                : "M 2,2 L 14,2 L 14,14 L 2,14 Z");
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
    }

    private void TabBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
            return;

        var source = e.OriginalSource as DependencyObject;
        if (FindVisualAncestor<Button>(source) is not null ||
            FindVisualAncestor<ScrollBar>(source) is not null)
            return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            UpdateWindowStateButton();
            e.Handled = true;
            return;
        }

        try
        {
            DragMove();
            e.Handled = true;
        }
        catch (InvalidOperationException) { }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            if (current is Visual || current is Visual3D)
                current = VisualTreeHelper.GetParent(current);
            else
                current = LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
            e.Effects = DragDropEffects.Copy;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths)
            return;

        var paths = droppedPaths
            .Where(path => File.Exists(path) || Directory.Exists(path))
            .ToArray();
        if (paths.Length == 0) return;

        for (var index = 0; index < paths.Length; index++)
        {
            if (index > 0) AddTab();
            await NavigateAsync(paths[index]);
        }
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
