using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OmenTuner.Config;

namespace OmenTuner.Ui;

/// <summary>
/// Tray presence: an icon that renders the current metric as text, plus a menu
/// for switching fan mode without opening the window.
/// </summary>
public sealed class TrayController : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    private readonly NotifyIcon _notify;
    private readonly ToolStripMenuItem _autoItem;
    private readonly ToolStripMenuItem _curveItem;
    private readonly ToolStripMenuItem _manualItem;
    private readonly ToolStripMenuItem _maxItem;

    private Icon? _currentIcon;
    private string _lastText = "";
    private Color _lastColor = Color.White;
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? ExitRequested;
    public event Action<FanMode>? ModeRequested;

    public TrayController()
    {
        var menu = new ContextMenuStrip
        {
            BackColor = Color.FromArgb(28, 32, 42),
            ForeColor = Color.FromArgb(230, 232, 238),
            RenderMode = ToolStripRenderMode.Professional,
            Renderer = new ToolStripProfessionalRenderer(new DarkColours()),
            ShowImageMargin = false,
        };

        var showItem = new ToolStripMenuItem("Открыть OmenTuner", null, (_, _) => ShowRequested?.Invoke())
        {
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
        };

        _autoItem = new ToolStripMenuItem("Авто (BIOS)", null, (_, _) => ModeRequested?.Invoke(FanMode.Auto));
        _curveItem = new ToolStripMenuItem("Кривая", null, (_, _) => ModeRequested?.Invoke(FanMode.Curve));
        _manualItem = new ToolStripMenuItem("Ручной", null, (_, _) => ModeRequested?.Invoke(FanMode.Manual));
        _maxItem = new ToolStripMenuItem("Максимум", null, (_, _) => ModeRequested?.Invoke(FanMode.Max));

        menu.Items.Add(showItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoItem);
        menu.Items.Add(_curveItem);
        menu.Items.Add(_manualItem);
        menu.Items.Add(_maxItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitRequested?.Invoke()));

        _notify = new NotifyIcon
        {
            Visible = true,
            Text = "OmenTuner",
            ContextMenuStrip = menu,
            Icon = LoadApplicationIcon(),
        };

        _notify.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    /// <summary>Redraws the icon only when the displayed text or colour actually changes.</summary>
    public void Update(string text, Color colour, string tooltip)
    {
        if (_disposed) return;

        if (text != _lastText || colour != _lastColor)
        {
            _lastText = text;
            _lastColor = colour;

            var fresh = RenderIcon(text, colour);
            var previous = _currentIcon;
            _currentIcon = fresh;
            _notify.Icon = fresh;
            previous?.Dispose();
        }

        // The shell truncates anything past 63 characters.
        _notify.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    public void SetMode(FanMode mode)
    {
        _autoItem.Checked = mode == FanMode.Auto;
        _curveItem.Checked = mode == FanMode.Curve;
        _manualItem.Checked = mode == FanMode.Manual;
        _maxItem.Checked = mode == FanMode.Max;
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed) return;
        _notify.BalloonTipTitle = title;
        _notify.BalloonTipText = message;
        _notify.ShowBalloonTip(5000);
    }

    /// <summary>The app's own icon, shown for the moment before the first reading arrives.</summary>
    private static Icon LoadApplicationIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } path)
                return Icon.ExtractAssociatedIcon(path) ?? SystemIcons.Application;
        }
        catch
        {
            // Fall through to the stock icon.
        }
        return SystemIcons.Application;
    }

    private static Icon RenderIcon(string text, Color colour)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            using (var bg = new SolidBrush(Color.FromArgb(215, 16, 18, 24)))
            using (var path = RoundedRect(new Rectangle(0, 0, 31, 31), 7))
                g.FillPath(bg, path);

            float emSize = text.Length >= 3 ? 15f : 20f;
            using var font = new Font("Segoe UI", emSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(colour);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
            };

            g.DrawString(text, font, brush, new RectangleF(0, 0, 32, 33), format);
        }

        IntPtr handle = bmp.GetHicon();
        try
        {
            // FromHandle does not take ownership, so clone before releasing the handle.
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _notify.Visible = false;
        _notify.Dispose();
        _currentIcon?.Dispose();
    }

    private sealed class DarkColours : ProfessionalColorTable
    {
        private static readonly Color Surface = Color.FromArgb(28, 32, 42);
        private static readonly Color Highlight = Color.FromArgb(52, 58, 74);
        private static readonly Color Edge = Color.FromArgb(48, 54, 68);

        public override Color ToolStripDropDownBackground => Surface;
        public override Color MenuItemSelected => Highlight;
        public override Color MenuItemSelectedGradientBegin => Highlight;
        public override Color MenuItemSelectedGradientEnd => Highlight;
        public override Color MenuItemBorder => Highlight;
        public override Color MenuBorder => Edge;
        public override Color ImageMarginGradientBegin => Surface;
        public override Color ImageMarginGradientMiddle => Surface;
        public override Color ImageMarginGradientEnd => Surface;
        public override Color SeparatorDark => Edge;
        public override Color SeparatorLight => Edge;
        public override Color CheckBackground => Highlight;
        public override Color CheckSelectedBackground => Highlight;
    }
}
