using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DragEventArgs = System.Windows.DragEventArgs;
using RadioButton = System.Windows.Controls.RadioButton;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using LumiShare.Core.Configuration;
using LumiShare.Core.Network;
using Microsoft.Win32;

namespace LumiShare.App;

public sealed record StagedEntry(string Path)
{
    public string Name
    {
        get
        {
            var trimmed = Path.TrimEnd('\\', '/');
            var name = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? Path : name;
        }
    }

    public string Kind => Directory.Exists(Path) ? "文件夹" : "文件";
}

public partial class MainWindow : Window
{
    private readonly AppServices _services = AppServices.Current;
    private readonly ObservableCollection<StagedEntry> _staged = new();
    private RadioButton[] _nav = Array.Empty<RadioButton>();
    private ScrollViewer[] _pages = Array.Empty<ScrollViewer>();

    public TrayIcon? Tray { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _services;
        StageList.ItemsSource = _staged;
        _nav = new[] { NavHome, NavTransfers, NavSettings, NavAbout };
        _pages = new[] { PageHome, PageTransfers, PageSettings, PageAbout };
        NameBox.Text = _services.Settings.DisplayName;
        FolderBox.Text = _services.Settings.ReceiveDirectory;
        StartupToggle.IsChecked = Autostart.IsEnabled();
        AutoSaveToggle.IsChecked = _services.Settings.AllowAll;
        BleToggle.IsChecked = _services.Settings.EnableBle;
        FirewallText.Text = _services.FirewallOk ? "规则已就绪" : "需要添加规则";
        UpdateStageUi();
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    public void HideToTray()
    {
        Hide();
        Tray?.UpdateTooltip($"{_services.LocalName} · {_services.Status}");
    }

    public void ShowPage(int index)
    {
        if (index < 0 || index >= _pages.Length) return;
        for (var i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        if (index < _nav.Length && _nav[index].IsChecked != true) _nav[index].IsChecked = true;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.Tag is not string s) return;
        if (!int.TryParse(s, out var index)) return;
        for (var i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        if (MaximizeGlyph != null)
        {
            MaximizeGlyph.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
            RestoreGlyph.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
            MaxButton.ToolTip = maximized ? "还原" : "最大化";
            System.Windows.Automation.AutomationProperties.SetName(MaxButton, maximized ? "还原" : "最大化");
        }
        if (RootBorder != null)
        {
            RootBorder.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(18);
            RootBorder.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
        }
    }

    private void ToggleMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        var light = 0;
        DwmSetWindowAttribute(hwnd, 20, ref light, sizeof(int));
        var round = 2;
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
        try
        {
            var decoder = BitmapDecoder.Create(new Uri("pack://application:,,,/Assets/HuaweiShare.ico"),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Icon = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 32)).First();
        }
        catch { }
    }

    private const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMaxPosition.x = Math.Abs(info.rcWork.left - info.rcMonitor.left);
                mmi.ptMaxPosition.y = Math.Abs(info.rcWork.top - info.rcMonitor.top);
                mmi.ptMaxSize.x = Math.Abs(info.rcWork.right - info.rcWork.left);
                mmi.ptMaxSize.y = Math.Abs(info.rcWork.bottom - info.rcWork.top);
                mmi.ptMaxTrackSize.x = Math.Abs(info.rcMonitor.right - info.rcMonitor.left);
                mmi.ptMaxTrackSize.y = Math.Abs(info.rcMonitor.bottom - info.rcMonitor.top);
                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Close_Click(object sender, RoutedEventArgs e) => HideToTray();

    public void RequestExit() => ((App)Application.Current).ExitApp();

    // ---------------------------------------------------------------- sending

    public void PickAndSend()
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "添加要发送的文件" };
        if (dlg.ShowDialog(this) == true)
        {
            StagePaths(dlg.FileNames);
            ShowFromTray();
        }
    }

    public void StagePaths(IEnumerable<string> paths)
    {
        var added = false;
        foreach (var raw in paths)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (!File.Exists(raw) && !Directory.Exists(raw)) continue;
                var full = Path.GetFullPath(raw);
                if (_staged.Any(s => string.Equals(s.Path, full, StringComparison.OrdinalIgnoreCase))) continue;
                _staged.Add(new StagedEntry(full));
                added = true;
            }
            catch { }
        }
        if (added)
        {
            UpdateStageUi();
            ShowPage(0);
        }
    }

    private void UpdateStageUi()
    {
        var count = _staged.Count;
        StageCount.Text = $"{count} 个";
        StageHint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StageScroll.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ClearStage.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SendPeer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Peer peer }) return;
        if (_staged.Count > 0)
        {
            var paths = _staged.Select(s => s.Path).ToArray();
            _staged.Clear();
            UpdateStageUi();
            _ = _services.SendAsync(peer, paths);
            ShowPage(1);
            return;
        }

        var dlg = new OpenFileDialog { Multiselect = true, Title = $"发送到 {peer.Name}" };
        if (dlg.ShowDialog(this) != true) return;
        _ = _services.SendAsync(peer, dlg.FileNames);
        ShowPage(1);
    }

    private void ChooseFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "添加要发送的文件" };
        if (dlg.ShowDialog(this) == true) StagePaths(dlg.FileNames);
    }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "添加要发送的文件夹" };
        if (dlg.ShowDialog(this) == true) StagePaths(new[] { dlg.FolderName });
    }

    private void RemoveStaged_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StagedEntry entry }) _staged.Remove(entry);
        UpdateStageUi();
    }

    private void ClearStage_Click(object sender, RoutedEventArgs e)
    {
        _staged.Clear();
        UpdateStageUi();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e) { }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) StagePaths(files);
    }

    // ---------------------------------------------------------------- actions

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _services.ScanNow();
        _services.RefreshPeers();
    }

    public void ToggleStartup()
    {
        var next = !Autostart.IsEnabled();
        Autostart.Set(next);
        _services.Settings.StartWithWindows = next;
        _services.Settings.Save();
        StartupToggle.IsChecked = next;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => _services.OpenReceiveFolder();

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择接收文件夹" };
        if (dlg.ShowDialog(this) == true) FolderBox.Text = dlg.FolderName;
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var newName = NameBox.Text.Trim();
        if (newName.Length == 0) newName = Environment.MachineName;
        var newFolder = FolderBox.Text.Trim();
        if (newFolder.Length == 0) newFolder = _services.Settings.ReceiveDirectory;
        var folderChanged = !string.Equals(newFolder, _services.Settings.ReceiveDirectory,
            StringComparison.OrdinalIgnoreCase);
        _services.Settings.DisplayName = newName;
        _services.Settings.ReceiveDirectory = newFolder;
        _services.Settings.AlwaysDiscoverable = true;
        _services.Settings.AutoAcceptTrusted = false;
        _services.Settings.StartWithWindows = StartupToggle.IsChecked == true;
        _services.ApplySettings();
        if (folderChanged) await _services.RestartReceiverAsync();
        _services.Toast("设置已保存", "新设置立即生效");
    }

    private void StartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_services.Settings == null) return;
        var on = StartupToggle.IsChecked == true;
        Autostart.Set(on);
        _services.Settings.StartWithWindows = on;
        _services.Settings.Save();
    }

    private void AutoSaveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_services.Settings == null) return;
        _services.Settings.AllowAll = AutoSaveToggle.IsChecked == true;
        _services.Settings.AutoAcceptTrusted = false;
        _services.Settings.Save();
        _services.Receiver?.UpdatePolicy(_services.Settings.AllowAll, false);
    }

    private async void BleToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_services.Settings == null) return;
        await _services.SetBleEnabledAsync(BleToggle.IsChecked == true);
    }

    private void FirewallFix_Click(object sender, RoutedEventArgs e)
    {
        FirewallHelper.RequestElevatedFix();
        FirewallText.Text = "修复中…";
        _ = Task.Run(async () =>
        {
            await Task.Delay(4000);
            Dispatcher.BeginInvoke(() =>
            {
                _services.FirewallOk = FirewallHelper.RulesPresent();
                FirewallText.Text = _services.FirewallOk ? "规则已就绪" : "需要添加规则";
            });
        });
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDirectory}\"") { UseShellExecute = true });
        }
        catch { }
    }
}
