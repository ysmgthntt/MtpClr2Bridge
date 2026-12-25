using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MtpClr2Bridge.XunitV1.Worker;

/// <summary>
/// Ends this process when the host has exited but a running test keeps the worker from returning.
/// Dispose the watcher once the worker is done, so that the process ends normally.
/// </summary>
internal sealed class HostWatcher : IDisposable
{
    // The worker notices a closed pipe by itself, so only a worker that is stuck in a test exceeds this period.
    private const int GracePeriodMs = 1_000;

    private readonly ManualResetEvent _stopped = new ManualResetEvent(false);
    private readonly Thread _thread;

    public HostWatcher(Process hostProcess)
    {
        // Open the handle now: it keeps the exit code available and the process ID from being reused.
        SafeWaitHandle hostHandle = new SafeWaitHandle(hostProcess.Handle, ownsHandle: false);
        _thread = new Thread(Watch)
        {
            IsBackground = true,
            Name = "MtpClr2Bridge host watcher",
        };
        _thread.Start();

        void Watch()
        {
            using ManualResetEvent hostExited = new ManualResetEvent(false) { SafeWaitHandle = hostHandle };
            WaitHandle.WaitAny([_stopped, hostExited]);
            if (!_stopped.WaitOne(GracePeriodMs, exitContext: false))
            {
                Environment.Exit(hostProcess.ExitCode);
            }
        }
    }

    public void Dispose()
    {
        _stopped.Set();
        _thread.Join();
        _stopped.Close();
    }
}
