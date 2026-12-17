using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Testing.Platform.CommandLine;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.CommandLine;

namespace MtpClr2Bridge.XunitV1.Host;

internal sealed class BridgeCommandLineOptionsProvider : ICommandLineOptionsProvider
{
    internal const string ClassOptionName = "filter-class";
    internal const string MethodOptionName = "filter-method";
    public const string TargetOptionName = "xunit1-target";
    public const string ArchOptionName = "xunit1-arch";
    public const string WorkerDirOptionName = "xunit1-worker-dir";
    public const string PipeOptionName = "xunit1-pipe";
    public const string ConfigOptionName = "xunit1-config";

    public string Uid => nameof(BridgeCommandLineOptionsProvider);

    public string Version => typeof(BridgeCommandLineOptionsProvider).Assembly.GetName().Version?.ToString() ?? "0.1.0";

    public string DisplayName => "MtpClr2Bridge.XunitV1 Command Line Options";

    public string Description => "Provides target assembly and CLR 2.0 worker options for MtpClr2Bridge.XunitV1.";

    public Task<bool> IsEnabledAsync() => Task.FromResult(true);

    public IReadOnlyCollection<CommandLineOption> GetCommandLineOptions()
    {
        return
        [
            new CommandLineOption(
                ClassOptionName,
                "Run tests in one or more fully qualified test classes. Use '*' to match zero or more characters.",
                ArgumentArity.OneOrMore,
                isHidden: false),
            new CommandLineOption(
                MethodOptionName,
                "Run one or more fully qualified test methods. Use '*' to match zero or more characters.",
                ArgumentArity.OneOrMore,
                isHidden: false),
            new CommandLineOption(
                TargetOptionName,
                "Path to the net35 xUnit 1.x test assembly.",
                ArgumentArity.ExactlyOne,
                isHidden: false),
            new CommandLineOption(
                ArchOptionName,
                "CLR 2.0 worker architecture (auto, x86, or x64).",
                ArgumentArity.ExactlyOne,
                isHidden: false),
            new CommandLineOption(
                WorkerDirOptionName,
                "Base directory containing x86 and x64 CLR 2.0 worker binaries.",
                ArgumentArity.ExactlyOne,
                isHidden: true),
            new CommandLineOption(
                PipeOptionName,
                "Optional named pipe name for an externally hosted CLR 2.0 worker.",
                ArgumentArity.ExactlyOne,
                isHidden: true),
            new CommandLineOption(
                ConfigOptionName,
                "Optional path to the test assembly configuration file.",
                ArgumentArity.ExactlyOne,
                isHidden: false),
        ];
    }

    public Task<ValidationResult> ValidateOptionArgumentsAsync(CommandLineOption commandOption, string[] arguments)
    {
        if (commandOption.Name == ArchOptionName && arguments.Length == 1)
        {
            string value = arguments[0].Trim().ToLowerInvariant();
            if (value != "auto" && value != "x86" && value != "x64")
            {
                return ValidationResult.InvalidTask($"Option '--{ArchOptionName}' must be 'auto', 'x86', or 'x64'.");
            }
        }

        return ValidationResult.ValidTask;
    }

    public Task<ValidationResult> ValidateCommandLineOptionsAsync(ICommandLineOptions commandLineOptions)
    {
        return ValidationResult.ValidTask;
    }
}
