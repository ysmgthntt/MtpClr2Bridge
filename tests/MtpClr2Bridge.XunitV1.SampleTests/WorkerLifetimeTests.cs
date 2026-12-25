using System;
using System.Threading;
using Xunit;

namespace MtpClr2Bridge.XunitV1.SampleTests;

public class WorkerLifetimeTests
{
    // verify-worker-lifetime.ps1 sets this variable to crash or hang the worker. Ordinary runs just pass.
    [Fact]
    public void RunsRequestedScenario()
    {
        string? scenario = Environment.GetEnvironmentVariable("CLR2_BRIDGE_SCENARIO");
        switch (scenario)
        {
            case null:
                break;

            case "exit":
                Environment.Exit(3);
                break;

            case "thread-exception":
                Thread thread = new Thread(() => throw new InvalidOperationException("Thrown on another thread"));
                thread.Start();
                thread.Join();
                break;

            case "hang":
                Thread.Sleep(Timeout.Infinite);
                break;

            default:
                throw new InvalidOperationException("Unknown scenario: " + scenario);
        }
    }
}
