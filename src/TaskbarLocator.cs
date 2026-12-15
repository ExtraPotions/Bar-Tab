using System.Runtime.InteropServices;

namespace BarTab;

internal sealed record Taskbar(IntPtr Handle, bool IsPrimary, string DeviceName);
internal readonly record struct Anchor(int Right, int Left);

internal static class TaskbarLocator
{
    public static List<Taskbar> Enumerate()
    {
        var list = new List<Taskbar>();
        IntPtr primary = Native.FindWindowW("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero) list.Add(new Taskbar(primary, true, Monitors.DeviceName(primary)));
        IntPtr h = IntPtr.Zero;
        while ((h = Native.FindWindowExW(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            list.Add(new Taskbar(h, false, Monitors.DeviceName(h)));
        return list;
    }

    private const string AppButtonClass = "Taskbar.TaskListButtonAutomationPeer";

    // Cross-process UI Automation: call only from a background thread.
    public static Anchor? Locate(IntPtr taskbar)
    {
        try
        {
            if (!Native.GetWindowRect(taskbar, out RECT tb) || tb.Width <= 0 || tb.Height <= 0) return null;
            int right = int.MaxValue, left = int.MinValue;
            foreach (var (cls, r) in Uia.FindInteresting(taskbar))
            {
                if (r.Width <= 0 || r.Height <= 0 || r.Right <= tb.Left || r.Left >= tb.Right ||
                    r.Bottom <= tb.Top - 8 || r.Top >= tb.Bottom + 8) continue;
                if (cls == AppButtonClass) left = Math.Max(left, r.Right);
                else right = Math.Min(right, r.Left);
            }
            if (right == int.MaxValue) return null;
            return new Anchor(right, left == int.MinValue ? tb.Left : left);
        }
        catch (Exception) { return null; }
    }

    private static unsafe class Uia
    {
        private static readonly Guid ClsidCUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
        private static readonly Guid IidIUIAutomation = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");
        private const int BoundingRectanglePropertyId = 30001, AutomationIdPropertyId = 30011, ClassNamePropertyId = 30012;
        private const int TreeScopeDescendants = 4, AutomationElementModeNone = 0;
        private const ushort VT_BSTR = 8;

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct VARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr ptr;
        }

        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coinit);
        [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr ppv);
        [DllImport("oleaut32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SysAllocString(string s);
        [DllImport("oleaut32.dll")] private static extern void SysFreeString(IntPtr bstr);

        private static readonly object Gate = new();
        private static IntPtr _automation, _condition, _cacheRequest;
        [ThreadStatic] private static bool _comReady;

        private static IntPtr Slot(IntPtr obj, int index) => (*(IntPtr**)obj)[index];
        private static void Release(IntPtr obj) { if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(obj, 2))(obj); }
        private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

        public static List<(string ClassName, RECT Bounds)> FindInteresting(IntPtr hwnd)
        {
            EnsureReady();
            var result = new List<(string, RECT)>();
            IntPtr root = IntPtr.Zero, array = IntPtr.Zero;
            try
            {
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(_automation, 6))(_automation, hwnd, &root));
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, IntPtr, IntPtr*, int>)Slot(root, 8))(root, TreeScopeDescendants, _condition, _cacheRequest, &array));
                if (array == IntPtr.Zero) return result;
                int count;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(array, 3))(array, &count));
                for (int i = 0; i < count; i++)
                {
                    IntPtr element = IntPtr.Zero;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Slot(array, 4))(array, i, &element) < 0) continue;
                    try
                    {
                        RECT r;
                        IntPtr bstr = IntPtr.Zero;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(element, 62))(element, &bstr) < 0) continue;
                        string cls = bstr == IntPtr.Zero ? "" : Marshal.PtrToStringBSTR(bstr);
                        if (bstr != IntPtr.Zero) SysFreeString(bstr);
                        if (((delegate* unmanaged[Stdcall]<IntPtr, RECT*, int>)Slot(element, 75))(element, &r) < 0) continue;
                        result.Add((cls, r));
                    }
                    finally { Release(element); }
                }
            }
            finally
            {
                Release(array);
                Release(root);
            }
            return result;
        }

        private static void EnsureReady()
        {
            if (!_comReady)
            {
                CoInitializeEx(IntPtr.Zero, 0);
                _comReady = true;
            }
            lock (Gate)
            {
                if (_automation != IntPtr.Zero) return;
                IntPtr automation = IntPtr.Zero, a = IntPtr.Zero, b = IntPtr.Zero, c = IntPtr.Zero,
                    ab = IntPtr.Zero, abc = IntPtr.Zero, cache = IntPtr.Zero;
                try
                {
                    Check(CoCreateInstance(ClsidCUIAutomation, IntPtr.Zero, 1, IidIUIAutomation, out automation));
                    a = PropertyCondition(automation, ClassNamePropertyId, AppButtonClass);
                    b = PropertyCondition(automation, AutomationIdPropertyId, "SystemTrayIcon");
                    c = PropertyCondition(automation, AutomationIdPropertyId, "NotifyItemIcon");
                    ab = OrCondition(automation, a, b);
                    abc = OrCondition(automation, ab, c);
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(automation, 20))(automation, &cache));
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(cache, 3))(cache, ClassNamePropertyId));
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(cache, 3))(cache, BoundingRectanglePropertyId));
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(cache, 11))(cache, AutomationElementModeNone));
                    _condition = abc;
                    _cacheRequest = cache;
                    _automation = automation;
                }
                catch
                {
                    Release(abc);
                    Release(cache);
                    Release(automation);
                    throw;
                }
                finally
                {
                    Release(a);
                    Release(b);
                    Release(c);
                    Release(ab);
                }
            }
        }

        private static IntPtr PropertyCondition(IntPtr automation, int property, string value)
        {
            var v = new VARIANT { vt = VT_BSTR, ptr = SysAllocString(value) };
            try
            {
                IntPtr cond;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int, VARIANT, IntPtr*, int>)Slot(automation, 23))(automation, property, v, &cond));
                return cond;
            }
            finally { SysFreeString(v.ptr); }
        }

        private static IntPtr OrCondition(IntPtr automation, IntPtr first, IntPtr second)
        {
            IntPtr cond;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Slot(automation, 28))(automation, first, second, &cond));
            return cond;
        }
    }
}
