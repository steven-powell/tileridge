using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(TileRidge.Avalonia.Tests.TestAppBuilder))]

namespace TileRidge.Avalonia.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
