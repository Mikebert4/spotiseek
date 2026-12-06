using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpotifySeek.Native.Core;

public sealed class ManagedWorkerProcessFactory : IWorkerProcessFactory
{
    public IWorkerProcess Start(WorkerProcessSpec spec)
    {
        spec.Validate();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("SpotifySeek's managed worker requires Windows process-job support.");
        if (!File.Exists(spec.Executable)) throw new FileNotFoundException("The worker executable was not found.", spec.Executable);
        if (!Directory.Exists(spec.WorkingDirectory)) throw new DirectoryNotFoundException("The worker working directory was not found.");

        return ManagedWorkerProcess.Start(spec);
    }
}

internal sealed class ManagedWorkerProcess : IWorkerProcess
{
    private readonly Process _process;
    private readonly WindowsJob.SafeJobHandle _job;
    private bool _disposed;

    public event EventHandler<string>? StandardOutputLine;
    public event EventHandler<string>? StandardErrorLine;
    public event EventHandler<int>? Exited;
    public bool HasExited { get { try { return _process.HasExited; } catch (InvalidOperationException) { return true; } } }
    public int Id => _process.Id;

    private ManagedWorkerProcess(Process process, WindowsJob.SafeJobHandle job)
    {
        _process = process;
        _job = job;
        _process.OutputDataReceived += (_, args) => { if (args.Data is not null) StandardOutputLine?.Invoke(this, args.Data); };
        _process.ErrorDataReceived += (_, args) => { if (args.Data is not null) StandardErrorLine?.Invoke(this, args.Data); };
        _process.Exited += (_, _) =>
        {
            try { Exited?.Invoke(this, _process.ExitCode); }
            catch (InvalidOperationException) { Exited?.Invoke(this, -1); }
        };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public static ManagedWorkerProcess Start(WorkerProcessSpec spec)
    {
        var job = WindowsJob.CreateKillOnClose();
        var startInfo = new ProcessStartInfo
        {
            FileName = spec.Executable,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!spec.InheritEnvironment) startInfo.Environment.Clear();
        foreach (var argument in spec.Arguments) startInfo.ArgumentList.Add(argument);
        foreach (var entry in spec.Environment) startInfo.Environment[entry.Key] = entry.Value;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Windows did not start the worker process.");
            try { WindowsJob.Assign(job, process.SafeHandle); }
            catch
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.Dispose();
                throw;
            }
            return new ManagedWorkerProcess(process, job);
        }
        catch
        {
            job.Dispose();
            process.Dispose();
            throw;
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _process.WaitForExitAsync(cancellationToken);

    public async ValueTask RequestGracefulStopAsync(CancellationToken cancellationToken = default)
    {
        if (HasExited) return;
        await _process.StandardInput.WriteLineAsync("shutdown".AsMemory(), cancellationToken).ConfigureAwait(false);
        await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        _process.StandardInput.Close();
    }

    public void KillOwnedProcesses()
    {
        if (!_job.IsClosed) _job.Dispose();
        try { if (!HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (!HasExited) KillOwnedProcesses(); }
        finally
        {
            _job.Dispose();
            _process.Dispose();
        }
        await ValueTask.CompletedTask;
    }
}

internal static class WindowsJob
{
    private const uint KillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInfoClass = 9;

    public static SafeJobHandle CreateKillOnClose()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not create the worker process job.");
        var information = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = KillOnJobClose }
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInfoClass, ref information, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new System.ComponentModel.Win32Exception(error, "Could not set kill-on-close for the worker process job.");
        }
        return job;
    }

    public static void Assign(SafeJobHandle job, SafeHandle process)
    {
        if (!AssignProcessToJobObject(job, process)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not assign the worker to its owned process job.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeJobHandle CreateJobObjectW(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeJobHandle job, int informationClass, ref JobObjectExtendedLimitInformation information, uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, SafeHandle process);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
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
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    internal sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeJobHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
