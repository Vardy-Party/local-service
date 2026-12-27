using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Ties a child process to this one. Windows does not end a child with its parent, so the child is put in a job that the system
/// closes, and so ends, when this process goes, however it goes. Elsewhere this does nothing.
/// </summary>
internal static class ChildProcessLifetime
{
    private const int ExtendedLimitInformation = 9;

    private const uint KillOnJobClose = 0x2000;

    private static readonly Lazy<SafeFileHandle?> ServiceJob = new(() => OperatingSystem.IsWindows() ? CreateKillOnCloseJob() : null);

    public static void EndWithThisProcess(Process process)
    {
        if (OperatingSystem.IsWindows() && ServiceJob.Value is { } job)
        {
            // A refusal is not fatal: the next start still ends a recorded leftover.
            Assign(job, process);
        }
    }

    /// <summary>A job that ends its processes when its handle closes; null when the system refuses one.</summary>
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle? CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
        if (!job.IsInvalid && SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
        {
            return job;
        }

        job.Dispose();
        return null;
    }

    [SupportedOSPlatform("windows")]
    internal static bool Assign(SafeFileHandle job, Process process)
    {
        try
        {
            return AssignProcessToJobObject(job, process.SafeHandle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations;
        public ulong WriteOperations;
        public ulong OtherOperations;
        public ulong ReadBytes;
        public ulong WriteBytes;
        public ulong OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
