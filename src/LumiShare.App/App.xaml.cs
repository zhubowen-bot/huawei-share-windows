using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using Application = System.Windows.Application;


namespace LumiShare.App;

public partial class App : Application
{
    private SingleInstance? _single;
    private TrayIcon? _tray;
    private ToastService? _toast;
    private bool _exiting;

    private async void OnStartup(object sender, StartupEventArgs e)
    {
        var args = e.Args;
        if (args.Contains("--firewall-elevated", StringComparer.OrdinalIgnoreCase))
        {
            var code = FirewallHelper.ApplyRules();
            Shutdown(code);
            return;
        }

        _single = new SingleInstance("LumiShare.SingleInstance", "LumiShare.Pipe", OnSecondInstance);
        if (!_single.IsFirst)
        {
            _single.Forward(args);
            Shutdown(0);
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            try { AppServices.Current.Log($"[崩溃] {ev.ExceptionObject}"); } catch { }
        };
        DispatcherUnhandledException += (_, ev) =>
        {
            try { AppServices.Current.Log($"[异常] {ev.Exception}"); } catch { }
            ev.Handled = true;
        };

        try
        {
            await AppServices.Current.InitializeAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"华为分享启动失败：\n{ex.Message}", "华为分享", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        _tray = new TrayIcon(window);
        _toast = new ToastService();
        AppServices.Current.ToastRequested += (title, body) =>
        {
            if (AppServices.Current.Settings.ShowNotifications)
                _toast.Show(title, body);
            _tray?.ShowBalloon(title, body);
        };
        window.Tray = _tray;

        var minimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!minimized) window.Show();
        else window.HideToTray();

        var sendIndex = Array.FindIndex(args, a => a.Equals("--send", StringComparison.OrdinalIgnoreCase));
        if (sendIndex >= 0 && sendIndex + 1 < args.Length)
        {
            window.ShowFromTray();
            window.StagePaths(ExtractSendPaths(args, sendIndex));
        }
    }

    private void OnSecondInstance(string[] args)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var window = MainWindow as MainWindow;
            window?.ShowFromTray();
            var idx = Array.FindIndex(args, a => a.Equals("--send", StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx + 1 < args.Length)
                window?.StagePaths(ExtractSendPaths(args, idx));
        });
    }

    // Paths after --send. The "发送到" (SendTo) shortcut relies on Explorer
    // appending dropped files to the command line; depending on how it quotes,
    // a path containing spaces can arrive split into several tokens. Greedily
    // re-join tokens with spaces until the accumulated path actually exists,
    // so both quoted and unquoted arrivals stage correctly. StagePaths itself
    // re-validates existence before staging anything.
    private static string[] ExtractSendPaths(string[] args, int sendIndex)
    {
        var raw = args.Skip(sendIndex + 1).Where(a => !a.StartsWith("--")).ToArray();
        var result = new List<string>();
        string? current = null;
        foreach (var token in raw)
        {
            current = current == null ? token : current + " " + token;
            if (File.Exists(current) || Directory.Exists(current))
            {
                result.Add(current);
                current = null;
            }
        }

        if (current != null)
            result.Add(current);

        return result.ToArray();
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try { AppServices.Current.Shutdown(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _toast?.Dispose(); } catch { }
        try { _single?.Dispose(); } catch { }
        Shutdown(0);
    }

    private void OnExit(object sender, ExitEventArgs e)
    {
    }
}

public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly Action<string[]> _onMessage;
    private readonly CancellationTokenSource _cts = new();
    public bool IsFirst { get; }

    public SingleInstance(string mutexName, string pipeName, Action<string[]> onMessage)
    {
        _pipeName = pipeName;
        _onMessage = onMessage;
        _mutex = new Mutex(true, "Local\\" + mutexName, out var created);
        IsFirst = created;
        if (created) _ = Task.Run(ServerLoop);
    }

    public void Forward(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(1200);
            using var writer = new StreamWriter(client, Encoding.UTF8);
            writer.WriteLine(string.Join('\u001f', args));
            writer.Flush();
        }
        catch { }
    }

    private async Task ServerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_cts.Token);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var line = await reader.ReadLineAsync();
                if (!string.IsNullOrEmpty(line))
                    _onMessage(line.Split('\u001f'));
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(300); }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _mutex.ReleaseMutex(); } catch { }
        try { _mutex.Dispose(); } catch { }
        _cts.Dispose();
    }
}
