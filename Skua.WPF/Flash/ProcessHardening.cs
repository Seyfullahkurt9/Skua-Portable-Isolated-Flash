using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Skua.WPF.Flash;

/// <summary>
/// Best-effort containment for the isolated Flash host process:
///  - a Job Object with KILL_ON_JOB_CLOSE and a single-process limit, so the
///    host (and anything it might spawn) dies with Skua;
///  - a Low integrity level on the host token, so a Flash exploit cannot write
///    to the user's medium-integrity files or registry keys.
///
/// The host is launched normally and then hardened *before* it is allowed to
/// connect to the pipe and create the Flash control, so Flash never runs with
/// the parent's full integrity.
/// </summary>
internal static class ProcessHardening
{
    // Job Object limits.
    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;

    // Token access / information classes.
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const uint SE_GROUP_INTEGRITY = 0x00000020;
    private const string LowIntegritySid = "S-1-16-4096";

    /// <summary>
    /// Creates a kill-on-close job and assigns the process to it. Returns the job
    /// handle (keep it open for the process lifetime) or <see cref="IntPtr.Zero"/>
    /// if the job could not be created/assigned.
    /// </summary>
    public static IntPtr TryCreateKillOnCloseJob(Process process)
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            return IntPtr.Zero;

        try
        {
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new();
            info.BasicLimitInformation.LimitFlags =
                JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
            info.BasicLimitInformation.ActiveProcessLimit = 1;

            int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)length))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }

            return job;
        }
        catch
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Lowers the process token's integrity level to Low. Returns true on success.
    /// </summary>
    public static bool TryLowerToLowIntegrity(Process process)
    {
        IntPtr token = IntPtr.Zero;
        IntPtr sid = IntPtr.Zero;
        IntPtr labelPtr = IntPtr.Zero;

        try
        {
            if (!OpenProcessToken(process.Handle, TOKEN_ADJUST_DEFAULT | TOKEN_QUERY, out token))
                return false;

            if (!ConvertStringSidToSid(LowIntegritySid, out sid))
                return false;

            int sidLength = GetLengthSid(sid);
            int labelSize = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>();
            int totalSize = labelSize + sidLength;

            labelPtr = Marshal.AllocHGlobal(totalSize);

            // Copy the SID bytes directly after the TOKEN_MANDATORY_LABEL header.
            for (int i = 0; i < sidLength; i++)
                Marshal.WriteByte(labelPtr, labelSize + i, Marshal.ReadByte(sid, i));

            TOKEN_MANDATORY_LABEL label = new()
            {
                Label = new SID_AND_ATTRIBUTES
                {
                    Sid = IntPtr.Add(labelPtr, labelSize),
                    Attributes = SE_GROUP_INTEGRITY
                }
            };
            Marshal.StructureToPtr(label, labelPtr, false);

            return SetTokenInformation(token, TokenIntegrityLevel, labelPtr, (uint)totalSize);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (labelPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(labelPtr);
            if (sid != IntPtr.Zero)
                LocalFree(sid);
            if (token != IntPtr.Zero)
                CloseHandle(token);
        }
    }

    public static void CloseJob(IntPtr job)
    {
        if (job != IntPtr.Zero)
            CloseHandle(job);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public SID_AND_ATTRIBUTES Label;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        IntPtr lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSid(string stringSid, out IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern int GetLengthSid(IntPtr sid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
