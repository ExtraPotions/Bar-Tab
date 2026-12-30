using System.Runtime.InteropServices;

namespace BarTab;

// Optional Windows system tray icon (off by default, toggled in Settings or right-click menu).
internal sealed class TrayIcon : IDisposable
{
    public const uint CallbackMessage = 0x8010; // WM_APP + 16
    private const uint IconId = 1;
    private const int AppIconResource = 32512; // the icon group ApplicationIcon (assets/BarTab.ico) gets in the exe

    private readonly IntPtr _ownerHwnd;
    private IntPtr _hIcon;
    private bool _added;

    public TrayIcon(IntPtr ownerHwnd) => _ownerHwnd = ownerHwnd;

    public bool IsVisible => _added;

    public void SetVisible(bool visible)
    {
        if (visible == _added) return;
        if (visible) Add();
        else Remove();
    }

    // Where Windows shows the icon, or the overflow arrow while it is hidden there.
    public bool TryGetRect(out RECT rect)
    {
        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _ownerHwnd,
            uID = IconId,
        };
        return Native.Shell_NotifyIconGetRect(ref id, out rect) == 0;
    }

    public void ReAddAfterExplorerRestart()
    {
        if (!_added) return;
        _added = false;
        Add();
    }

    private void Add()
    {
        if (_hIcon == IntPtr.Zero) _hIcon = CreateTrayHIcon();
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

    // Asking for the small-icon size makes Windows pick the matching frame of the ICO instead of scaling one.
    private static IntPtr CreateTrayHIcon() =>
        Native.LoadImageW(Native.GetModuleHandleW(null), AppIconResource, Native.IMAGE_ICON,
            Native.GetSystemMetrics(Native.SM_CXSMICON), Native.GetSystemMetrics(Native.SM_CYSMICON), 0);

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
