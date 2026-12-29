using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace FocusLock.Companion.Services;

public interface ITrayService : IDisposable
{
    void UpdateTooltip(string text);
    void ShowNotification(string title, string message, bool isUrgent = false);
}

public sealed class TrayService : ITrayService
{
    public const int MaxTooltipLength = 63;

    private readonly Forms.NotifyIcon notifyIcon;
    private readonly Forms.ContextMenuStrip contextMenu;
    private readonly Drawing.Icon trayIcon;
    private int disposed;

    public TrayService(Action onOpenRequested, Action onExitRequested)
    {
        ArgumentNullException.ThrowIfNull(onOpenRequested);
        ArgumentNullException.ThrowIfNull(onExitRequested);

        trayIcon = CreateShieldIcon();

        contextMenu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("Open FocusLock Companion");
        openItem.Click += (_, _) => onOpenRequested();
        var exitItem = new Forms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => onExitRequested();
        contextMenu.Items.Add(openItem);
        contextMenu.Items.Add(new Forms.ToolStripSeparator());
        contextMenu.Items.Add(exitItem);

        notifyIcon = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "FocusLock Companion",
            ContextMenuStrip = contextMenu,
            Visible = true
        };
        notifyIcon.DoubleClick += (_, _) => onOpenRequested();
        notifyIcon.BalloonTipClicked += (_, _) => onOpenRequested();
    }

    public static string SanitizeTooltip(string? text)
    {
        var sanitized = string.IsNullOrWhiteSpace(text) ? "FocusLock Companion" : text.Trim();
        if (sanitized.Length > MaxTooltipLength)
            sanitized = sanitized[..(MaxTooltipLength - 1)] + "…";
        return sanitized;
    }

    public void UpdateTooltip(string text)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        notifyIcon.Text = SanitizeTooltip(text);
    }

    public void ShowNotification(string title, string message, bool isUrgent = false)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var safeTitle = string.IsNullOrWhiteSpace(title) ? "FocusLock Companion" : title.Trim();
        var safeMessage = string.IsNullOrWhiteSpace(message) ? "FocusLock update." : message.Trim();
        notifyIcon.ShowBalloonTip(
            5000,
            safeTitle,
            safeMessage,
            isUrgent ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        notifyIcon.Visible = false;
        notifyIcon.Dispose();
        contextMenu.Dispose();
        trayIcon.Dispose();
    }

    private static Drawing.Icon CreateShieldIcon()
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 6, 182, 212)); // Cyan 500
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var shieldPath = new Drawing.Drawing2D.GraphicsPath();
            shieldPath.AddPolygon([
                new Drawing.PointF(16f, 6f),
                new Drawing.PointF(24f, 9.5f),
                new Drawing.PointF(23.2f, 18.2f),
                new Drawing.PointF(16f, 25.5f),
                new Drawing.PointF(8.8f, 18.2f),
                new Drawing.PointF(8f, 9.5f)
            ]);
            using var shieldBrush = new Drawing.SolidBrush(Drawing.Color.White);
            g.FillPath(shieldBrush, shieldPath);

            using var checkPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 5, 150, 105), 2.5f)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round,
                LineJoin = Drawing.Drawing2D.LineJoin.Round
            };
            g.DrawLines(checkPen, [
                new Drawing.PointF(12.2f, 16.0f),
                new Drawing.PointF(15.0f, 18.8f),
                new Drawing.PointF(20.2f, 13.0f)
            ]);
        }

        var hIcon = bitmap.GetHicon();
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
