using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LumiShare.App;

public sealed class ToastService : IDisposable
{
    private ToastWindow? _window;
    private DispatcherTimer? _timer;

    public void Show(string title, string body)
    {
        var app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            _window ??= new ToastWindow();
            _window.SetContent(title, body);
            _window.Show();
            _window.PositionBottomRight();
            _window.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            _timer?.Stop();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
            _timer.Tick += (_, _) =>
            {
                _timer?.Stop();
                if (_window == null) return;
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220));
                fade.Completed += (_, _) => { _window?.Hide(); };
                _window.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            _timer.Start();
        });
    }

    public void Dispose()
    {
        _timer?.Stop();
        _window?.Close();
        _window = null;
    }
}

public sealed class ToastWindow : Window
{
    private readonly System.Windows.Controls.TextBlock _title;
    private readonly System.Windows.Controls.TextBlock _body;

    public ToastWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = 360;
        Height = 92;
        ResizeMode = ResizeMode.NoResize;

        var border = new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xE5, 0xE5, 0xEA)),
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF)),
            Padding = new Thickness(18, 14, 18, 14),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 24,
                ShadowDepth = 3,
                Direction = 270,
                Opacity = 0.14,
                Color = System.Windows.Media.Color.FromRgb(0x23, 0x32, 0x4A),
            },
        };
        var stack = new System.Windows.Controls.StackPanel();
        _title = new System.Windows.Controls.TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x1D, 0x1D, 0x1F)),
        };
        _body = new System.Windows.Controls.TextBlock
        {
            FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x6E, 0x6E, 0x73)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0),
        };
        stack.Children.Add(_title);
        stack.Children.Add(_body);
        border.Child = stack;
        Content = border;
    }

    public void SetContent(string title, string body)
    {
        _title.Text = title;
        _body.Text = body;
    }

    public void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 18;
        Top = area.Bottom - Height - 18;
    }
}
