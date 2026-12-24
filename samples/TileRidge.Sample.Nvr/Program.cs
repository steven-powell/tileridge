using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TileRidge.Avalonia;
using TileRidge.Camera;
using TileRidge.Geo;
using TileRidge.Scene;
using TileRidge.Terrain;
using TileRidge.Tiles;

namespace TileRidge.Sample.Nvr;

/// <summary>
/// Two map views side by side: an operator's map with a camera standing on it, and a second
/// view showing roughly what that camera sees.
///
/// <para>This is the shape an NVR needs. Move the camera or turn it on the left and the right
/// follows, because both are driven from one <see cref="MapCameraPose"/>.</para>
/// </summary>
internal static class Program
{
    public static void Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

internal sealed class App : Application
{
    private const string UserAgent = "TileRidge-Nvr/0.1 (+https://github.com/steven-powell/tileridge)";

    private readonly TileRidgeControl _plan = new();
    private readonly TileRidgeControl _camera = new();
    private MapCameraPose _pose;

    /// <summary>How bright the camera's own light is. Zero leaves the lights switched off.</summary>
    private double _lampIntensity;
    private TextBlock? _readout;

    public override void OnFrameworkInitializationCompleted()
    {
        // Robson Square, Vancouver: a camera eight metres up on the corner, looking across it.
        var at = GeoJson.ToMercator(-123.1207, 49.2827);
        _pose = new MapCameraPose(
            at.X, at.Y,
            HeightMetres: 8,
            BearingDegrees: 135,
            TiltDegrees: 18,
            FieldOfViewDegrees: 55,
            RangeMetres: 160);

        // One set of sources for both views. The two controls each build their own engine and
        // their own GL resources — their contexts are separate and cannot share a texture — but
        // sharing the sources means a tile is fetched and cached once rather than twice.
        var imagery = Basemaps.EsriWorldImagery(UserAgent);
        var terrain = TerrainSource.AwsTerrarium(UserAgent);

        foreach (var view in new[] { _plan, _camera })
        {
            view.Engine.SetTileSource(imagery);
            view.Engine.SetTerrainSource(terrain);
            view.Engine.TerrainOptions.Enabled = true;
            view.Engine.Camera.MaxPitch = MapCamera.PitchCeiling;
        }

        // The operator's map: straight down over the camera, far enough out to see its reach.
        _plan.Engine.Camera.CenterX = at.X;
        _plan.Engine.Camera.CenterY = at.Y;
        _plan.Engine.Camera.Resolution = 0.35;
        _plan.Engine.Camera.Pitch = 0;

        var panel = BuildControls();
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("*,Auto"),
        };
        Grid.SetColumn(_plan, 0); Grid.SetColumn(_camera, 1);
        Grid.SetColumnSpan(panel, 2); Grid.SetRow(panel, 1);
        grid.Children.Add(_plan);
        grid.Children.Add(_camera);
        grid.Children.Add(panel);

        var window = new Window
        {
            Title = "TileRidge — a camera on the map, and what it sees",
            Width = 1360, Height = 760,
            Background = new SolidColorBrush(Color.FromRgb(16, 19, 24)),
            Content = grid,
        };
        if (ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
            d.MainWindow = window;

        // The solve needs the view's pixel height, and the engine only learns that when it
        // first draws. Applied before then it solves against a height of one pixel and the
        // camera view comes out showing half a province. So it is re-applied whenever that
        // height changes, which covers the first layout, a window resize and a DPI change
        // alike.
        var appliedHeight = -1.0;
        var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        watch.Tick += (_, _) =>
        {
            var h = _camera.Engine.Camera.Height;
            if (h <= 0 || Math.Abs(h - appliedHeight) < 0.5) return;
            appliedHeight = h;
            Refresh();
        };
        watch.Start();

        Refresh();
        base.OnFrameworkInitializationCompleted();
    }

    private Control BuildControls()
    {
        var row = new WrapPanel { Margin = new Thickness(10, 6, 10, 8) };

        Slider Dial(string label, double min, double max, double value, Action<double> set)
        {
            var text = new TextBlock { Foreground = Brushes.Gainsboro, FontSize = 11, Text = label, Margin = new Thickness(10, 0, 4, 0) };
            var slider = new Slider { Minimum = min, Maximum = max, Value = value, Width = 150 };
            slider.PropertyChanged += (_, e) =>
            {
                if (e.Property != RangeBase.ValueProperty) return;
                set(slider.Value);
                Refresh();
            };
            row.Children.Add(text);
            row.Children.Add(slider);
            return slider;
        }

        Dial("Bearing", 0, 360, _pose.BearingDegrees, v => _pose = _pose with { BearingDegrees = v });
        Dial("Tilt down", 0, 89, _pose.TiltDegrees, v => _pose = _pose with { TiltDegrees = v });
        Dial("Height m", 2, 40, _pose.HeightMetres, v => _pose = _pose with { HeightMetres = v });
        Dial("Lens", 20, 100, _pose.FieldOfViewDegrees, v => _pose = _pose with { FieldOfViewDegrees = v });
        Dial("Range m", 20, 400, _pose.RangeMetres, v => _pose = _pose with { RangeMetres = v });

        // How light the whole map is. A floodlight at noon is invisible, so the thing that makes
        // the camera's own light worth looking at is being able to turn the day down.
        Dial("Daylight", 0, 1, 1, v =>
        {
            _plan.Engine.LightLevel = (float)v;
            _camera.Engine.LightLevel = (float)v;
        });
        // Capped at 2: past about that the camera's own view clips to white, which is a worse
        // picture rather than a brighter one.
        Dial("Lamp", 0, 2, 0, v => _lampIntensity = v);

        _readout = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 11,
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(_readout);
        return row;
    }

    /// <summary>Re-points the camera view and redraws the wedge the operator sees.</summary>
    private void Refresh()
    {
        // The ground under the camera, so a pole on a hill is measured from the hill. Null while
        // the elevation tile is still on its way, which is what the second argument is for.
        var ground = _plan.Engine.GroundMetresAt(_pose.X, _pose.Y) ?? 0f;

        CameraSimulation.Apply(_camera.Engine.Camera, _pose, ground);

        // The camera as a light, so the plan view shows what it can actually see rather than
        // only the outline of where it is pointed. On both engines, because the two views share
        // no state at all: each has its own device and its own uniforms.
        foreach (var engine in new[] { _plan.Engine, _camera.Engine })
        {
            engine.Lights.Enabled = _lampIntensity > 0;
            // The same aspect the wedge is drawn with, so the beam and the outline agree.
            var lamp = MapLight.ForCamera(_pose, ground, _camera.Engine.Camera.AspectRatio)
                       with { Intensity = _lampIntensity };
            if (engine.Lights.Count == 0) engine.Lights.Add(lamp);
            else engine.Lights.Set(0, lamp);
        }

        _plan.Engine.Shapes.Clear();
        foreach (var piece in CameraSimulation.ViewCone(_pose, _camera.Engine.Camera.AspectRatio))
            _plan.Engine.Shapes.Add(piece);
        // Where the camera itself stands, so the wedge has something to come out of.
        _plan.Engine.Shapes.Add(new MapShape
        {
            Id = "camera",
            Kind = ShapeKind.Point,
            Points = [new Mapsui.MPoint(_pose.X, _pose.Y)],
            Stroke = new ShapeColour(1f, 0.85f, 0.35f),
            StrokeWidthPixels = 9,
        });

        if (_readout is not null)
            _readout.Text = $"{_pose.HeightMetres:F0} m up, facing {_pose.BearingDegrees:F0}°, "
                          + $"{_pose.TiltDegrees:F0}° down, {_pose.FieldOfViewDegrees:F0}° lens "
                          + $"· ground {ground:F0} m";

        _plan.Engine.InvalidateNow();
        _camera.Engine.InvalidateNow();
    }
}
