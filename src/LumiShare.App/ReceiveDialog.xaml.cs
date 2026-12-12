using System.Windows;
using System.Windows.Threading;
using LumiShare.Core.Transfer;
using Microsoft.Win32;

namespace LumiShare.App;

public partial class ReceiveDialog : Window
{
    private readonly DispatcherTimer _timer;
    private int _left = 30;
    public string SelectedFolder { get; private set; }

    public ReceiveDialog(IncomingOffer offer, string defaultFolder)
    {
        InitializeComponent();
        SelectedFolder = defaultFolder;
        FolderText.Text = defaultFolder;
        FromText.Text = string.IsNullOrEmpty(offer.KnownName)
            ? $"来自 {offer.PeerIp}"
            : $"来自 {offer.KnownName}";
        SummaryText.Text = $"{offer.FileCount} 个文件 · {FormatBytes(offer.TotalBytes)}";
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _left--;
            CountdownText.Text = $"{Math.Max(0, _left)} 秒后自动取消";
            if (_left <= 0)
            {
                _timer.Stop();
                DialogResult = false;
            }
        };
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择本次接收的保存位置" };
        if (dlg.ShowDialog(this) == true)
        {
            SelectedFolder = dlg.FolderName;
            FolderText.Text = SelectedFolder;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        DialogResult = false;
    }

    private void Root_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }

    private static string FormatBytes(long b)
    {
        if (b >= 1L << 30) return $"{b / 1073741824.0:F2} GB";
        if (b >= 1L << 20) return $"{b / 1048576.0:F1} MB";
        if (b >= 1024) return $"{b / 1024.0:F1} KB";
        return $"{b} B";
    }
}
