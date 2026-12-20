using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop.Dialogs;

public partial class RemoteFileBrowserDialog : Window
{
    private static readonly HashSet<string> LaunchableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".bat", ".cmd", ".exe", ".py", ".js", ".mjs", ".cjs", ".sh", ".lnk", ".vbs"
    };

    private readonly PcProfile _profile;
    private readonly RemoteServicesController _controller;
    private readonly bool _pickFolderOnly;
    private readonly CancellationTokenSource _cts = new();

    private RemoteDirectoryListing? _listing;
    private RemoteFsEntry? _selectedEntry;
    private bool _launchablesOnly;
    private bool _isLoading;
    private DateTime _lastClickTime;
    private string _lastClickPath = string.Empty;

    public string? SelectedRemotePath { get; private set; }
    public bool SelectedIsDirectory { get; private set; }

    public RemoteFileBrowserDialog(
        PcProfile profile,
        RemoteServicesController controller,
        string? initialPath,
        bool pickFolderOnly = false)
    {
        InitializeComponent();
        _profile = profile;
        _controller = controller;
        _pickFolderOnly = pickFolderOnly;

        DialogTitleText.Text = pickFolderOnly
            ? $"Choose Remote Folder — {profile.DisplayName}"
            : $"Browse Remote Scripts & Apps — {profile.DisplayName}";

        if (pickFolderOnly)
        {
            LaunchablesOnlyBtn.Visibility = Visibility.Collapsed;
            SelectBtn.Content = "Select Folder";
        }

        PathBox.Text = string.IsNullOrWhiteSpace(initialPath) ? "~" : initialPath.Trim();
        Loaded += async (_, _) => await NavigateAsync(PathBox.Text);
        Closed += (_, _) => _cts.Cancel();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget is not null)
            hs.CompositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.ApplyWindows11Backdrop(this, ThemeManager.IsDarkMode, useAcrylic: false, midnightOled: ThemeManager.IsMidnightOled);
    }

    private async Task NavigateAsync(string path)
    {
        if (_isLoading) return;
        _isLoading = true;
        LoadingText.Text = $"Loading {path}…";
        LoadingOverlay.Visibility = Visibility.Visible;
        UpBtn.IsEnabled = false;
        RefreshBtn.IsEnabled = false;

        try
        {
            var res = await _controller.BrowseRemoteDirectoryAsync(_profile, path, _cts.Token);
            if (!res.Success || res.Listing is null)
            {
                EntriesPanel.Children.Clear();
                EntriesPanel.Children.Add(new TextBlock
                {
                    Text = $"Could not load folder: {res.Message}",
                    FontSize = 11.5,
                    Foreground = GetBrush("DangerAccentBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8)
                });
                return;
            }

            _listing = res.Listing;
            _selectedEntry = null;
            PathBox.Text = _listing.DisplayPath;
            FilterBox.Clear();
            RenderQuickPlaces();
            RenderEntries();
            UpdateSelectionFooter();
            EntriesScroll.ScrollToTop();
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isLoading = false;
            LoadingOverlay.Visibility = Visibility.Collapsed;
            UpBtn.IsEnabled = !string.IsNullOrWhiteSpace(_listing?.ParentPath);
            RefreshBtn.IsEnabled = true;
        }
    }

    private void RenderQuickPlaces()
    {
        QuickPlacesPanel.Children.Clear();
        if (_listing is null) return;

        var places = new List<(string Label, string Path)>
        {
            ("Home", "~"),
            ("Desktop", "~/Desktop"),
            ("Documents", "~/Documents"),
            ("Downloads", "~/Downloads")
        };

        foreach (string drive in _listing.Drives)
        {
            string label = drive == "/" ? "/" : drive.TrimEnd('\\');
            places.Add((label, drive));
        }

        foreach (var (label, target) in places)
        {
            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["ChipButton"],
                Content = label,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 5, 4),
                FontSize = 11
            };
            string captured = target;
            btn.Click += async (_, _) => await NavigateAsync(captured);
            QuickPlacesPanel.Children.Add(btn);
        }
    }

    private void RenderEntries()
    {
        EntriesPanel.Children.Clear();
        if (_listing is null) return;

        string query = FilterBox.Text.Trim();
        var filtered = _listing.Entries.Where(e =>
        {
            if (_pickFolderOnly && !e.IsDirectory) return false;
            if (!e.IsDirectory && _launchablesOnly && !LaunchableExtensions.Contains(e.Extension)) return false;
            if (!string.IsNullOrWhiteSpace(query) && !e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }).ToList();

        if (filtered.Count == 0)
        {
            EntriesPanel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(query)
                    ? (_launchablesOnly ? "No scripts or apps in this folder (turn off 'Scripts & Apps' to view all files)." : "This folder is empty.")
                    : $"No items matching '{query}'.",
                FontSize = 11.5,
                Foreground = GetBrush("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 12, 10, 12)
            });
            return;
        }

        foreach (var entry in filtered)
            EntriesPanel.Children.Add(BuildEntryRow(entry));
    }

    private Border BuildEntryRow(RemoteFsEntry entry)
    {
        bool isSelected = _selectedEntry is not null &&
                          _selectedEntry.FullPath.Equals(entry.FullPath, StringComparison.OrdinalIgnoreCase);
        bool isLaunchable = !entry.IsDirectory && LaunchableExtensions.Contains(entry.Extension);

        var (glyph, iconBrush) = entry.IsDirectory
            ? ("\uE8B7", GetBrush("BootingAccentBrush"))
            : entry.Extension switch
            {
                ".ps1" => ("\uE756", GetBrush("ChipTextBrush")),
                ".bat" or ".cmd" or ".sh" => ("\uE756", GetBrush("BootingAccentBrush")),
                ".exe" => ("\uE74C", GetBrush("OnlineAccentBrush")),
                ".py" or ".js" or ".mjs" or ".cjs" => ("\uE943", GetBrush("SleepAccentBrush")),
                ".lnk" => ("\uE71B", GetBrush("ChipTextBrush")),
                _ => ("\uE8A5", GetBrush("TextMutedBrush"))
            };

        var row = new Border
        {
            Background = isSelected ? GetBrush("NavPillActiveBgBrush") : Brushes.Transparent,
            BorderBrush = isSelected ? GetBrush("NavPillActiveBorderBrush") : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 2),
            Cursor = Cursors.Hand
        };

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Text = glyph,
            FontSize = 13.5,
            Foreground = iconBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0)
        };
        Grid.SetColumn(icon, 0);
        g.Children.Add(icon);

        var nameText = new TextBlock
        {
            Text = entry.Name,
            FontSize = 12,
            FontWeight = entry.IsDirectory || isLaunchable ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = entry.IsDirectory || isLaunchable ? GetBrush("TextPrimaryBrush") : GetBrush("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(nameText, 1);
        g.Children.Add(nameText);

        string meta = entry.IsDirectory
            ? "Folder"
            : $"{FormatSize(entry.SizeBytes)} · {entry.Modified}";
        var metaText = new TextBlock
        {
            Text = meta,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10,
            Foreground = GetBrush("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(metaText, 2);
        g.Children.Add(metaText);

        row.Child = g;

        var captured = entry;
        row.MouseEnter += (_, _) =>
        {
            if (_selectedEntry?.FullPath != captured.FullPath)
                row.Background = GetBrush("NavPillHoverBgBrush");
        };
        row.MouseLeave += (_, _) =>
        {
            if (_selectedEntry?.FullPath != captured.FullPath)
                row.Background = Brushes.Transparent;
        };
        row.MouseLeftButtonDown += async (_, _) =>
        {
            DateTime now = DateTime.UtcNow;
            bool isDoubleClick = _lastClickPath.Equals(captured.FullPath, StringComparison.OrdinalIgnoreCase)
                                 && (now - _lastClickTime).TotalMilliseconds < 420;
            _lastClickTime = now;
            _lastClickPath = captured.FullPath;

            if (isDoubleClick)
            {
                if (captured.IsDirectory)
                {
                    await NavigateAsync(captured.FullPath);
                }
                else if (!_pickFolderOnly)
                {
                    SelectedRemotePath = captured.FullPath;
                    SelectedIsDirectory = false;
                    DialogResult = true;
                    Close();
                }
                return;
            }

            _selectedEntry = captured;
            RenderEntries();
            UpdateSelectionFooter();
        };

        return row;
    }

    private void UpdateSelectionFooter()
    {
        if (_selectedEntry is not null)
        {
            SelectionCaptionText.Text = _selectedEntry.IsDirectory ? "SELECTED FOLDER (DOUBLE-CLICK TO OPEN)" : "SELECTED FILE";
            SelectionPathText.Text = _selectedEntry.FullPath;
            SelectBtn.Content = _pickFolderOnly
                ? "Select Folder"
                : (_selectedEntry.IsDirectory ? "Use Folder & Auto-Detect" : "Select & Auto-Detect");
        }
        else if (_listing is not null)
        {
            SelectionCaptionText.Text = "CURRENT FOLDER";
            SelectionPathText.Text = _listing.DisplayPath;
            SelectBtn.Content = _pickFolderOnly ? "Select Current Folder" : "Use Current Folder";
        }
    }

    private async void OnUpClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_listing?.ParentPath))
            await NavigateAsync(_listing.ParentPath);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
        => await NavigateAsync(PathBox.Text);

    private async void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await NavigateAsync(PathBox.Text);
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => RenderEntries();

    private void OnToggleLaunchablesClick(object sender, RoutedEventArgs e)
    {
        _launchablesOnly = !_launchablesOnly;
        LaunchablesOnlyBtn.Background = _launchablesOnly ? GetBrush("NavPillActiveBgBrush") : GetBrush("SecondaryBtnFillBrush");
        LaunchablesOnlyBtn.BorderBrush = _launchablesOnly ? GetBrush("NavPillActiveBorderBrush") : GetBrush("SecondaryBtnBorderBrush");
        LaunchablesOnlyText.Foreground = _launchablesOnly ? GetBrush("ChipTextBrush") : GetBrush("TextPrimaryBrush");
        RenderEntries();
    }

    private void OnSelectClick(object sender, RoutedEventArgs e)
    {
        if (_selectedEntry is not null)
        {
            SelectedRemotePath = _selectedEntry.FullPath;
            SelectedIsDirectory = _selectedEntry.IsDirectory;
        }
        else if (_listing is not null)
        {
            SelectedRemotePath = _listing.CurrentPath;
            SelectedIsDirectory = true;
        }
        else
        {
            return;
        }

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }

    private static Brush GetBrush(string key) => (Brush)Application.Current.Resources[key];
}
