using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace WinForge.Core.Platform;

/// <summary>Icono de la bandeja del sistema (NotifyIcon). Doble clic o "Abrir" restauran la ventana.</summary>
public sealed class TrayIcon : IDisposable
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _openItem;
    private readonly Forms.ToolStripMenuItem _exitItem;
    private readonly Drawing.Icon _drawnIcon;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public TrayIcon()
    {
        _drawnIcon = LoadExeIcon() ?? CreateIcon();

        _openItem = new Forms.ToolStripMenuItem { Font = new Drawing.Font(Forms.SystemInformation.MenuFont, Drawing.FontStyle.Bold) };
        _openItem.Click += (_, _) => OpenRequested?.Invoke();

        _exitItem = new Forms.ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _icon = new Forms.NotifyIcon
        {
            Icon = _drawnIcon,
            ContextMenuStrip = menu,
            Visible = true,
            Text = "VGC Optimizer",
        };

        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                OpenRequested?.Invoke();
        };
    }

    /// <summary>Usa el mismo icono del .exe (app.ico) para que la bandeja y el escritorio coincidan.</summary>
    private static Drawing.Icon? LoadExeIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            return path is null ? null : Drawing.Icon.ExtractAssociatedIcon(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Muestra un globo informativo junto al icono (p. ej. "VGC Optimizer sigue en segundo plano").</summary>
    public void ShowHint(string title, string text) =>
        _icon.ShowBalloonTip(4000, title, text, Forms.ToolTipIcon.Info);

    /// <summary>Actualiza los textos del menú y el tooltip (se llama al cambiar de idioma o de estado).</summary>
    public void SetTexts(string open, string exit, string tooltip)
    {
        _openItem.Text = open;
        _exitItem.Text = exit;
        _icon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip; // límite de NotifyIcon.Text
    }

    /// <summary>Icono violeta con una "W": se dibuja en tiempo de ejecución, sin archivos de recursos.</summary>
    private static Drawing.Icon CreateIcon()
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Drawing.Color.Transparent);

            using var background = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x7C, 0x3A, 0xED));
            g.FillEllipse(background, 1, 1, 30, 30);

            using var font = new Drawing.Font("Segoe UI", 16, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var format = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
            g.DrawString("W", font, Drawing.Brushes.White, new Drawing.RectangleF(0, 1, 32, 32), format);
        }

        var handle = bitmap.GetHicon();
        try
        {
            return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _drawnIcon.Dispose();
    }
}
