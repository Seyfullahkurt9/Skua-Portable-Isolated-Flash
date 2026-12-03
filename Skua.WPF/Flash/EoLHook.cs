using CoreHook;
using System;
using System.Runtime.InteropServices;

namespace Skua.WPF.Flash;

public class EoLHook
{
    private static LocalHook? _hook;

    public static bool IsHooked => _hook is not null;

    /// <summary>
    /// In-process IAT hooking (CoreHook) is invasive and unnecessary with patched
    /// Flash builds (e.g. CleanFlash 34.0.0.376). It is disabled by default and can
    /// be re-enabled with SKUA_EOL_HOOK=1 for older Flash builds that still enforce
    /// the EOL kill-switch.
    /// </summary>
    public static bool Enabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("SKUA_EOL_HOOK"), "1", StringComparison.Ordinal);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void GetSystemTime(IntPtr lpSystemTime);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    private delegate void GetSystemTimeDelegate(IntPtr lpSystemTime);

    private static unsafe void GetSystemTimeHooked(IntPtr lpSystemTime)
    {
        GetSystemTime(lpSystemTime);
        _SYSTEMTIME* ptr = (_SYSTEMTIME*)lpSystemTime;
        ptr->wYear = 2020;
    }

    public static void Hook()
    {
        if (!Enabled)
            return;

        _hook = LocalHook.Create(LocalHook.GetProcAddress("kernel32.dll", "GetSystemTime"), new GetSystemTimeDelegate(GetSystemTimeHooked), null);
        _hook.ThreadACL.SetInclusiveACL(new int[1]);
    }

    public static void Unhook()
    {
        _hook?.Dispose();
        _hook = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct _SYSTEMTIME
    {
        public ushort wYear;
        public ushort wMonth;
        public ushort wDayOfWeek;
        public ushort wDay;
        public ushort wHour;
        public ushort wMinute;
        public ushort wSecond;
        public ushort wMilliseconds;
    }
}