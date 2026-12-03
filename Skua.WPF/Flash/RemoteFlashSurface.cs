using Skua.Core.Interfaces;
using System;
using System.Runtime.InteropServices;

namespace Skua.WPF.Flash;

/// <summary>
/// Reparents the out-of-process Flash host window into the WPF visual tree.
/// The window belongs to another process, but <c>SetParent</c> works across
/// processes, so the game still appears embedded in Skua.
/// </summary>
public sealed class RemoteFlashSurface : IFlashHostSurface
{
    private const int GWL_STYLE = -16;

    private const int WS_CHILD = 0x40000000;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;

    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private IntPtr _parent;
    private int _width = 958;
    private int _height = 550;

    public IntPtr WindowHandle { get; }

    public RemoteFlashSurface(IntPtr windowHandle)
    {
        WindowHandle = windowHandle;
    }

    public void Attach(IntPtr parentHandle)
    {
        if (WindowHandle == IntPtr.Zero || parentHandle == IntPtr.Zero)
            return;

        _parent = parentHandle;
        SetParent(WindowHandle, parentHandle);

        long style = GetWindowLongPtr(WindowHandle, GWL_STYLE).ToInt64();
        style &= ~(long)(WS_POPUP | WS_CAPTION | WS_THICKFRAME);
        style |= WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN;
        SetWindowLongPtr(WindowHandle, GWL_STYLE, new IntPtr(style));

        Resize(_width, _height);
        SetFocus(WindowHandle);
    }

    public void Resize(int width, int height)
    {
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        if (WindowHandle == IntPtr.Zero || _parent == IntPtr.Zero)
            return;

        SetWindowPos(
            WindowHandle,
            IntPtr.Zero,
            0,
            0,
            _width,
            _height,
            SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
    }

    public void Detach()
    {
        if (WindowHandle == IntPtr.Zero)
            return;

        if (_parent != IntPtr.Zero)
        {
            SetParent(WindowHandle, IntPtr.Zero);
            long style = GetWindowLongPtr(WindowHandle, GWL_STYLE).ToInt64();
            style &= ~(long)(WS_CHILD | WS_CLIPCHILDREN);
            style |= WS_POPUP | WS_VISIBLE;
            SetWindowLongPtr(WindowHandle, GWL_STYLE, new IntPtr(style));
            _parent = IntPtr.Zero;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);
}
