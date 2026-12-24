using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TileRidge.Avalonia.Vulkan;
using TileRidge.Samples;

namespace TileRidge.Sample.Avalonia.Vulkan;

static class Program
{
    [STAThread]
    static void Main(string[] args) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Required, not a preference: in Avalonia's default ANGLE mode the compositor accepts
            // only Direct3D 11 texture handles, and a Vulkan image cannot be handed over as one.
            .With(new Win32PlatformOptions { RenderingMode = new[] { Win32RenderingMode.Vulkan } })
            .LogToTrace(global::Avalonia.Logging.LogEventLevel.Warning)
            .StartWithClassicDesktopLifetime(args);
}

/// <summary>
/// The Vulkan sample: the same panel every sample shares, over a map drawn with Vulkan.
///
/// Only what is particular to this backend lives here — whether the device started, how many
/// frames the compositor took, and reading a frame back from the image the renderer owns.
/// Everything else comes from <see cref="MapSamplePanel"/>, so a control added for OpenGL
/// appears here too.
/// </summary>
class App : Application
{
    private readonly TileRidgeVulkanControl _map = new()
    {
        Validate = Environment.GetEnvironmentVariable("TILERIDGE_VK_VALIDATE") == "1",
    };
    private readonly TextBlock _vulkanStatus = new()
    {
        Foreground = Brushes.LightGreen, FontFamily = new FontFamily("Consolas"),
        FontSize = 11, TextWrapping = TextWrapping.Wrap,
    };

    public override void Initialize() => Styles.Add(new global::Avalonia.Themes.Fluent.FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var args = Environment.GetCommandLineArgs();
        string? Arg(string name)
        {
            var i = Array.IndexOf(args, "--" + name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        var panel = new MapSamplePanel(_map);
        var saveNote = new TextBlock
        {
            Foreground = Brushes.Gainsboro, FontSize = 11, TextWrapping = TextWrapping.Wrap,
        };
        var extras = new List<Control>
        {
            new TextBlock
            {
                Text = "Vulkan", Foreground = Brushes.White,
                FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0),
            },
            _vulkanStatus,
            saveNote,
        };

        var content = panel.Build(Arg("at"), Arg("basemap"), Arg("shade"), extras);
        // The disk goes in the corner of the map beside the pen, not into a settings group:
        // saving a frame is something you do while looking at the frame.
        panel.CornerBar.Children.Insert(0, BuildSaveFrameButton(saveNote));

        _map.Ready += (caps, failure) => Dispatcher.UIThread.Post(() =>
        {
            panel.ContextInfo.Text = caps?.ToString() ?? "";
            if (failure is not null)
            {
                _vulkanStatus.Foreground = Brushes.Salmon;
                _vulkanStatus.Text = "Vulkan map unavailable:\n" + failure;
            }
            Console.WriteLine($"[TileRidge] {(failure is null ? caps?.ToString() : "unavailable: " + failure)}");
        });
        _map.PresentFailed += reason => Dispatcher.UIThread.Post(() =>
        {
            _vulkanStatus.Foreground = Brushes.Salmon;
            _vulkanStatus.Text = reason;
        });

        var window = new Window
        {
            Width = 1180, Height = 820,
            Title = "TileRidge — Avalonia on Vulkan",
            Background = Brushes.Black,
            Content = content,
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            if (_map.Unavailable is not null) return;
            _vulkanStatus.Text = $"presented {_map.PresentedFrames}  failed {_map.PresentFailures}"
                               + (_map.Device is { } d ? $"\nray query: {(d.Context.SupportsRayQuery ? "yes" : "no")}" : "");
        };
        timer.Start();

        window.Opened += (_, _) => _map.FocusMap();
        if (ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = window;
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Reads the frame back out of the image the renderer owns.
    ///
    /// Particular to this backend because it is the backend that has one: the Vulkan device
    /// draws into images it holds rather than into a surface the window owns, which is also what
    /// lets it be checked without photographing a desktop.
    /// </summary>
    private Button BuildSaveFrameButton(TextBlock note)
    {
        var save = new Button
        {
            Content = "\U0001F4BE",
            FontSize = 15,
            Padding = new Thickness(8, 0, 8, 3),
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 28)),
            Foreground = Brushes.White,
        };
        ToolTip.SetTip(save, "Save this frame as a PNG.");
        save.Click += (_, _) =>
        {
            var device = _map.Device;
            if (device is null) { note.Text = "no device"; return; }
            var w = device.Target.Width;
            var h = device.Target.Height;
            if (w == 0) { note.Text = "nothing rendered yet"; return; }

            var pixels = new byte[w * h * 4];
            device.Readback(pixels);
            var path = Path.Combine(Path.GetTempPath(), $"tileridge-vulkan-{DateTime.Now:HHmmss}.png");
            var info = new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
            using (var bmp = new SkiaSharp.SKBitmap())
            {
                var pin = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    bmp.InstallPixels(info, pin.AddrOfPinnedObject(), w * 4);
                    using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                    using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
                    using var fs = File.Create(path);
                    data.SaveTo(fs);
                }
                finally { pin.Free(); }
            }
            note.Text = $"{w}x{h} written to\n{path}";
            Console.WriteLine("saved " + path);
        };
        return save;
    }
}
