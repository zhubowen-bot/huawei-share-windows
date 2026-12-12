using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LumiShare.App;

public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly MainWindow _window;
    private readonly Forms.ToolStripMenuItem _startup;
    private readonly DispatcherTimer _menuWatch;
    private bool _menuArmed;

    public TrayIcon(MainWindow window)
    {
        _window = window;
        _icon = new Forms.NotifyIcon
        {
            Icon = BuildIcon(),
            Text = "华为分享",
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) _window.ShowFromTray();
        };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button != Forms.MouseButtons.Right) return;
            var cursor = Forms.Cursor.Position;
            var size = _menu.GetPreferredSize(System.Drawing.Size.Empty);
            var work = Forms.Screen.FromPoint(cursor).WorkingArea;
            var x = Math.Min(cursor.X, work.Right - size.Width - 4);
            var y = cursor.Y + 8;
            if (y + size.Height > work.Bottom) y = cursor.Y - size.Height - 8;
            _menu.Show(new System.Drawing.Point(x, y));
        };
        _icon.DoubleClick += (_, _) => _window.ShowFromTray();

        _menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = false,
            Renderer = new LightRenderer(),
            BackColor = Color.White,
            ForeColor = Color.FromArgb(29, 29, 31),
            Font = new Font("Microsoft YaHei UI", 9.5f),
            Padding = new Forms.Padding(4),
        };
        var open = Item("打开华为分享", (_, _) => _window.ShowFromTray());
        var send = Item("添加文件…", (_, _) => _window.PickAndSend());
        var folder = Item("打开接收文件夹", (_, _) => AppServices.Current.OpenReceiveFolder());
        _menu.Items.Add(open);
        _menu.Items.Add(send);
        _menu.Items.Add(folder);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _startup = Item("开机自启动", (_, _) => _window.ToggleStartup());
        _menu.Items.Add(_startup);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(Item("设置", (_, _) => _window.ShowPage(2)));
        _menu.Items.Add(Item("关于", (_, _) => _window.ShowPage(3)));
        _menu.Items.Add(Item("退出", (_, _) => _window.RequestExit()));

        _menuWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _menuWatch.Tick += (_, _) =>
        {
            var buttons = Forms.Control.MouseButtons;
            if (buttons == Forms.MouseButtons.None)
            {
                _menuArmed = true;
                return;
            }
            if (!_menuArmed) return;
            if (!_menu.Bounds.Contains(Forms.Cursor.Position)) _menu.Close();
        };
        _menu.Opened += (_, _) =>
        {
            _menuArmed = false;
            _menuWatch.Start();
        };
        _menu.Closed += (_, _) => _menuWatch.Stop();

        _menu.Opening += (_, _) => Sync();
        Sync();
    }

    private static Forms.ToolStripMenuItem Item(string text, EventHandler handler)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += handler;
        return item;
    }

    private void Sync()
    {
        var s = AppServices.Current;
        _startup.Checked = Autostart.IsEnabled();
    }

    public void UpdateTooltip(string text)
    {
        try { _icon.Text = text.Length > 63 ? text[..63] : text; } catch { }
    }

    public void ShowBalloon(string title, string body)
    {
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = body;
            _icon.ShowBalloonTip(4000);
        }
        catch { }
    }

    private static Icon BuildIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                var icon = Icon.ExtractAssociatedIcon(path);
                if (icon != null) return icon;
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        try { _menuWatch.Stop(); } catch { }
        try { _icon.Visible = false; _icon.Dispose(); } catch { }
        try { _menu.Dispose(); } catch { }
    }

    private sealed class LightRenderer : Forms.ToolStripProfessionalRenderer
    {
        public LightRenderer() : base(new LightColors()) { }
        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected) return;
            using var b = new SolidBrush(Color.FromArgb(242, 242, 247));
            e.Graphics.FillRectangle(b, new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2));
        }
        protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
        {
            if (e.Item is not Forms.ToolStripMenuItem { Checked: true }) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.FromArgb(0, 122, 255), 2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            var r = e.ImageRectangle;
            if (r.Width <= 0) r = new Rectangle(6, e.Item.Height / 2 - 5, 10, 10);
            var x = r.Left + r.Width / 2f - 4;
            var y = r.Top + r.Height / 2f;
            g.DrawLines(pen, new[]
            {
                new System.Drawing.PointF(x, y), new System.Drawing.PointF(x + 3, y + 3), new System.Drawing.PointF(x + 9, y - 5),
            });
        }
    }

    private sealed class LightColors : Forms.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.White;
        public override Color ImageMarginGradientBegin => Color.White;
        public override Color ImageMarginGradientMiddle => Color.White;
        public override Color ImageMarginGradientEnd => Color.White;
        public override Color MenuBorder => Color.FromArgb(229, 229, 234);
        public override Color MenuItemBorder => Color.FromArgb(229, 229, 234);
        public override Color SeparatorDark => Color.FromArgb(229, 229, 234);
        public override Color SeparatorLight => Color.FromArgb(229, 229, 234);
        public override Color CheckBackground => Color.White;
        public override Color CheckSelectedBackground => Color.FromArgb(242, 242, 247);
    }
}
