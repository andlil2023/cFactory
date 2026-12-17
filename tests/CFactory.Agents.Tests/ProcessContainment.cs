using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CFactory.Agents.Tests;

internal sealed class ProcessContainment : IDisposable
{
    private readonly SafeFileHandle _job;
    private ProcessContainment(SafeFileHandle job) => _job = job;

    internal static ProcessContainment AttachWindowsJob(Process process)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        try
        {
            if (job.IsInvalid) throw WindowsError("create");
            var info = new ExtendedLimitInformation();
            info.BasicLimitInformation.LimitFlags = 0x00002000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
                throw WindowsError("configure");
            if (!AssignProcessToJobObject(job, process.Handle)) throw WindowsError("assign");
            return new(job);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal async Task WaitForWindowsJobToEmpty(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (!QueryInformationJobObject(_job, 1, out var info, (uint)Marshal.SizeOf<BasicAccountingInformation>(), IntPtr.Zero))
                throw WindowsError("query");
            if (info.ActiveProcesses == 0) return;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task StopWindowsJob(CancellationToken cancellationToken)
    {
        if (!TerminateJobObject(_job, 1)) throw WindowsError("terminate");
        await WaitForWindowsJobToEmpty(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _job.Dispose();

    private static Win32Exception WindowsError(string operation) =>
        new(Marshal.GetLastPInvokeError(), $"Could not {operation} the Pi worker process job.");

    [StructLayout(LayoutKind.Sequential)] private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BasicAccountingInformation
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimitInformation info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out BasicAccountingInformation info, uint length, IntPtr returnLength);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

}
