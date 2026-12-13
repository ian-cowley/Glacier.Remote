using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(Glacier.Remote.Tests.TestAppBuilder))]
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Glacier.Remote.Tests;

public static class TestAppBuilder
{
    public static string TestConfigDirectory { get; private set; } = "";

    [ModuleInitializer]
    internal static void InitTestEnvironment()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR")))
        {
            TestConfigDirectory = Path.Combine(
                Path.GetTempPath(),
                $"glacier_remote_test_cfg_{Environment.ProcessId}");
            Directory.CreateDirectory(TestConfigDirectory);
            Environment.SetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR", TestConfigDirectory);
        }
        else
        {
            TestConfigDirectory = Environment.GetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR")!;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Glacier.Remote.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });
}
