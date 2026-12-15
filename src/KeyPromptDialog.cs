using System.Runtime.InteropServices;

namespace BarTab;

// Minimal pure-Win32 modal dialog to enter or clear an API key (masked ES_PASSWORD input).
// Saved encrypted via KeyStore (Windows DPAPI), never plaintext.
internal sealed class KeyPromptDialog : Win32Window
{
    private const int IdEdit = 101, IdSave = 1, IdCancel = 2, IdClear = 103;
    private IntPtr _edit, _font;
    private bool _done;
    private bool _saved;
    private bool _cleared;
    private string? _value;

    public static (bool Changed, string? Value) Show(IntPtr owner, string providerName, bool hasExisting, bool light)
    {
        var dlg = new KeyPromptDialog();
        return dlg.Run(owner, providerName, hasExisting, light);
    }

    private (bool Changed, string? Value) Run(IntPtr owner, string providerName, bool hasExisting, bool light)
    {
        const int w = 410, h = 154;
        int sx = Native.GetSystemMetrics(Native.SM_CXSCREEN);
        int sy = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        int x = Math.Max(40, (sx - w) / 2);
        int y = Math.Max(40, (sy - h) / 2);

        Create("BarTabKeyPrompt", $"{providerName} API key",
            Native.WS_POPUP | Native.WS_CAPTION | Native.WS_SYSMENU | Native.WS_VISIBLE,
            Native.WS_EX_TOPMOST | Native.WS_EX_DLGMODALFRAME,
            owner);

        int dark = light ? 0 : 1;
        Native.DwmSetWindowAttribute(Handle, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int corner = Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        _font = Native.CreateFontW(-15, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, DrawingUtils.TextFamilyName);
        IntPtr inst = Native.GetModuleHandleW(null);

        IntPtr label = Native.CreateWindowExW(0, "STATIC",
            hasExisting ? "Replace or clear stored key:" : "Paste API key:",
            Native.WS_CHILD | Native.WS_VISIBLE,
            16, 14, w - 48, 22, Handle, IntPtr.Zero, inst, IntPtr.Zero);

        _edit = Native.CreateWindowExW(Native.WS_EX_CLIENTEDGE, "EDIT", "",
            Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_TABSTOP | Native.ES_AUTOHSCROLL | Native.ES_PASSWORD,
            16, 40, w - 48, 28, Handle, (IntPtr)IdEdit, inst, IntPtr.Zero);

        int btnY = 80, btnW = 82, btnH = 28;
        IntPtr btnSave = Native.CreateWindowExW(0, "BUTTON", "Save",
            Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_TABSTOP | Native.BS_DEFPUSHBUTTON,
            w - 32 - btnW * 2 - 8, btnY, btnW, btnH, Handle, (IntPtr)IdSave, inst, IntPtr.Zero);

        IntPtr btnCancel = Native.CreateWindowExW(0, "BUTTON", "Cancel",
            Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_TABSTOP | Native.BS_PUSHBUTTON,
            w - 32 - btnW, btnY, btnW, btnH, Handle, (IntPtr)IdCancel, inst, IntPtr.Zero);

        IntPtr btnClear = IntPtr.Zero;
        if (hasExisting)
        {
            btnClear = Native.CreateWindowExW(0, "BUTTON", "Clear",
                Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_TABSTOP | Native.BS_PUSHBUTTON,
                16, btnY, btnW, btnH, Handle, (IntPtr)IdClear, inst, IntPtr.Zero);
        }

        if (_font != IntPtr.Zero)
        {
            foreach (var c in new[] { label, _edit, btnSave, btnCancel, btnClear })
                if (c != IntPtr.Zero) Native.SendMessageW(c, Native.WM_SETFONT, _font, (IntPtr)1);
        }

        Native.SetWindowPos(Handle, new IntPtr(-1), x, y, w, h, Native.SWP_SHOWWINDOW);
        Native.SetForegroundWindow(Handle);
        Native.SetFocus(_edit);

        while (!_done && Handle != IntPtr.Zero && Native.GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == Native.WM_KEYDOWN && (int)msg.wParam == Native.VK_ESCAPE)
            {
                _done = true;
                break;
            }
            if (msg.message == Native.WM_KEYDOWN && (int)msg.wParam == Native.VK_RETURN)
            {
                CommitSave();
                break;
            }
            if (!Native.IsDialogMessageW(Handle, ref msg))
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
        }

        DestroyHandle();
        if (_font != IntPtr.Zero) { Native.DeleteObject(_font); _font = IntPtr.Zero; }

        if (_cleared) return (true, null);
        if (_saved) return (true, _value);
        return (false, null);
    }

    private void CommitSave()
    {
        int len = _edit != IntPtr.Zero ? Native.GetWindowTextLengthW(_edit) : 0;
        if (len > 0)
        {
            var buf = new char[len + 1];
            int got = Native.GetWindowTextW(_edit, buf, buf.Length);
            _value = new string(buf, 0, Math.Max(0, got)).Trim();
            Array.Clear(buf);
            _saved = !string.IsNullOrEmpty(_value);
        }
        _done = true;
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_COMMAND:
                int id = (int)wParam & 0xFFFF;
                if (id == IdSave) { CommitSave(); return IntPtr.Zero; }
                if (id == IdCancel) { _done = true; return IntPtr.Zero; }
                if (id == IdClear) { _cleared = true; _done = true; return IntPtr.Zero; }
                break;
            case Native.WM_CLOSE:
                _done = true;
                return IntPtr.Zero;
        }
        return null;
    }
}
