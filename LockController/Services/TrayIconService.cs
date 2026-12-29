using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace LockController.Services;

public sealed class TrayIconService : IDisposable
{
    private const int MaxNotifyIconTooltipLength = 63;

    private readonly Forms.NotifyIcon notifyIcon;
    private readonly Forms.ContextMenuStrip contextMenu;
    private readonly Drawing.Icon trayIcon;
    private int disposed;

    public TrayIconService(Action onOpenRequested, Action onExitRequested)
    {
        ArgumentNullException.ThrowIfNull(onOpenRequested);
        ArgumentNullException.ThrowIfNull(onExitRequested);

        trayIcon = CreatePadlockIcon();

        contextMenu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("Open Dashboard");
        openItem.Click += (_, _) => onOpenRequested();
        var exitItem = new Forms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => onExitRequested();
        contextMenu.Items.Add(openItem);
        contextMenu.Items.Add(new Forms.ToolStripSeparator());
        contextMenu.Items.Add(exitItem);

        notifyIcon = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "FocusLock",
            ContextMenuStrip = contextMenu,
            Visible = true
        };
        notifyIcon.DoubleClick += (_, _) => onOpenRequested();
    }

    public void UpdateTooltip(string text)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var sanitized = string.IsNullOrWhiteSpace(text) ? "FocusLock" : text.Trim();
        if (sanitized.Length > MaxNotifyIconTooltipLength)
            sanitized = sanitized[..(MaxNotifyIconTooltipLength - 1)] + "…";
        notifyIcon.Text = sanitized;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        notifyIcon.Visible = false;
        notifyIcon.Dispose();
        contextMenu.Dispose();
        trayIcon.Dispose();
    }

    private static Drawing.Icon CreatePadlockIcon()
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 79, 70, 229)); // Indigo 600
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var shacklePen = new Drawing.Pen(Drawing.Color.White, 2.6f);
            g.DrawArc(shacklePen, 10, 7, 12, 12, 180, 180);
            g.DrawLine(shacklePen, 10, 13, 10, 16);
            g.DrawLine(shacklePen, 22, 13, 22, 16);

            using var bodyBrush = new Drawing.SolidBrush(Drawing.Color.White);
            g.FillRectangle(bodyBrush, 8, 15, 16, 11);

            using var keyholeBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 79, 70, 229));
            g.FillEllipse(keyholeBrush, 14, 18, 4, 4);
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
