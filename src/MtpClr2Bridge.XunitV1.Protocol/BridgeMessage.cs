using System.Collections.Generic;

namespace MtpClr2Bridge.XunitV1.Protocol;

public sealed class TestTrait
{
    public TestTrait(string key, string value)
    {
        Key = key;
        Value = value;
    }

    public string Key { get; }

    public string Value { get; }
}

public abstract class BridgeMessage
{
    public abstract string Kind { get; }
}

public sealed class DiscoverRequestMessage : BridgeMessage
{
    public const string MessageKind = "discover_request";

    public DiscoverRequestMessage(string assemblyPath, string? configPath)
    {
        AssemblyPath = assemblyPath;
        ConfigPath = configPath;
    }

    public override string Kind => MessageKind;

    public string AssemblyPath { get; }

    public string? ConfigPath { get; }
}

public sealed class RunRequestMessage : BridgeMessage
{
    public const string MessageKind = "run_request";

    public RunRequestMessage(string assemblyPath, string? configPath, IList<string> selectedTestIds)
    {
        AssemblyPath = assemblyPath;
        ConfigPath = configPath;
        SelectedTestIds = selectedTestIds;
    }

    public override string Kind => MessageKind;

    public string AssemblyPath { get; }

    public string? ConfigPath { get; }

    public IList<string> SelectedTestIds { get; }
}

public sealed class ShutdownRequestMessage : BridgeMessage
{
    public const string MessageKind = "shutdown_request";

    public override string Kind => MessageKind;
}

public sealed class TestDiscoveredMessage : BridgeMessage
{
    public const string MessageKind = "test_discovered";

    public TestDiscoveredMessage(
        string id,
        string typeName,
        string methodName,
        string displayName,
        IList<TestTrait> traits)
    {
        Id = id;
        TypeName = typeName;
        MethodName = methodName;
        DisplayName = displayName;
        Traits = traits;
    }

    public override string Kind => MessageKind;

    public string Id { get; }

    public string TypeName { get; }

    public string MethodName { get; }

    public string DisplayName { get; }

    public IList<TestTrait> Traits { get; }
}

public sealed class DiscoveryCompletedMessage : BridgeMessage
{
    public const string MessageKind = "discovery_completed";

    public DiscoveryCompletedMessage(int totalCount, string? errorMessage)
    {
        TotalCount = totalCount;
        ErrorMessage = errorMessage;
    }

    public override string Kind => MessageKind;

    public int TotalCount { get; }

    public string? ErrorMessage { get; }
}

public sealed class TestStartingMessage : BridgeMessage
{
    public const string MessageKind = "test_starting";

    public TestStartingMessage(string id, string typeName, string methodName, string displayName)
    {
        Id = id;
        TypeName = typeName;
        MethodName = methodName;
        DisplayName = displayName;
    }

    public override string Kind => MessageKind;

    public string Id { get; }

    public string TypeName { get; }

    public string MethodName { get; }

    public string DisplayName { get; }
}

public sealed class TestPassedMessage : BridgeMessage
{
    public const string MessageKind = "test_passed";

    public TestPassedMessage(
        string id,
        string typeName,
        string methodName,
        string displayName,
        double durationSeconds,
        string? output)
    {
        Id = id;
        TypeName = typeName;
        MethodName = methodName;
        DisplayName = displayName;
        DurationSeconds = durationSeconds;
        Output = output;
    }

    public override string Kind => MessageKind;

    public string Id { get; }

    public string TypeName { get; }

    public string MethodName { get; }

    public string DisplayName { get; }

    public double DurationSeconds { get; }

    public string? Output { get; }
}

public sealed class TestFailedMessage : BridgeMessage
{
    public const string MessageKind = "test_failed";

    public TestFailedMessage(
        string id,
        string typeName,
        string methodName,
        string displayName,
        double durationSeconds,
        string? exceptionType,
        string? message,
        string? stackTrace,
        string? output)
    {
        Id = id;
        TypeName = typeName;
        MethodName = methodName;
        DisplayName = displayName;
        DurationSeconds = durationSeconds;
        ExceptionType = exceptionType;
        Message = message;
        StackTrace = stackTrace;
        Output = output;
    }

    public override string Kind => MessageKind;

    public string Id { get; }

    public string TypeName { get; }

    public string MethodName { get; }

    public string DisplayName { get; }

    public double DurationSeconds { get; }

    public string? ExceptionType { get; }

    public string? Message { get; }

    public string? StackTrace { get; }

    public string? Output { get; }
}

public sealed class TestSkippedMessage : BridgeMessage
{
    public const string MessageKind = "test_skipped";

    public TestSkippedMessage(string id, string typeName, string methodName, string displayName, string? reason)
    {
        Id = id;
        TypeName = typeName;
        MethodName = methodName;
        DisplayName = displayName;
        Reason = reason;
    }

    public override string Kind => MessageKind;

    public string Id { get; }

    public string TypeName { get; }

    public string MethodName { get; }

    public string DisplayName { get; }

    public string? Reason { get; }
}

public sealed class RunCompletedMessage : BridgeMessage
{
    public const string MessageKind = "run_completed";

    public RunCompletedMessage(
        int totalCount,
        int passedCount,
        int failedCount,
        int skippedCount,
        string? errorMessage)
    {
        TotalCount = totalCount;
        PassedCount = passedCount;
        FailedCount = failedCount;
        SkippedCount = skippedCount;
        ErrorMessage = errorMessage;
    }

    public override string Kind => MessageKind;

    public int TotalCount { get; }

    public int PassedCount { get; }

    public int FailedCount { get; }

    public int SkippedCount { get; }

    public string? ErrorMessage { get; }
}

public sealed class ErrorMessage : BridgeMessage
{
    public const string MessageKind = "error";

    public ErrorMessage(string message, string? details)
    {
        Message = message;
        Details = details;
    }

    public override string Kind => MessageKind;

    public string Message { get; }

    public string? Details { get; }
}
