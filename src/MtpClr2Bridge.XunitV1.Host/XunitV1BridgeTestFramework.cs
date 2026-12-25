using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Testing.Platform.Capabilities.TestFramework;
using Microsoft.Testing.Platform.CommandLine;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Extensions.TestFramework;
using Microsoft.Testing.Platform.Requests;
using Microsoft.Testing.Platform.Services;
using Microsoft.Testing.Platform.TestHost;
using MtpClr2Bridge.XunitV1.Protocol;

namespace MtpClr2Bridge.XunitV1.Host;

internal sealed class XunitV1BridgeCapabilities : ITestFrameworkCapabilities
{
    public IReadOnlyCollection<ITestFrameworkCapability> Capabilities => Array.Empty<ITestFrameworkCapability>();
}

internal sealed class XunitV1BridgeTestFramework : ITestFramework, IDataProducer
{
    private readonly ITestFrameworkCapabilities _capabilities;
    private readonly ICommandLineOptions _commandLineOptions;
    private readonly Dictionary<string, IList<TestTrait>> _discoveredTraits = new Dictionary<string, IList<TestTrait>>(StringComparer.Ordinal);
    private readonly HashSet<string> _announcedNodeUids = new HashSet<string>(StringComparer.Ordinal);
    private readonly NameFilter? _classes;
    private readonly NameFilter? _methods;
    private WorkerSession? _workerSession;
    private TestMethodMetadataResolver _metadataResolver = TestMethodMetadataResolver.Empty;
    private string? _targetAssemblyPath;
    private string? _assemblyFullName;
    private string? _configPath;

    public XunitV1BridgeTestFramework(ITestFrameworkCapabilities capabilities, IServiceProvider serviceProvider)
    {
        _capabilities = capabilities;
        _commandLineOptions = serviceProvider.GetCommandLineOptions();
        _classes = GetNameFilter(BridgeCommandLineOptionsProvider.ClassOptionName);
        _methods = GetNameFilter(BridgeCommandLineOptionsProvider.MethodOptionName);

        NameFilter? GetNameFilter(string optionName)
        {
            return _commandLineOptions.TryGetOptionArgumentList(optionName, out string[]? names)
                ? new NameFilter(names)
                : null;
        }
    }

    public string Uid => "MtpClr2Bridge.XunitV1";

    public string Version => typeof(XunitV1BridgeTestFramework).Assembly.GetName().Version?.ToString() ?? "0.1.0";

    public string DisplayName => "MtpClr2Bridge for xUnit 1.x (CLR 2.0)";

    public string Description => "Executes xUnit 1.9.2 tests on CLR 2.0 (.NET Framework 3.5).";

    public Type[] DataTypesProduced =>
    [
        typeof(TestNodeUpdateMessage),
    ];

    public Task<bool> IsEnabledAsync() => Task.FromResult(true);

    public async Task<CreateTestSessionResult> CreateTestSessionAsync(CreateTestSessionContext context)
    {
        try
        {
            string? targetPath = GetSingleOption(BridgeCommandLineOptionsProvider.TargetOptionName);
            if (string.IsNullOrEmpty(targetPath))
            {
                return new CreateTestSessionResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"Required option '--{BridgeCommandLineOptionsProvider.TargetOptionName}' was not specified.",
                };
            }

            string fullTargetPath = Path.GetFullPath(targetPath);
            if (!File.Exists(fullTargetPath))
            {
                return new CreateTestSessionResult
                {
                    IsSuccess = false,
                    ErrorMessage = $"Target test assembly was not found: '{fullTargetPath}'.",
                };
            }

            string? externalPipeName = GetSingleOption(BridgeCommandLineOptionsProvider.PipeOptionName);
            _targetAssemblyPath = fullTargetPath;
            _assemblyFullName = ResolveAssemblyFullName(fullTargetPath);
            _configPath = GetSingleOption(BridgeCommandLineOptionsProvider.ConfigOptionName);
            _metadataResolver = TestMethodMetadataResolver.Create(fullTargetPath);

            if (externalPipeName is { Length: > 0 })
            {
                _workerSession = await WorkerSession.ConnectExternalAsync(externalPipeName, context.CancellationToken).ConfigureAwait(false);
            }
            else
            {
                string? requestedArch = GetSingleOption(BridgeCommandLineOptionsProvider.ArchOptionName);
                string arch = PeArchitectureDetector.ResolveArchitecture(fullTargetPath, requestedArch);
                string? workerBaseDir = GetSingleOption(BridgeCommandLineOptionsProvider.WorkerDirOptionName);
                string workerExePath = ResolveWorkerExePath(workerBaseDir, arch);
                string workingDirectory = Path.GetDirectoryName(fullTargetPath) ?? Environment.CurrentDirectory;
                _workerSession = await WorkerSession.StartAsync(workerExePath, workingDirectory, context.CancellationToken).ConfigureAwait(false);
            }

            return new CreateTestSessionResult { IsSuccess = true };
        }
        catch (Exception ex)
        {
            return new CreateTestSessionResult
            {
                IsSuccess = false,
                ErrorMessage = ex.Message,
            };
        }

        string? GetSingleOption(string optionName)
        {
            if (_commandLineOptions.TryGetOptionArgumentList(optionName, out string[]? values)
                && values != null
                && values.Length > 0)
            {
                return values[0];
            }

            return null;
        }

        static string ResolveWorkerExePath(string? configuredBaseDir, string arch)
        {
            const string WorkerExeName = "MtpClr2Bridge.XunitV1.Worker.exe";
            List<string> candidates = new List<string>();

            if (!string.IsNullOrEmpty(configuredBaseDir))
            {
                candidates.Add(Path.Combine(configuredBaseDir, arch, WorkerExeName));
                candidates.Add(Path.Combine(configuredBaseDir, WorkerExeName));
            }

            string hostDir = AppContext.BaseDirectory;
            // Packaged layout: tools/host/ -> tools/worker/<arch>/
            candidates.Add(Path.GetFullPath(Path.Combine(hostDir, "..", "worker", arch, WorkerExeName)));
            // Same directory fallback
            candidates.Add(Path.Combine(hostDir, "worker", arch, WorkerExeName));

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException(
                $"CLR 2.0 worker ({arch}) was not found. Checked: {string.Join("; ", candidates.ToArray())}");
        }

        static string ResolveAssemblyFullName(string assemblyPath)
        {
            try
            {
                return AssemblyName.GetAssemblyName(assemblyPath).FullName;
            }
            catch (Exception)
            {
                return Path.GetFileNameWithoutExtension(assemblyPath);
            }
        }
    }

    public async Task ExecuteRequestAsync(ExecuteRequestContext context)
    {
        try
        {
            if (_workerSession == null || _targetAssemblyPath == null || _assemblyFullName == null)
            {
                throw new InvalidOperationException("Worker session has not been initialized.");
            }

            switch (context.Request)
            {
                case DiscoverTestExecutionRequest discoverRequest:
                    await HandleDiscoverAsync(context, discoverRequest.Session.SessionUid, _workerSession, _targetAssemblyPath, _assemblyFullName, _configPath).ConfigureAwait(false);
                    break;

                case RunTestExecutionRequest runRequest:
                    await HandleRunAsync(context, runRequest, _workerSession, _targetAssemblyPath, _assemblyFullName, _configPath).ConfigureAwait(false);
                    break;

                default:
                    throw new NotSupportedException($"Unsupported execution request: {context.Request.GetType().FullName}");
            }
        }
        catch (Exception ex) when (!context.CancellationToken.IsCancellationRequested)
        {
            // An exception that leaves this method ends the host without a readable message, so report it as an error node.
            await PublishErrorAsync(context, context.Request.Session.SessionUid, "The test request could not be completed.", ex.Message, ex.StackTrace).ConfigureAwait(false);
        }
        finally
        {
            context.Complete();
        }
    }

    public Task<CloseTestSessionResult> CloseTestSessionAsync(CloseTestSessionContext context)
    {
        _workerSession?.Dispose();
        _workerSession = null;
        _metadataResolver = TestMethodMetadataResolver.Empty;
        _discoveredTraits.Clear();
        _announcedNodeUids.Clear();
        return Task.FromResult(new CloseTestSessionResult { IsSuccess = true });
    }

    private async Task HandleDiscoverAsync(
        ExecuteRequestContext context,
        SessionUid sessionUid,
        WorkerSession workerSession,
        string targetAssemblyPath,
        string assemblyFullName,
        string? configPath)
    {
        workerSession.WriteMessage(new DiscoverRequestMessage(targetAssemblyPath, configPath));

        while (true)
        {
            BridgeMessage? message = await workerSession.ReadMessageAsync(context.CancellationToken).ConfigureAwait(false);
            if (message == null)
            {
                throw new EndOfStreamException("CLR 2.0 worker disconnected unexpectedly during discovery. " + workerSession.DescribeExit());
            }

            switch (message)
            {
                case TestDiscoveredMessage discovered when MatchesName(discovered):
                    _discoveredTraits[discovered.Id] = discovered.Traits;
                    _announcedNodeUids.Add(discovered.Id);
                    TestNode node = CreateDiscoveredNode(discovered, assemblyFullName);
                    await context.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(sessionUid, node)).ConfigureAwait(false);
                    break;

                case DiscoveryCompletedMessage completed:
                    if (!string.IsNullOrEmpty(completed.ErrorMessage))
                    {
                        throw new InvalidOperationException("xUnit 1.x discovery failed: " + completed.ErrorMessage);
                    }

                    return;

                case ErrorMessage error:
                    throw new InvalidOperationException(error.Message + (error.Details != null ? Environment.NewLine + error.Details : string.Empty));
            }
        }

        TestNode CreateDiscoveredNode(TestDiscoveredMessage discovered, string fullAssemblyName)
        {
            List<IProperty> metadata = BuildMetadataProperties(fullAssemblyName, discovered.TypeName, discovered.MethodName, discovered.Traits);
            List<IProperty> properties = new List<IProperty>(metadata.Count + 1)
            {
                DiscoveredTestNodeStateProperty.CachedInstance,
            };
            properties.AddRange(metadata);

            return new TestNode
            {
                Uid = new TestNodeUid(discovered.Id),
                DisplayName = string.IsNullOrEmpty(discovered.DisplayName) ? discovered.Id : discovered.DisplayName,
                Properties = new PropertyBag(properties.ToArray()),
            };
        }
    }

    private async Task HandleRunAsync(
        ExecuteRequestContext context,
        RunTestExecutionRequest runRequest,
        WorkerSession workerSession,
        string targetAssemblyPath,
        string assemblyFullName,
        string? configPath)
    {
        SessionUid sessionUid = runRequest.Session.SessionUid;
        string assemblySimpleName = Path.GetFileNameWithoutExtension(targetAssemblyPath);

        (bool hasFilter, List<string> selectedTestIds) = await ResolveSelectedTestIdsAsync(
            runRequest.Filter,
            workerSession,
            targetAssemblyPath,
            configPath,
            assemblySimpleName,
            assemblyFullName,
            context.CancellationToken).ConfigureAwait(false);

        if (hasFilter && selectedTestIds.Count == 0)
        {
            return;
        }

        TestStartingMessage? runningTest = null;
        Dictionary<string, DateTimeOffset> startTimes = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        workerSession.WriteMessage(new RunRequestMessage(targetAssemblyPath, configPath, selectedTestIds));

        while (true)
        {
            BridgeMessage? message = await workerSession.ReadMessageAsync(context.CancellationToken).ConfigureAwait(false);
            if (message == null)
            {
                await PublishCrashAsync(runningTest, workerSession.DescribeExit()).ConfigureAwait(false);
                return;
            }

            switch (message)
            {
                case TestStartingMessage starting:
                    startTimes[starting.Id] = DateTimeOffset.UtcNow;
                    runningTest = starting;
                    break;

                case TestPassedMessage passed:
                    runningTest = null;
                    await PublishPassedAsync(context, sessionUid, passed, startTimes).ConfigureAwait(false);
                    break;

                case TestFailedMessage failed:
                    runningTest = null;
                    await PublishFailedAsync(context, sessionUid, failed, startTimes).ConfigureAwait(false);
                    break;

                case TestSkippedMessage skipped:
                    runningTest = null;
                    await PublishSkippedAsync(context, sessionUid, skipped).ConfigureAwait(false);
                    break;

                case ErrorMessage error:
                    await PublishErrorAsync(context, sessionUid, error.Message, error.Message, error.Details).ConfigureAwait(false);
                    break;

                case RunCompletedMessage completed:
                    if (!string.IsNullOrEmpty(completed.ErrorMessage))
                    {
                        throw new InvalidOperationException("xUnit 1.x execution failed: " + completed.ErrorMessage);
                    }

                    return;
            }
        }

        async Task PublishPassedAsync(
            ExecuteRequestContext requestContext,
            SessionUid uid,
            TestPassedMessage passed,
            Dictionary<string, DateTimeOffset> starts)
        {
            string displayName = string.IsNullOrEmpty(passed.DisplayName) ? passed.Id : passed.DisplayName;
            List<IProperty> metadata = BuildMetadataProperties(assemblyFullName, passed.TypeName, passed.MethodName, FindTraits(passed.Id));
            await EnsureDiscoveredAsync(requestContext, uid, passed.Id, displayName, metadata).ConfigureAwait(false);

            List<IProperty> properties = new List<IProperty>(metadata.Count + 3)
            {
                PassedTestNodeStateProperty.CachedInstance,
                CreateTimingProperty(passed.Id, passed.DurationSeconds, starts),
            };
            properties.AddRange(metadata);

            if (passed.Output != null && passed.Output.Length > 0)
            {
                properties.Add(new StandardOutputProperty(passed.Output));
            }

            TestNode node = new TestNode
            {
                Uid = new TestNodeUid(passed.Id),
                DisplayName = displayName,
                Properties = new PropertyBag(properties.ToArray()),
            };
            await requestContext.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(uid, node)).ConfigureAwait(false);
        }

        async Task PublishFailedAsync(
            ExecuteRequestContext requestContext,
            SessionUid uid,
            TestFailedMessage failed,
            Dictionary<string, DateTimeOffset> starts)
        {
            string displayName = string.IsNullOrEmpty(failed.DisplayName) ? failed.Id : failed.DisplayName;
            List<IProperty> metadata = BuildMetadataProperties(assemblyFullName, failed.TypeName, failed.MethodName, FindTraits(failed.Id));
            await EnsureDiscoveredAsync(requestContext, uid, failed.Id, displayName, metadata).ConfigureAwait(false);

            string exceptionHeader = string.IsNullOrEmpty(failed.ExceptionType)
                ? (failed.Message ?? "Test failed.")
                : $"{failed.ExceptionType}: {failed.Message}";

            RemoteTestFailureException exception = new RemoteTestFailureException(exceptionHeader, failed.StackTrace);

            List<IProperty> properties = new List<IProperty>(metadata.Count + 3)
            {
                new FailedTestNodeStateProperty(exception),
                CreateTimingProperty(failed.Id, failed.DurationSeconds, starts),
            };
            properties.AddRange(metadata);

            if (failed.Output != null && failed.Output.Length > 0)
            {
                properties.Add(new StandardOutputProperty(failed.Output));
            }

            TestNode node = new TestNode
            {
                Uid = new TestNodeUid(failed.Id),
                DisplayName = displayName,
                Properties = new PropertyBag(properties.ToArray()),
            };
            await requestContext.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(uid, node)).ConfigureAwait(false);
        }

        async Task PublishSkippedAsync(
            ExecuteRequestContext requestContext,
            SessionUid uid,
            TestSkippedMessage skipped)
        {
            string displayName = string.IsNullOrEmpty(skipped.DisplayName) ? skipped.Id : skipped.DisplayName;
            List<IProperty> metadata = BuildMetadataProperties(assemblyFullName, skipped.TypeName, skipped.MethodName, FindTraits(skipped.Id));
            await EnsureDiscoveredAsync(requestContext, uid, skipped.Id, displayName, metadata).ConfigureAwait(false);

            List<IProperty> properties = new List<IProperty>(metadata.Count + 1)
            {
                new SkippedTestNodeStateProperty(skipped.Reason ?? string.Empty),
            };
            properties.AddRange(metadata);

            TestNode node = new TestNode
            {
                Uid = new TestNodeUid(skipped.Id),
                DisplayName = displayName,
                Properties = new PropertyBag(properties.ToArray()),
            };
            await requestContext.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(uid, node)).ConfigureAwait(false);
        }

        async Task PublishCrashAsync(TestStartingMessage? crashed, string exitDescription)
        {
            const string Summary = "The test process exited unexpectedly. Any remaining tests were not run.";
            string message = Summary + Environment.NewLine + exitDescription;
            if (crashed == null)
            {
                await PublishErrorAsync(context, sessionUid, Summary, message, details: null).ConfigureAwait(false);
                return;
            }

            string displayName = string.IsNullOrEmpty(crashed.DisplayName) ? crashed.Id : crashed.DisplayName;
            List<IProperty> metadata = BuildMetadataProperties(assemblyFullName, crashed.TypeName, crashed.MethodName, FindTraits(crashed.Id));
            await EnsureDiscoveredAsync(context, sessionUid, crashed.Id, displayName, metadata).ConfigureAwait(false);

            double elapsedSeconds = (DateTimeOffset.UtcNow - startTimes[crashed.Id]).TotalSeconds;
            List<IProperty> properties = new List<IProperty>(metadata.Count + 2)
            {
                new ErrorTestNodeStateProperty(new RemoteTestFailureException(message, remoteStackTrace: null)),
                CreateTimingProperty(crashed.Id, elapsedSeconds, startTimes),
            };
            properties.AddRange(metadata);

            TestNode node = new TestNode
            {
                Uid = new TestNodeUid(crashed.Id),
                DisplayName = displayName,
                Properties = new PropertyBag(properties.ToArray()),
            };
            await context.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(sessionUid, node)).ConfigureAwait(false);
        }

        async Task EnsureDiscoveredAsync(
            ExecuteRequestContext requestContext,
            SessionUid uid,
            string id,
            string displayName,
            List<IProperty> metadata)
        {
            if (!_announcedNodeUids.Add(id))
            {
                return;
            }

            List<IProperty> discoveredProperties = new List<IProperty>(metadata.Count + 1)
            {
                DiscoveredTestNodeStateProperty.CachedInstance,
            };
            discoveredProperties.AddRange(metadata);

            TestNode discoveredNode = new TestNode
            {
                Uid = new TestNodeUid(id),
                DisplayName = displayName,
                Properties = new PropertyBag(discoveredProperties.ToArray()),
            };
            await requestContext.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(uid, discoveredNode)).ConfigureAwait(false);
        }

        IList<TestTrait>? FindTraits(string id)
        {
            if (_discoveredTraits.TryGetValue(id, out IList<TestTrait>? traits))
            {
                return traits;
            }

            int hashIndex = id.IndexOf('#');
            if (hashIndex > 0 && _discoveredTraits.TryGetValue(id.Substring(0, hashIndex), out traits))
            {
                return traits;
            }

            return null;
        }

        static TimingProperty CreateTimingProperty(string id, double durationSeconds, Dictionary<string, DateTimeOffset> starts)
        {
            DateTimeOffset endTime = DateTimeOffset.UtcNow;
            TimeSpan duration = TimeSpan.FromSeconds(durationSeconds >= 0 ? durationSeconds : 0);
            DateTimeOffset startTime = starts.TryGetValue(id, out DateTimeOffset recorded)
                ? recorded
                : endTime - duration;
            return new TimingProperty(new TimingInfo(startTime, endTime, duration));
        }
    }

    private Task PublishErrorAsync(ExecuteRequestContext context, SessionUid sessionUid, string displayName, string message, string? details)
    {
        TestNode node = new TestNode
        {
            Uid = new TestNodeUid("error:" + Guid.NewGuid().ToString("N")),
            DisplayName = displayName,
            Properties = new PropertyBag(new ErrorTestNodeStateProperty(new RemoteTestFailureException(message, details))),
        };
        return context.MessageBus.PublishAsync(this, new TestNodeUpdateMessage(sessionUid, node));
    }

    private bool MatchesName(TestDiscoveredMessage test)
    {
        return (_classes == null || _classes.Matches(test.TypeName))
            && (_methods == null || _methods.Matches(test.Id));
    }

    private async Task<(bool HasFilter, List<string> SelectedIds)> ResolveSelectedTestIdsAsync(
        ITestExecutionFilter? filter,
        WorkerSession workerSession,
        string targetAssemblyPath,
        string? configPath,
        string assemblySimpleName,
        string assemblyFullName,
        CancellationToken cancellationToken)
    {
        List<string> selected = new List<string>();
        bool hasNames = _classes != null || _methods != null;
        HashSet<string>? requestedIds = null;
        if (filter is TestNodeUidListFilter uidListFilter)
        {
            if (hasNames)
            {
                requestedIds = new HashSet<string>(StringComparer.Ordinal);
            }

            foreach (TestNodeUid uid in uidListFilter.TestNodeUids)
            {
                if (requestedIds == null)
                {
                    selected.Add(uid.Value);
                }
                else
                {
                    int index = uid.Value.IndexOf('#');
                    requestedIds.Add(index > 0 ? uid.Value.Substring(0, index) : uid.Value);
                }
            }

            if (!hasNames)
            {
                return (true, selected);
            }
        }

#pragma warning disable TPEXP
        if (!hasNames && filter is not TreeNodeFilter)
        {
            return (false, selected);
        }

        workerSession.WriteMessage(new DiscoverRequestMessage(targetAssemblyPath, configPath));
        while (true)
        {
            BridgeMessage? message = await workerSession.ReadMessageAsync(cancellationToken).ConfigureAwait(false);
            if (message == null)
            {
                throw new EndOfStreamException("CLR 2.0 worker disconnected unexpectedly while filtering tests. " + workerSession.DescribeExit());
            }

            switch (message)
            {
                case TestDiscoveredMessage discovered when MatchesName(discovered):
                    _discoveredTraits[discovered.Id] = discovered.Traits;
                    if (requestedIds != null && !requestedIds.Contains(discovered.Id))
                    {
                        break;
                    }

                    if (filter is not TreeNodeFilter treeFilter)
                    {
                        selected.Add(discovered.Id);
                        break;
                    }

                    (string namespaceName, string className) = SplitTypeName(discovered.TypeName);
                    string filterPath = $"/{assemblySimpleName}/{namespaceName}/{className}/{discovered.MethodName}";
                    PropertyBag properties = new PropertyBag(BuildMetadataProperties(assemblyFullName, discovered.TypeName, discovered.MethodName, discovered.Traits).ToArray());
                    if (treeFilter.MatchesFilter(filterPath, properties))
                    {
                        selected.Add(discovered.Id);
                    }

                    break;

                case ErrorMessage error:
                    throw new InvalidOperationException(error.Message);

                case DiscoveryCompletedMessage completed:
                    if (!string.IsNullOrEmpty(completed.ErrorMessage))
                    {
                        throw new InvalidOperationException("xUnit 1.x discovery failed: " + completed.ErrorMessage);
                    }

                    return (true, selected);
            }
        }
#pragma warning restore TPEXP
    }

    private List<IProperty> BuildMetadataProperties(
        string assemblyFullName,
        string typeName,
        string methodName,
        IList<TestTrait>? traits)
    {
        TestMethodIdentifierProperty identifier;
        TestFileLocationProperty? fileLocation = null;

        if (_metadataResolver.TryResolve(typeName, methodName, out ResolvedTestMethodMetadata? resolved)
            && resolved != null)
        {
            identifier = new TestMethodIdentifierProperty(
                assemblyFullName,
                resolved.Namespace,
                resolved.TypeName,
                resolved.MethodName,
                resolved.MethodArity,
                resolved.ParameterTypeFullNames,
                resolved.ReturnTypeFullName);
            fileLocation = resolved.FileLocation;
        }
        else
        {
            (string namespaceName, string className) = SplitTypeName(typeName);
            identifier = new TestMethodIdentifierProperty(
                assemblyFullName,
                namespaceName,
                className,
                methodName,
                methodArity: 0,
                parameterTypeFullNames: Array.Empty<string>(),
                returnTypeFullName: "System.Void");
        }

        List<IProperty> properties = new List<IProperty>
        {
            identifier,
        };

        if (fileLocation != null)
        {
            properties.Add(fileLocation);
        }

        if (traits != null)
        {
            foreach (TestTrait trait in traits)
            {
                properties.Add(new TestMetadataProperty(trait.Key, trait.Value));
            }
        }

        return properties;
    }

    private static (string NamespaceName, string ClassName) SplitTypeName(string fullTypeName)
    {
        int lastDot = fullTypeName.LastIndexOf('.');
        if (lastDot <= 0)
        {
            return (string.Empty, fullTypeName);
        }

        return (fullTypeName.Substring(0, lastDot), fullTypeName.Substring(lastDot + 1));
    }

    private sealed class RemoteTestFailureException : Exception
    {
        private readonly string? _remoteStackTrace;

        public RemoteTestFailureException(string message, string? remoteStackTrace)
            : base(message)
        {
            _remoteStackTrace = remoteStackTrace;
        }

        public override string? StackTrace => _remoteStackTrace;
    }

    private sealed class NameFilter
    {
        private readonly HashSet<string> _exactNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Regex> _patterns = [];

        internal NameFilter(string[] names)
        {
            foreach (string name in names)
            {
                if (name.IndexOf('*') < 0)
                {
                    _exactNames.Add(name);
                    continue;
                }

                string pattern = Regex.Escape(name).Replace(@"\*", ".*");
                _patterns.Add(new Regex(
                    $@"\A{pattern}\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
                    TimeSpan.FromSeconds(1)));
            }
        }

        internal bool Matches(string name)
        {
            if (_exactNames.Contains(name))
            {
                return true;
            }

            foreach (Regex pattern in _patterns)
            {
                if (pattern.IsMatch(name))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
