using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace ComPortBuddy.Services;

public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly Forms.ToolStripMenuItem _alwaysOnTopItem;
    private readonly Forms.ToolStripMenuItem _toastItem;
    private readonly Forms.ToolStripMenuItem _portsHeaderItem;
    private readonly Forms.ContextMenuStrip _menu;

    public event Action? ShowOrToggleRequested;
    public event Action? RefreshRequested;
    public event Action<bool>? AlwaysOnTopToggled;
    public event Action<bool>? ToastToggled;
    public event Action<string>? CopyPortRequested;
    public event Action? ExitRequested;

    public TrayService(bool alwaysOnTop, bool showToasts)
    {
        _trayIcon = CreateUsbChipIcon();

        _menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = true
        };

        var titleItem = new Forms.ToolStripMenuItem("ComPort Buddy — Show Widget")
        {
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        titleItem.Click += (_, _) => ShowOrToggleRequested?.Invoke();
        _menu.Items.Add(titleItem);

        _menu.Items.Add(new Forms.ToolStripSeparator());

        _portsHeaderItem = new Forms.ToolStripMenuItem("Active USB Ports: None")
        {
            Enabled = false
        };
        _menu.Items.Add(_portsHeaderItem);

        _menu.Items.Add(new Forms.ToolStripSeparator());

        _alwaysOnTopItem = new Forms.ToolStripMenuItem("Always on Top (Float over Apps)")
        {
            Checked = alwaysOnTop,
            CheckOnClick = true
        };
        _alwaysOnTopItem.CheckedChanged += (_, _) => AlwaysOnTopToggled?.Invoke(_alwaysOnTopItem.Checked);
        _menu.Items.Add(_alwaysOnTopItem);

        _toastItem = new Forms.ToolStripMenuItem("Plug / Unplug Toast Notifications")
        {
            Checked = showToasts,
            CheckOnClick = true
        };
        _toastItem.CheckedChanged += (_, _) => ToastToggled?.Invoke(_toastItem.Checked);
        _menu.Items.Add(_toastItem);

        var refreshItem = new Forms.ToolStripMenuItem("Rescan COM Ports");
        refreshItem.Click += (_, _) => RefreshRequested?.Invoke();
        _menu.Items.Add(refreshItem);

        _menu.Items.Add(new Forms.ToolStripSeparator());

        var exitItem = new Forms.ToolStripMenuItem("Exit ComPort Buddy");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();
        _menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "ComPort Buddy — Desktop COM Port Monitor",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                ShowOrToggleRequested?.Invoke();
        };
    }

    public void SyncState(bool alwaysOnTop, bool showToasts, IReadOnlyList<(string Port, string Label)> usbPorts)
    {
        if (_alwaysOnTopItem.Checked != alwaysOnTop)
            _alwaysOnTopItem.Checked = alwaysOnTop;

        if (_toastItem.Checked != showToasts)
            _toastItem.Checked = showToasts;

        // Rebuild dynamic quick-copy port items right below _portsHeaderItem
        int headerIdx = _menu.Items.IndexOf(_portsHeaderItem);
        if (headerIdx >= 0)
        {
            while (headerIdx + 1 < _menu.Items.Count && _menu.Items[headerIdx + 1] is not Forms.ToolStripSeparator)
            {
                var old = _menu.Items[headerIdx + 1];
                _menu.Items.RemoveAt(headerIdx + 1);
                old.Dispose();
            }

            if (usbPorts.Count == 0)
            {
                _portsHeaderItem.Text = "USB Serial Ports: None connected";
                _notifyIcon.Text = "ComPort Buddy — No USB serial ports";
            }
            else
            {
                _portsHeaderItem.Text = $"USB Serial Ports ({usbPorts.Count}) — Click to Copy:";
                int insertAt = headerIdx + 1;
                foreach (var (port, label) in usbPorts)
                {
                    var item = new Forms.ToolStripMenuItem($"  {port}  —  {label}");
                    string capturedPort = port;
                    item.Click += (_, _) => CopyPortRequested?.Invoke(capturedPort);
                    _menu.Items.Insert(insertAt++, item);
                }

                string summary = string.Join(", ", usbPorts.Select(p => p.Port));
                string tip = $"ComPort Buddy — {summary}";
                _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
            }
        }
    }

    public static BitmapSource CreateWpfWindowIcon()
    {
        try
        {
            return new BitmapImage(new Uri("pack://application:,,,/Assets/ComPortBuddy.png", UriKind.Absolute));
        }
        catch
        {
            using var bmp = RenderIconBitmap(64);
            IntPtr hBitmap = bmp.GetHbitmap();
            try
            {
                return System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    System.Windows.Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
    }

    private static Icon CreateUsbChipIcon()
    {
        try
        {
            var asm = typeof(TrayService).Assembly;
            using var stream = asm.GetManifestResourceStream("ComPortBuddy.Assets.ComPortBuddy.ico");
            if (stream is not null)
            {
                return new Icon(stream, Forms.SystemInformation.SmallIconSize);
            }
        }
        catch
        {
            // Fall back to procedural icon if resource unavailable
        }

        using var bmp = RenderIconBitmap(32);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static Bitmap RenderIconBitmap(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        float pad = size * 0.08f;
        float box = size - pad * 2;
        float radius = size * 0.24f;

        using var bgPath = CreateRoundedRect(pad, pad, box, box, radius);
        using var bgBrush = new LinearGradientBrush(
            new PointF(0, 0),
            new PointF(size, size),
            Color.FromArgb(255, 16, 185, 129),
            Color.FromArgb(255, 15, 118, 110));
        g.FillPath(bgBrush, bgPath);

        // Draw stylized microcontroller / USB serial pins
        float chipMargin = size * 0.27f;
        float chipSize = size - chipMargin * 2;
        using var chipBrush = new SolidBrush(Color.FromArgb(245, 15, 23, 42));
        using var chipPath = CreateRoundedRect(chipMargin, chipMargin, chipSize, chipSize, size * 0.09f);
        g.FillPath(chipBrush, chipPath);

        using var pinPen = new Pen(Color.White, Math.Max(1.6f, size * 0.075f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };

        float p1 = size * 0.39f;
        float p2 = size * 0.61f;
        float out1 = size * 0.17f;
        float out2 = size * 0.83f;

        // Top & bottom pins
        g.DrawLine(pinPen, p1, out1, p1, chipMargin);
        g.DrawLine(pinPen, p2, out1, p2, chipMargin);
        g.DrawLine(pinPen, p1, chipMargin + chipSize, p1, out2);
        g.DrawLine(pinPen, p2, chipMargin + chipSize, p2, out2);
        // Left & right pins
        g.DrawLine(pinPen, out1, p1, chipMargin, p1);
        g.DrawLine(pinPen, out1, p2, chipMargin, p2);
        g.DrawLine(pinPen, chipMargin + chipSize, p1, out2, p1);
        g.DrawLine(pinPen, chipMargin + chipSize, p2, out2, p2);

        // Center active dot
        float dot = size * 0.16f;
        using var dotBrush = new SolidBrush(Color.FromArgb(255, 52, 211, 153));
        g.FillEllipse(dotBrush, (size - dot) / 2f, (size - dot) / 2f, dot, dot);

        return bmp;
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float width, float height, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _trayIcon.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);
}
