using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MtpClr2Bridge.XunitV1.Protocol;

namespace MtpClr2Bridge.XunitV1.Host;

internal sealed class WorkerSession : IDisposable
{
    private const int WorkerConnectTimeoutMs = 30_000;
    private const int WorkerExitTimeoutMs = 2_000;

    private readonly NamedPipeServerStream _pipeServer;
    private readonly BridgeFrameStream _frameStream;
    private readonly Process? _workerProcess;
    private readonly StringBuilder _stderrBuffer = new StringBuilder();
    private readonly object _stderrLock = new object();
    private readonly TaskCompletionSource<bool> _stderrClosed = new TaskCompletionSource<bool>();
    private bool _disposed;

    private WorkerSession(NamedPipeServerStream pipeServer, Process? workerProcess)
    {
        _pipeServer = pipeServer;
        _frameStream = new BridgeFrameStream(pipeServer);
        _workerProcess = workerProcess;
    }

    public static async Task<WorkerSession> StartAsync(string workerExePath, string workingDirectory, CancellationToken cancellationToken)
    {
        if (!File.Exists(workerExePath))
        {
            throw new FileNotFoundException("CLR 2.0 worker executable was not found.", workerExePath);
        }

        string pipeName = "MtpClr2Bridge.XunitV1." + Guid.NewGuid().ToString("N");
        NamedPipeServerStream pipeServer = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        using Process hostProcess = Process.GetCurrentProcess();
        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = $"--pipe {pipeName} --host-pid {hostProcess.Id}",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            // The worker gets its own console, which uses the OEM code page regardless of the host console.
            StandardErrorEncoding = Encoding.GetEncoding(GetOEMCP()),
        };

        Process workerProcess = new Process { StartInfo = startInfo };
        WorkerSession session = new WorkerSession(pipeServer, workerProcess);

        workerProcess.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                session._stderrClosed.TrySetResult(true);
                return;
            }

            lock (session._stderrLock)
            {
                session._stderrBuffer.AppendLine(e.Data);
            }
        };

        // Drain stdout to avoid buffer deadlocks; test output is captured by xUnit itself.
        workerProcess.OutputDataReceived += (_, _) => { };

        try
        {
            if (!workerProcess.Start())
            {
                throw new InvalidOperationException("Failed to start CLR 2.0 worker process.");
            }

            workerProcess.BeginErrorReadLine();
            workerProcess.BeginOutputReadLine();

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(WorkerConnectTimeoutMs);

            Task connectTask = Task.Run(() => pipeServer.WaitForConnection());
            Task exitTask = Task.Run(() => workerProcess.WaitForExit());
            Task timeoutTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);

            Task completed = await Task.WhenAny(connectTask, exitTask, timeoutTask).ConfigureAwait(false);
            if (completed != connectTask)
            {
                try
                {
                    pipeServer.Dispose();
                }
                catch
                {
                }

                if (completed == exitTask)
                {
                    string stderr = session.GetStderr();
                    throw new InvalidOperationException(
                        $"CLR 2.0 worker exited prematurely with code {workerProcess.ExitCode}. {stderr}".Trim());
                }

                timeoutCts.Token.ThrowIfCancellationRequested();
            }

            await connectTask.ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }

        [DllImport("kernel32.dll")]
        static extern int GetOEMCP();
    }

    public static async Task<WorkerSession> ConnectExternalAsync(string pipeName, CancellationToken cancellationToken)
    {
        NamedPipeServerStream pipeServer = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(WorkerConnectTimeoutMs);
            Task connection = Task.Run(pipeServer.WaitForConnection);
            if (await Task.WhenAny(connection, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false) != connection)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("Timed out waiting for the external CLR 2.0 worker.");
            }

            await connection.ConfigureAwait(false);
            return new WorkerSession(pipeServer, workerProcess: null);
        }
        catch
        {
            pipeServer.Dispose();
            throw;
        }
    }

    public void WriteMessage(BridgeMessage message) => _frameStream.WriteMessage(message);

    /// <summary>
    /// Reads the next message, or returns <see langword="null"/> if the worker has disconnected.
    /// Cancellation ends the worker process, because a running test cannot be interrupted in any other way.
    /// </summary>
    public async Task<BridgeMessage?> ReadMessageAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration registration = cancellationToken.Register(Abort);
        BridgeMessage? message = await Task.Run(ReadMessage).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return message;

        BridgeMessage? ReadMessage()
        {
            try
            {
                return _frameStream.ReadMessage();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                return null;
            }
        }

        void Abort()
        {
            try
            {
                _workerProcess?.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // The worker has already exited.
            }

            // Closing the pipe also releases the pending read when the worker runs in an external process.
            _pipeServer.Dispose();
        }
    }

    /// <summary>
    /// Describes how a disconnected worker ended, including its exit code and standard error when available.
    /// </summary>
    public string DescribeExit()
    {
        string status = "The worker closed the connection.";
        if (_workerProcess != null && _workerProcess.WaitForExit(WorkerExitTimeoutMs))
        {
            // A child process started by a test can keep stderr open, so do not wait for it indefinitely.
            _stderrClosed.Task.Wait(WorkerExitTimeoutMs);
            int exitCode = _workerProcess.ExitCode;
            status = $"Exit code: {exitCode} (0x{exitCode:X8})";
        }

        return (status + Environment.NewLine + GetStderr()).TrimEnd();
    }

    private string GetStderr()
    {
        lock (_stderrLock)
        {
            return _stderrBuffer.ToString();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Close the pipe first so the worker observes EOF on ReadMessage() and exits cleanly.
        try
        {
            _pipeServer.Dispose();
        }
        catch
        {
            // Ignore pipe cleanup errors.
        }

        if (_workerProcess == null)
        {
            return;
        }

        try
        {
            _workerProcess.CancelErrorRead();
            _workerProcess.CancelOutputRead();
        }
        catch
        {
            // Ignore reader cancellation errors.
        }

        try
        {
            if (!_workerProcess.HasExited && !_workerProcess.WaitForExit(WorkerExitTimeoutMs))
            {
                _workerProcess.Kill();
            }
        }
        catch
        {
            // Best-effort process cleanup.
        }

        _workerProcess.Dispose();
    }
}
