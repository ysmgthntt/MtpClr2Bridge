using System.Threading.Tasks;
using Microsoft.Testing.Platform.Builder;

namespace MtpClr2Bridge.XunitV1.Host;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(args).ConfigureAwait(false);
        builder.CommandLine.AddProvider(() => new BridgeCommandLineOptionsProvider());
        builder.RegisterTestFramework(
            _ => new XunitV1BridgeCapabilities(),
            (capabilities, serviceProvider) => new XunitV1BridgeTestFramework(capabilities, serviceProvider));

        using ITestApplication app = await builder.BuildAsync().ConfigureAwait(false);
        return await app.RunAsync().ConfigureAwait(false);
    }
}
