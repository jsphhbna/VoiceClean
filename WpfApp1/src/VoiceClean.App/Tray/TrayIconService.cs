using System.Runtime.InteropServices;
using VoiceClean.Core.Routing;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace VoiceClean.App.Tray;

public enum TrayBadgeState
{
    Off,
    Active,
    Warning,
}

/// <summary>
/// Isolates System.Windows.Forms.NotifyIcon inside a single class so WPF namespaces
/// stay completely clean everywhere else in VoiceClean.App.
/// </summary>
public sealed partial class TrayIconService : IDisposable
{
    private WinForms.NotifyIcon? _notifyIcon;
    private WinForms.ContextMenuStrip? _menu;
    private WinForms.ToolStripMenuItem? _toggleItem;
    private WinForms.ToolStripMenuItem? _denoiseItem;
    private WinForms.ToolStripMenuItem? _boostItem;
    private WinForms.ToolStripMenuItem? _callsOnlyItem;
    private WinForms.ToolStripMenuItem? _allOutputItem;
    private Drawing.Icon? _iconOff;
    private Drawing.Icon? _iconActive;
    private Drawing.Icon? _iconWarning;
    private bool _disposed;

    public event Action? ToggleMasterRequested;
    public event Action? ToggleAiDenoiseRequested;
    public event Action? ToggleVoiceBoostRequested;
    public event Action<OutputRoutingMode>? SetOutputModeRequested;
    public event Action? OpenWindowRequested;
    public event Action? ExitRequested;

    public bool IsInitialized => _notifyIcon is not null;

    public void Initialize(string tooltipText)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_notifyIcon is not null)
        {
            return;
        }

        _iconOff = CreateStatusIcon(Drawing.Color.FromArgb(100, 112, 130), Drawing.Color.FromArgb(20, 24, 32));
        _iconActive = TryLoadEmbeddedAppIcon() ?? CreateStatusIcon(Drawing.Color.FromArgb(20, 227, 194), Drawing.Color.FromArgb(14, 46, 43));
        _iconWarning = CreateStatusIcon(Drawing.Color.FromArgb(245, 158, 11), Drawing.Color.FromArgb(46, 33, 12));

        _toggleItem = new WinForms.ToolStripMenuItem("Turn ON", null, (_, _) => ToggleMasterRequested?.Invoke());
        _denoiseItem = new WinForms.ToolStripMenuItem("Noise Removal", null, (_, _) => ToggleAiDenoiseRequested?.Invoke());
        _boostItem = new WinForms.ToolStripMenuItem("Volume Boost", null, (_, _) => ToggleVoiceBoostRequested?.Invoke());
        _callsOnlyItem = new WinForms.ToolStripMenuItem("Calls Only (Recommended)", null, (_, _) => SetOutputModeRequested?.Invoke(OutputRoutingMode.CallsOnly));
        _allOutputItem = new WinForms.ToolStripMenuItem("Force All Output", null, (_, _) => SetOutputModeRequested?.Invoke(OutputRoutingMode.ForceAllOutput));
        var openItem = new WinForms.ToolStripMenuItem("Open VoiceClean", null, (_, _) => OpenWindowRequested?.Invoke());
        var exitItem = new WinForms.ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke());

        _menu = new WinForms.ContextMenuStrip
        {
            Renderer = new ObsidianMenuRenderer(),
            ShowImageMargin = true,
            ForeColor = Drawing.Color.FromArgb(243, 245, 248),
            BackColor = Drawing.Color.FromArgb(22, 27, 36),
        };
        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_denoiseItem);
        _menu.Items.Add(_boostItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_callsOnlyItem);
        _menu.Items.Add(_allOutputItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(openItem);
        _menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Text = Truncate(tooltipText),
            Icon = _iconOff,
            ContextMenuStrip = _menu,
            Visible = true,
        };

        _notifyIcon.DoubleClick += (_, _) => OpenWindowRequested?.Invoke();
    }

    public void UpdateState(
        bool isActive,
        OutputRoutingMode outputMode,
        TrayBadgeState badge,
        string tooltipText,
        bool aiDenoiseEnabled = true,
        bool voiceBoostEnabled = true)
    {
        if (_disposed || _notifyIcon is null)
        {
            return;
        }

        _notifyIcon.Text = Truncate(tooltipText);
        _notifyIcon.Icon = badge switch
        {
            TrayBadgeState.Active => _iconActive ?? Drawing.SystemIcons.Application,
            TrayBadgeState.Warning => _iconWarning ?? Drawing.SystemIcons.Warning,
            _ => _iconOff ?? Drawing.SystemIcons.Application,
        };

        if (_toggleItem is not null)
        {
            _toggleItem.Text = isActive ? "Turn OFF" : "Turn ON";
        }

        if (_denoiseItem is not null)
        {
            _denoiseItem.Checked = aiDenoiseEnabled;
        }

        if (_boostItem is not null)
        {
            _boostItem.Checked = voiceBoostEnabled;
        }

        if (_callsOnlyItem is not null && _allOutputItem is not null)
        {
            _callsOnlyItem.Checked = outputMode == OutputRoutingMode.CallsOnly;
            _allOutputItem.Checked = outputMode == OutputRoutingMode.ForceAllOutput;
        }
    }

    public void ShowBalloon(string title, string message, int timeoutMs = 2500)
    {
        if (_disposed || _notifyIcon is null)
        {
            return;
        }

        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.ShowBalloonTip(timeoutMs);
    }

    private static string Truncate(string text) => text.Length > 63 ? text[..63] : text;

    private static Drawing.Icon? TryLoadEmbeddedAppIcon()
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/VoiceClean.ico"));
            if (res?.Stream is null)
            {
                return null;
            }

            using var stream = res.Stream;
            using var raw = new Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize);
            return (Drawing.Icon)raw.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static Drawing.Icon CreateStatusIcon(Drawing.Color accent, Drawing.Color bg)
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            // Obsidian rounded-square tile with crisp 3-bar waveform mark
            using var path = new Drawing.Drawing2D.GraphicsPath();
            const int r = 8;
            path.AddArc(1, 1, r * 2, r * 2, 180, 90);
            path.AddArc(31 - (r * 2), 1, r * 2, r * 2, 270, 90);
            path.AddArc(31 - (r * 2), 31 - (r * 2), r * 2, r * 2, 0, 90);
            path.AddArc(1, 31 - (r * 2), r * 2, r * 2, 90, 90);
            path.CloseFigure();

            using var bgBrush = new Drawing.SolidBrush(bg);
            g.FillPath(bgBrush, path);
            using var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(140, accent), 2f);
            g.DrawPath(borderPen, path);

            using var barPen = new Drawing.Pen(accent, 3.2f)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round,
            };
            g.DrawLine(barPen, 9, 13, 9, 19);
            g.DrawLine(barPen, 16, 7, 16, 25);
            g.DrawLine(barPen, 23, 12, 23, 20);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)temp.Clone();
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    private sealed class ObsidianMenuRenderer() : WinForms.ToolStripProfessionalRenderer(new ObsidianColorTable())
    {
        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Drawing.Color.FromArgb(243, 245, 248);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(WinForms.ToolStripItemImageRenderEventArgs e)
        {
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(20, 227, 194), 2f)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round,
            };
            e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var rc = e.ImageRectangle;
            e.Graphics.DrawLine(pen, rc.Left + 3, rc.Top + (rc.Height / 2), rc.Left + 6, rc.Bottom - 4);
            e.Graphics.DrawLine(pen, rc.Left + 6, rc.Bottom - 4, rc.Right - 3, rc.Top + 4);
        }
    }

    private sealed class ObsidianColorTable : WinForms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Bg = Drawing.Color.FromArgb(22, 27, 36);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(36, 44, 58);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(46, 56, 72);

        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color MenuItemBorder => Drawing.Color.Transparent;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color ToolStripDropDownBackground => Bg;
        public override Drawing.Color ImageMarginGradientBegin => Bg;
        public override Drawing.Color ImageMarginGradientMiddle => Bg;
        public override Drawing.Color ImageMarginGradientEnd => Bg;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Bg;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _menu?.Dispose();
        _menu = null;
        _iconOff?.Dispose();
        _iconActive?.Dispose();
        _iconWarning?.Dispose();
    }
}
