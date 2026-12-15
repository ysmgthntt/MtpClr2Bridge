using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MtpClr2Bridge.XunitV1.Protocol;

namespace MtpClr2Bridge.XunitV1.Host;

internal sealed class WorkerSession : IDisposable
{
    private const int WorkerConnectTimeoutMs = 30_000;

    private readonly NamedPipeServerStream _pipeServer;
    private readonly Process? _workerProcess;
    private readonly StringBuilder _stderrBuffer = new StringBuilder();
    private readonly object _stderrLock = new object();
    private bool _disposed;

    private WorkerSession(NamedPipeServerStream pipeServer, Process? workerProcess, BridgeFrameStream frameStream)
    {
        _pipeServer = pipeServer;
        _workerProcess = workerProcess;
        FrameStream = frameStream;
    }

    public BridgeFrameStream FrameStream { get; }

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
            PipeOptions.None);

        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = "--pipe " + pipeName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };

        Process workerProcess = new Process { StartInfo = startInfo };
        WorkerSession session = new WorkerSession(pipeServer, workerProcess, new BridgeFrameStream(pipeServer));

        workerProcess.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                lock (session._stderrLock)
                {
                    session._stderrBuffer.AppendLine(e.Data);
                }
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
    }

    public static async Task<WorkerSession> ConnectExternalAsync(string pipeName, CancellationToken cancellationToken)
    {
        NamedPipeServerStream pipeServer = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte, PipeOptions.None);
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
            return new WorkerSession(pipeServer, null, new BridgeFrameStream(pipeServer));
        }
        catch
        {
            pipeServer.Dispose();
            throw;
        }
    }

    public string GetStderr()
    {
        if (_workerProcess == null)
        {
            return string.Empty;
        }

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
            if (!_workerProcess.HasExited && !_workerProcess.WaitForExit(2000))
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
