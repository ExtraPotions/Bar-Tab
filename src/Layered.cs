using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BarTab;

internal static unsafe class Layered
{
    public static void Apply(IntPtr hwnd, Bitmap bmp, POINT? position)
    {
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = bmp.Width,
            biHeight = -bmp.Height,
            biPlanes = 1,
            biBitCount = 32,
        };
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return;
        IntPtr mem = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero, dst = IntPtr.Zero;
        try
        {
            mem = Native.CreateCompatibleDC(screen);
            if (mem == IntPtr.Zero) return;
            dib = Native.CreateDIBSection(screen, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return;
            old = Native.SelectObject(mem, dib);

            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = bmp.Width * 4;
                if (data.Stride == rowBytes)
                {
                    long total = (long)rowBytes * bmp.Height;
                    Buffer.MemoryCopy((void*)data.Scan0, (void*)bits, total, total);
                }
                else
                {
                    for (int y = 0; y < bmp.Height; y++)
                        Buffer.MemoryCopy((byte*)data.Scan0 + (long)y * data.Stride, (byte*)bits + (long)y * rowBytes, rowBytes, rowBytes);
                }
            }
            finally { bmp.UnlockBits(data); }

            var size = new SIZE { Cx = bmp.Width, Cy = bmp.Height };
            var src = new POINT();
            var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            if (position is POINT p)
            {
                dst = Marshal.AllocHGlobal(Marshal.SizeOf<POINT>());
                Marshal.StructureToPtr(p, dst, false);
            }
            else
            {
                Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, bmp.Width, bmp.Height,
                    Native.SWP_NOMOVE | Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
            }
            Native.UpdateLayeredWindow(hwnd, screen, dst, ref size, mem, ref src, 0, ref blend, Native.ULW_ALPHA);
        }
        finally
        {
            if (dst != IntPtr.Zero) Marshal.FreeHGlobal(dst);
            if (old != IntPtr.Zero && mem != IntPtr.Zero) Native.SelectObject(mem, old);
            if (dib != IntPtr.Zero) Native.DeleteObject(dib);
            if (mem != IntPtr.Zero) Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // Blits a premultiplied 32bpp ARGB bitmap directly onto a DWM-composited client HDC
    // so transparent pixels reveal the Windows 11 Acrylic backdrop with zero text alpha artifacts.
    public static void BlitPremultiplied(IntPtr hdcDst, Bitmap bmp)
    {
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = bmp.Width,
            biHeight = -bmp.Height,
            biPlanes = 1,
            biBitCount = 32,
        };
        IntPtr mem = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            mem = Native.CreateCompatibleDC(hdcDst);
            if (mem == IntPtr.Zero) return;
            dib = Native.CreateDIBSection(hdcDst, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return;
            old = Native.SelectObject(mem, dib);

            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = bmp.Width * 4;
                if (data.Stride == rowBytes)
                {
                    long total = (long)rowBytes * bmp.Height;
                    Buffer.MemoryCopy((void*)data.Scan0, (void*)bits, total, total);
                }
                else
                {
                    for (int y = 0; y < bmp.Height; y++)
                        Buffer.MemoryCopy((byte*)data.Scan0 + (long)y * data.Stride, (byte*)bits + (long)y * rowBytes, rowBytes, rowBytes);
                }
            }
            finally { bmp.UnlockBits(data); }

            Native.BitBlt(hdcDst, 0, 0, bmp.Width, bmp.Height, mem, 0, 0, Native.SRCCOPY);
        }
        finally
        {
            if (old != IntPtr.Zero && mem != IntPtr.Zero) Native.SelectObject(mem, old);
            if (dib != IntPtr.Zero) Native.DeleteObject(dib);
            if (mem != IntPtr.Zero) Native.DeleteDC(mem);
        }
    }
}
