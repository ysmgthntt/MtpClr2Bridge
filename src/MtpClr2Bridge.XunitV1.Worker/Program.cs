using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using MtpClr2Bridge.XunitV1.Protocol;
using Xunit;

namespace MtpClr2Bridge.XunitV1.Worker;

public static class InProcessWorkerEntryPoint
{
    public static void Run(string pipeName, Process hostProcess)
    {
        using HostWatcher hostWatcher = new HostWatcher(hostProcess);
        while (!hostProcess.HasExited)
        {
            using NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            try
            {
                try
                {
                    pipe.Connect(100);
                }
                catch (TimeoutException)
                {
                    continue;
                }

                Program.RunMessageLoop(new BridgeFrameStream(pipe));
            }
            catch (IOException)
            {
                if (hostProcess.HasExited)
                {
                    break;
                }

                Thread.Sleep(50);
            }
        }
    }
}

internal static class Program
{
    private const int PipeConnectTimeoutMs = 30_000;

    private static int Main(string[] args)
    {
        string? pipeName = ParseOption(args, "--pipe");
        if (string.IsNullOrEmpty(pipeName) || !int.TryParse(ParseOption(args, "--host-pid"), out int hostProcessId))
        {
            Console.Error.WriteLine("Usage: MtpClr2Bridge.XunitV1.Worker --pipe <pipe-name> --host-pid <process-id>");
            return 2;
        }

        try
        {
            using Process hostProcess = Process.GetProcessById(hostProcessId);
            using HostWatcher hostWatcher = new HostWatcher(hostProcess);
            using NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            pipe.Connect(PipeConnectTimeoutMs);

            BridgeFrameStream frameStream = new BridgeFrameStream(pipe);
            RunMessageLoop(frameStream);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Worker fatal error: " + ex);
            return 1;
        }

        static string? ParseOption(string[] commandArgs, string name)
        {
            for (int i = 0; i < commandArgs.Length - 1; i++)
            {
                if (string.Equals(commandArgs[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return commandArgs[i + 1];
                }
            }

            return null;
        }
    }

    internal static void RunMessageLoop(BridgeFrameStream frameStream)
    {
        while (true)
        {
            BridgeMessage? message;
            try
            {
                message = frameStream.ReadMessage();
            }
            catch (IOException)
            {
                break;
            }

            if (message == null || message is ShutdownRequestMessage)
            {
                break;
            }

            switch (message)
            {
                case DiscoverRequestMessage discover:
                    HandleDiscover(frameStream, discover);
                    break;

                case RunRequestMessage run:
                    HandleRun(frameStream, run);
                    break;

                default:
                    frameStream.WriteMessage(new ErrorMessage("Unsupported request: " + message.Kind, null));
                    break;
            }
        }
    }

    private static void HandleDiscover(BridgeFrameStream frameStream, DiscoverRequestMessage request)
    {
        int count = 0;
        try
        {
            string? configPath = ResolveConfigPath(request.AssemblyPath, request.ConfigPath);
            using ExecutorWrapper wrapper = new ExecutorWrapper(request.AssemblyPath, configPath, shadowCopy: false);
            // TestAssembly.Dispose also disposes the wrapper. Keep a single owner even if Build fails.
            TestAssembly testAssembly = TestAssemblyBuilder.Build(wrapper);

            foreach (TestMethod method in testAssembly.EnumerateTestMethods())
            {
                string id = BuildTestId(method);
                string typeName = method.TestClass.TypeName;
                string methodName = method.MethodName;
                string displayName = string.IsNullOrEmpty(method.DisplayName) ? id : method.DisplayName;
                List<TestTrait> traits = ExtractTraits(method);

                frameStream.WriteMessage(new TestDiscoveredMessage(id, typeName, methodName, displayName, traits));
                count++;
            }

            frameStream.WriteMessage(new DiscoveryCompletedMessage(count, null));
        }
        catch (Exception ex)
        {
            frameStream.WriteMessage(new DiscoveryCompletedMessage(count, ex.ToString()));
        }

        static List<TestTrait> ExtractTraits(TestMethod method)
        {
            List<TestTrait> list = new List<TestTrait>();
            if (method.Traits == null)
            {
                return list;
            }

            foreach (string key in method.Traits.Keys)
            {
                foreach (string value in method.Traits[key])
                {
                    list.Add(new TestTrait(key, value));
                }
            }

            return list;
        }
    }

    private static void HandleRun(BridgeFrameStream frameStream, RunRequestMessage request)
    {
        try
        {
            string? configPath = ResolveConfigPath(request.AssemblyPath, request.ConfigPath);
            using ExecutorWrapper wrapper = new ExecutorWrapper(request.AssemblyPath, configPath, shadowCopy: false);
            // TestAssembly.Dispose also disposes the wrapper. Keep a single owner even if Build fails.
            TestAssembly testAssembly = TestAssemblyBuilder.Build(wrapper);

            List<TestMethod> methodsToRun = SelectMethods(testAssembly, request.SelectedTestIds);
            if (methodsToRun.Count == 0)
            {
                frameStream.WriteMessage(new RunCompletedMessage(0, 0, 0, 0, null));
                return;
            }

            RunnerCallback callback = new RunnerCallback(frameStream);
            testAssembly.Run(methodsToRun, callback);

            frameStream.WriteMessage(new RunCompletedMessage(
                callback.TotalCount,
                callback.PassedCount,
                callback.FailedCount,
                callback.SkippedCount,
                callback.ErrorMessage));
        }
        catch (Exception ex)
        {
            frameStream.WriteMessage(new RunCompletedMessage(0, 0, 0, 0, ex.ToString()));
        }

        static List<TestMethod> SelectMethods(TestAssembly testAssembly, IList<string> selectedIds)
        {
            HashSet<string>? filter = null;
            if (selectedIds != null && selectedIds.Count > 0)
            {
                filter = new HashSet<string>(StringComparer.Ordinal);
                foreach (string selectedId in selectedIds)
                {
                    if (string.IsNullOrEmpty(selectedId))
                    {
                        continue;
                    }

                    int hashIndex = selectedId.IndexOf('#');
                    string normalizedId = hashIndex > 0
                        ? selectedId.Substring(0, hashIndex)
                        : selectedId;
                    filter.Add(normalizedId);
                }
            }

            List<TestMethod> result = new List<TestMethod>();
            foreach (TestMethod method in testAssembly.EnumerateTestMethods())
            {
                if (filter == null || filter.Contains(BuildTestId(method)))
                {
                    result.Add(method);
                }
            }

            return result;
        }
    }

    private static string? ResolveConfigPath(string assemblyPath, string? explicitConfigPath)
    {
        if (!string.IsNullOrEmpty(explicitConfigPath) && File.Exists(explicitConfigPath))
        {
            return explicitConfigPath;
        }

        string candidate = assemblyPath + ".config";
        return File.Exists(candidate) ? candidate : null;
    }

    private static string BuildTestId(TestMethod method)
    {
        return method.TestClass.TypeName + "." + method.MethodName;
    }

    private sealed class RunnerCallback : ITestMethodRunnerCallback
    {
        private readonly BridgeFrameStream _frameStream;
        private readonly Dictionary<TestMethod, int> _reportedResultCounts = new Dictionary<TestMethod, int>();

        public RunnerCallback(BridgeFrameStream frameStream)
        {
            _frameStream = frameStream;
        }

        public int TotalCount { get; private set; }

        public int PassedCount { get; private set; }

        public int FailedCount { get; private set; }

        public int SkippedCount { get; private set; }

        public string? ErrorMessage { get; private set; }

        public void AssemblyFinished(TestAssembly testAssembly, int total, int failed, int skipped, double time)
        {
            // Totals are tracked per individual test result so theories and multi-case methods stay accurate.
        }

        public void AssemblyStart(TestAssembly testAssembly)
        {
        }

        public bool ClassFailed(TestClass testClass, string exceptionType, string message, string stackTrace)
        {
            string className = testClass != null ? testClass.TypeName : "<unknown>";
            _frameStream.WriteMessage(new ErrorMessage(
                "Test class failure in " + className + ": " + message,
                exceptionType + Environment.NewLine + stackTrace));
            FailedCount++;
            TotalCount++;
            return true;
        }

        public void ExceptionThrown(TestAssembly testAssembly, Exception exception)
        {
            string details = exception != null ? exception.ToString() : "Unknown exception";
            ErrorMessage = details;
            _frameStream.WriteMessage(new ErrorMessage("Unhandled exception during test execution.", details));
        }

        public bool TestStart(TestMethod testMethod)
        {
            _reportedResultCounts.TryGetValue(testMethod, out int resultIndex);
            string id = BuildResultId(BuildTestId(testMethod), resultIndex);
            string typeName = testMethod.TestClass.TypeName;
            string methodName = testMethod.MethodName;
            string displayName = string.IsNullOrEmpty(testMethod.DisplayName) ? id : testMethod.DisplayName;
            _frameStream.WriteMessage(new TestStartingMessage(id, typeName, methodName, displayName));
            return true;
        }

        public bool TestFinished(TestMethod testMethod)
        {
            int alreadyReported = 0;
            _reportedResultCounts.TryGetValue(testMethod, out alreadyReported);

            int currentCount = testMethod.RunResults.Count;
            string baseId = BuildTestId(testMethod);
            string typeName = testMethod.TestClass.TypeName;
            string methodName = testMethod.MethodName;

            for (int i = alreadyReported; i < currentCount; i++)
            {
                TestResult result = testMethod.RunResults[i];
                string resultId = BuildResultId(baseId, i);
                string displayName = !string.IsNullOrEmpty(result.DisplayName)
                    ? result.DisplayName
                    : (!string.IsNullOrEmpty(testMethod.DisplayName) ? testMethod.DisplayName : resultId);

                TotalCount++;

                switch (result)
                {
                    case TestPassedResult passed:
                        PassedCount++;
                        _frameStream.WriteMessage(new TestPassedMessage(
                            resultId,
                            typeName,
                            methodName,
                            displayName,
                            passed.Duration,
                            passed.Output));
                        break;

                    case TestFailedResult failed:
                        FailedCount++;
                        _frameStream.WriteMessage(new TestFailedMessage(
                            resultId,
                            typeName,
                            methodName,
                            displayName,
                            failed.Duration,
                            failed.ExceptionType,
                            failed.ExceptionMessage,
                            failed.ExceptionStackTrace,
                            failed.Output));
                        break;

                    case TestSkippedResult skipped:
                        SkippedCount++;
                        _frameStream.WriteMessage(new TestSkippedMessage(
                            resultId,
                            typeName,
                            methodName,
                            displayName,
                            skipped.Reason));
                        break;
                }
            }

            _reportedResultCounts[testMethod] = currentCount;
            return true;
        }

        private static string BuildResultId(string baseId, int index)
        {
            return index == 0 ? baseId : baseId + "#" + index;
        }
    }
}
