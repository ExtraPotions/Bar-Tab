using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BarTab;

// Optional Windows system tray icon (off by default, toggled in Settings or right-click menu).
internal sealed class TrayIcon : IDisposable
{
    public const uint CallbackMessage = 0x8010; // WM_APP + 16
    private const uint IconId = 1;

    private readonly IntPtr _ownerHwnd;
    private IntPtr _hIcon;
    private bool _added;

    public TrayIcon(IntPtr ownerHwnd) => _ownerHwnd = ownerHwnd;

    public bool IsVisible => _added;

    public void SetVisible(bool visible, bool light)
    {
        if (visible == _added) return;
        if (visible) Add(light);
        else Remove();
    }

    public void UpdateTheme(bool light)
    {
        if (!_added) return;
        IntPtr next = CreateTrayHIcon(light);
        var data = MakeData(next);
        if (Native.Shell_NotifyIconW(Native.NIM_MODIFY, ref data))
        {
            if (_hIcon != IntPtr.Zero) Native.DestroyIcon(_hIcon);
            _hIcon = next;
        }
        else if (next != IntPtr.Zero)
        {
            Native.DestroyIcon(next);
        }
    }

    public void ReAddAfterExplorerRestart(bool light)
    {
        if (!_added) return;
        _added = false;
        Add(light);
    }

    private void Add(bool light)
    {
        if (_hIcon == IntPtr.Zero) _hIcon = CreateTrayHIcon(light);
        var data = MakeData(_hIcon);
        _added = Native.Shell_NotifyIconW(Native.NIM_ADD, ref data);
    }

    private void Remove()
    {
        if (!_added) return;
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _ownerHwnd,
            uID = IconId,
        };
        Native.Shell_NotifyIconW(Native.NIM_DELETE, ref data);
        _added = false;
    }

    private NOTIFYICONDATAW MakeData(IntPtr hIcon) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _ownerHwnd,
        uID = IconId,
        uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP,
        uCallbackMessage = CallbackMessage,
        hIcon = hIcon,
        szTip = "Bar Tab",
    };

    private static IntPtr CreateTrayHIcon(bool light)
    {
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            Color bg = light ? Color.FromArgb(242, 242, 245) : Color.FromArgb(30, 30, 34);
            Color border = light ? Color.FromArgb(50, 0, 0, 0) : Color.FromArgb(55, 255, 255, 255);
            DrawingUtils.FillRoundRect(g, new RectangleF(1, 1, 30, 30), 6f, bg);
            DrawingUtils.DrawRoundRect(g, new RectangleF(1.5f, 1.5f, 29, 29), 6f, border, 1f);
            DrawingUtils.DrawAppMark(g, new RectangleF(3, 3, 26, 26), light, muted: false);
        }
        return bmp.GetHicon();
    }

    public void Dispose()
    {
        Remove();
        if (_hIcon != IntPtr.Zero)
        {
            Native.DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }
}
