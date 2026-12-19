using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(MapGl.Avalonia.Tests.TestAppBuilder))]

namespace MapGl.Avalonia.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
