using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TileRidge;
using TileRidge.Avalonia.Vulkan;
using TileRidge.Camera;
using TileRidge.Gl;
using TileRidge.Interop;
using TileRidge.Scene;
using TileRidge.Terrain;
using TileRidge.Tiles;

namespace TileRidge.Sample.Miami;

static class Program
{
    [STAThread]
    static void Main(string[] args) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Required, not a preference: in Avalonia's default ANGLE mode the compositor accepts
            // only Direct3D 11 texture handles, and a Vulkan image cannot be handed over as one.
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Vulkan] })
            .LogToTrace(global::Avalonia.Logging.LogEventLevel.Warning)
            .StartWithClassicDesktopLifetime(args);
}

/// <summary>
/// South Beach, with a chase running round it.
///
/// Deliberately not the sample with all the switches on it. Everything this renderer can do is
/// simply on, the card is asked what it can manage rather than being told, and the map goes no
/// further than Miami. What is left is the thing itself: imagery, terrain, buildings with
/// windows and glass that reflects the sky, trees, and four cars and a crowd that move.
///
/// It shows both of the ways a program puts its own things on the map, because they are for
/// different jobs. The four cars have names and are moved where they stand, one call each. The
/// crowd has no names at all and goes over as a block of copies, which is how a thousand of
/// something gets drawn without the library keeping a thousand objects.
///
/// Models: pass a folder as the first argument and it reads the cars and people from it. With
/// none it builds its own shapes, so it runs with no files.
/// </summary>
class App : Application
{
    private const double Latitude = 25.782;
    private const double Longitude = -80.132;

    private readonly TileRidgeVulkanControl _map = new()
    {
        // Ask the card what it can do and turn that on, rather than naming settings here that
        // would be wrong on a different machine.
        //
        // Balanced rather than Quality, which is the same list plus ray-traced shadows. Over a
        // city those currently draw hard-edged dark patches across the streets rather than the
        // shadows of the buildings: measured down this block, they darken another 4.5% of the
        // frame and change 4.3% of its pixels, and what they change is rectangles. The same
        // thing turned up over the Rockies. Until that is fixed, a sample meant to show the
        // renderer at its best is better off without them.
        AutoConfigureGpu = GpuPreset.Balanced,
        MapBounds = new MapBounds(
            Places.MiamiDegrees.West, Places.MiamiDegrees.South,
            Places.MiamiDegrees.East, Places.MiamiDegrees.North),
    };

    private readonly TextBlock _status = new()
    {
        Foreground = Brushes.White,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 11,
        Margin = new Thickness(10, 8, 10, 8),
        TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>
    /// The credit the tree pack asks for, which CC BY makes a condition of using it at all.
    /// </summary>
    /// <summary>What this sample calls itself to the services it reads from.</summary>
    internal const string UserAgent =
        "TileRidge-Miami/0.1 (+https://github.com/steven-powell/tileridge)";

    private const string TreeCredit =
        "\"Low Poly Nature\" by vinish.dev (https://vinish.dev/free-3d-models/low-poly-nature/), CC BY 4.0";

    private TextBlock? _walkCredit;
    private TextBlock? _treeCredit;
    private string _treeSource = "built-in shapes";
    private string _pavementNote = "pavement not read yet";
    private float _ground = 2f;
    private Chase? _chase;
    private DispatcherTimer? _clock;
    private DateTime _lastTick = DateTime.UtcNow;
    private double _cameraBearing = double.NaN;
    private string _models = "";

    private bool _following = true;
    private int _ticks;
    private Button? _lockButton;
    private Button? _crashButton;

    public override void Initialize() => Styles.Add(new global::Avalonia.Themes.Fluent.FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var credit = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
            FontSize = 10,
            Margin = new Thickness(10, 0, 10, 8),
            TextWrapping = TextWrapping.Wrap,
            Text = "Map data \u00a9 OpenStreetMap contributors  |  Elevation: AWS Terrain Tiles  "
                 + "|  Buildings and roads \u00a9 OpenStreetMap contributors, OpenMapTiles, OpenFreeMap",
        };
        // CC BY asks for credit by name, and the file carries none of its own to pick up.
        var walkCredit = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
            FontSize = 10,
            Margin = new Thickness(10, 0, 10, 8),
            IsVisible = false,
            Text = "Walk cycle: CesiumMan \u00a9 Cesium, CC BY 4.0",
        };

        // The tree pack asks for a credit too, and CC BY makes that a condition of using it.
        var treeCredit = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
            FontSize = 10,
            Margin = new Thickness(10, 0, 10, 8),
            IsVisible = false,
            Text = "Trees: " + TreeCredit,
        };

        var overlay = new StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Vertical,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Bottom,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)),
            IsHitTestVisible = false,
            Children = { _status, credit, walkCredit, treeCredit },
        };

        _walkCredit = walkCredit;
        _treeCredit = treeCredit;

        // The buttons.
        //
        // In their own panel rather than in the overlay above, which is deliberately transparent
        // to the mouse so that dragging the map through it works: a button in there would never
        // be clicked. None of them takes focus, so the map keeps the keyboard and the space bar
        // does not fire whichever button was pressed last.
        Button Key(string text, string tip, Action go)
        {
            var b = new Button
            {
                Content = text,
                Focusable = false,
                MinWidth = 104,
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 12,
            };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => { go(); _map.FocusMap(); };
            return b;
        }

        _lockButton = Key("Camera: locked", "Hold the camera on the car, or let it go so you can look around  (L)", ToggleLock);
        var next = Key("Next car  (C)", "Put the camera on the next of the four cars  (C)", NextCar);
        _crashButton = Key("Crash  (X)", "Spin the car out, and send its driver off on foot with the police after him  (X)", CrashOrReset);

        var buttons = new StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(10),
            Children = { _lockButton, next, _crashButton },
        };

        var root = new Grid();
        root.Children.Add(_map);
        root.Children.Add(overlay);
        root.Children.Add(buttons);

        if (global::Avalonia.Application.Current?.ApplicationLifetime
            is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window
            {
                Title = "TileRidge \u2014 Miami",
                Width = 1400,
                Height = 880,
                Background = Brushes.Black,
                Content = root,
            };
            // Tunnelled, so the keys work wherever focus has got to - including onto a button,
            // which would otherwise eat the space bar and the arrows before the window saw them.
            desktop.MainWindow.AddHandler(global::Avalonia.Input.InputElement.KeyDownEvent, OnKey,
                global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
            desktop.MainWindow.Opened += (_, _) => Start(desktop.Args ?? []);
            desktop.Exit += (_, _) => _clock?.Stop();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void OnKey(object? sender, global::Avalonia.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case global::Avalonia.Input.Key.L: ToggleLock(); break;
            case global::Avalonia.Input.Key.C: NextCar(); break;
            case global::Avalonia.Input.Key.X: CrashOrReset(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void ToggleLock()
    {
        _following = !_following;
        if (_lockButton is not null)
            _lockButton.Content = _following ? "Camera: locked" : "Camera: free";
    }

    private void NextCar()
    {
        _chase?.NextCar();
        // Picking a car to watch is asking to watch it.
        if (!_following) ToggleLock();
    }

    private void CrashOrReset()
    {
        if (_chase is null) return;
        if (_chase.Act == Act.Chase) _chase.Crash(); else _chase.Reset();
        if (!_following) ToggleLock();
        if (_crashButton is not null)
            _crashButton.Content = _chase.Act == Act.Chase ? "Crash  (X)" : "Back to the chase  (X)";
    }

    private void Start(IReadOnlyList<string> args)
    {
        var engine = _map.Engine;

        // OpenStreetMap's own rendering rather than aerial photography.
        //
        // Aerial imagery of a street is a photograph of that street with cars parked in it and
        // people walking on it, and the sample then drives its own cars over the painted ones
        // and walks its own people through the painted ones. A drawn map has no cars in it, so
        // the only cars in the picture are the ones that move. It also carries its road markings
        // and its kerbs as lines rather than as pixels, which stays legible as the chase camera
        // drops to street level.
        //
        // The cost is that it stops at zoom 19, where the aerial went to 21, so the ground is
        // upscaled when the camera is right down on it.
        engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(UserAgent).WithDiskCache());
        engine.SetTerrainSource(TerrainSource.AwsTerrarium(UserAgent).WithDiskCache());

        engine.TerrainOptions.Enabled = true;
        // South Beach is a sandbar: at the usual exaggeration the whole island ripples. Flat
        // ground is what is actually there.
        engine.TerrainOptions.Exaggeration = 1.0;
        engine.HillshadeStrength = 0;

        engine.Sky.Enabled = true;

        // Roads drawn as geometry, which is the point of coming this close: at the chase camera's
        // thirty millimetres a pixel a basemap texel is nine screen pixels across, so the kerb
        // and the lane dividers under the cars can only be geometry.
        engine.Roads.Enabled = Environment.GetEnvironmentVariable("TILERIDGE_MIAMI_ROADS") != "0";

        // And the water, which this city is mostly made of. The chase runs along a barrier island
        // with the Atlantic on one side and the bay on the other, and at the chase camera's tilt
        // both of them are near enough grazing to come back as sky rather than as paint.
        engine.Water.Enabled = Environment.GetEnvironmentVariable("TILERIDGE_MIAMI_WATER") != "0";

        // Trees. A folder of models if one was given, and the shapes built into the library if
        // not: the models are somebody else's work under a licence that asks for credit, so they
        // are not committed with the sample and the sample has to run without them.
        var trees = args.Count > 1 ? args[1]
                  : Environment.GetEnvironmentVariable("TILERIDGE_TREES");
        if (trees is not null && Directory.Exists(trees))
        {
            try
            {
                engine.Trees.Models = TreeModelSet.FromFiles(trees, attribution: TreeCredit);
                _treeSource = Path.GetFileName(trees.TrimEnd(Path.DirectorySeparatorChar));
                if (_treeCredit is not null) _treeCredit.IsVisible = true;
            }
            catch (Exception)
            {
                // A folder with nothing in it the convention recognises is not a reason to stop.
            }
        }
        engine.Trees.Enabled = Environment.GetEnvironmentVariable("TILERIDGE_MIAMI_TREES") != "0";

        // A fixed late afternoon rather than the real clock, which would open on a black city
        // for most of the day's timezones and is not what anyone wants to look at.
        engine.Sun.Enabled = true;
        engine.Sun.TimeScale = 0;
        engine.Sun.SetTime(new DateTimeOffset(2026, 6, 21, 21, 10, 0, TimeSpan.Zero));   // ~5pm local

        var start = Places.At(Places.ChaseRoute[0].Lon, Places.ChaseRoute[0].Lat);
        engine.Camera.CenterX = start.X;
        engine.Camera.CenterY = start.Y;
        // Resolution is the scale at the point the camera looks at, and the eye sits behind that
        // point by (half the frame in pixels x resolution) / tan(half the lens). At 0.08 and 70
        // degrees that put the eye 111 m back and 38 m up - a helicopter, not a chase. At 0.032
        // and 72 it is 44 m back and 14 m up, which is over the car and below the rooftops.
        engine.Camera.Resolution = 0.032;
        engine.Camera.MaxPitch = 78;
        engine.Camera.Pitch = 72;

        var folder = args.Count > 0 ? args[0]
                   : Environment.GetEnvironmentVariable("TILERIDGE_MODELS");
        var meshes = Models3D.Load(folder);
        _models = meshes.Source;
        if (_walkCredit is not null) _walkCredit.IsVisible = meshes.Walkers.Count > 0;

        // Sized symbols are off: this opens in the street, where a car is a car-sized thing.
        // South Beach is a sandbar a metre or two above the sea, and the whole chase runs on it,
        // so one height for the lot is both right and free.
        var ground = engine.GroundMetresAt(engine.Camera.CenterX, engine.Camera.CenterY) ?? 2f;
        var crowd = int.TryParse(Environment.GetEnvironmentVariable("TILERIDGE_MIAMI_CROWD"), out var n)
                  ? Math.Clamp(n, 0, 20_000) : 700;
        _chase = new Chase(engine.PlacedModels, engine.Instances, meshes, ground, crowd);
        _ground = ground;

        // The light bars on the police cars. Four lights is every one the shaders carry, which
        // is exactly a red and a blue on each of two cars.
        engine.Lights.Enabled = true;

        // Buildings come from a service whose address has to be asked for, so this is the one
        // thing that cannot be set up before the window opens.
        _ = LoadBuildingsAsync(engine);
        // And the same tiles again, to find out where the pavement runs out. Off the UI thread
        // and applied when it arrives: until then the crowd walks where it always did.
        _ = LoadPavementAsync(_chase);

        _lastTick = DateTime.UtcNow;
        _clock = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _clock.Tick += (_, _) => Tick();
        _clock.Start();
        _map.FocusMap();
    }

    /// <summary>One line saying what is going on, since a crash is otherwise just a car stopping.</summary>
    private string Story(string what) => _chase?.Act switch
    {
        Act.Crash => "He has lost it \u2014 spinning to a halt, police braking behind",
        Act.Pursuit => "On foot: the driver away down the pavement, two officers after him",
        _ => $"Camera on {what}",
    };

    private async Task LoadPavementAsync(Chase chase)
    {
        // Asked of the renderer rather than worked out here, for the widest class on this route.
        // Worked out separately it drifts: this was half the class width, which is the same
        // number only while the width scale is one.
        var kerb = _map.Engine.Roads.KerbMetres(RoadClass.Secondary);
        var pavement = await Pavement.ReadAsync(
            chase.Route, chase.LegLengths, chase.RouteLength,
            Places.MetresPerUnit(Latitude), UserAgent, kerb);
        if (pavement is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            chase.UsePavement(pavement);
            _pavementNote = $"{pavement.Footprints} footprints, crowd kept out of them";
        });
    }

    private static async Task LoadBuildingsAsync(TileRidgeEngine engine)
    {
        try
        {
            var source = await BuildingSources.OpenFreeMapAsync(UserAgent);
            if (source is not null) engine.SetBuildingSource(source.WithDiskCache());
        }
        catch (Exception)
        {
            // No buildings is a poorer picture, not a reason to stop: the map still draws.
        }
    }

    /// <summary>
    /// Advances the chase and keeps the camera behind the leading car.
    ///
    /// On the thread that draws. The Vulkan control's frames are started from the dispatcher -
    /// <c>RequestFrame</c> is reached only from the invalidate handler, which marshals, and from
    /// layout - so this timer and the renderer are the same thread, and the layers need no locks.
    /// </summary>
    private void Tick()
    {
        if (_chase is null) return;
        var now = DateTime.UtcNow;
        var delta = Math.Clamp((now - _lastTick).TotalSeconds, 0, 0.1);
        _lastTick = now;

        // The camera goes in so the crowd can be drawn only where it can be seen.
        _chase.Advance(delta, _map.Camera.CenterX, _map.Camera.CenterY);
        _chase.UpdateLights(_map.Engine.Lights, _ground);

        var (leadX, leadY, leadHeading, what) = _chase.Focus;
        var lead = (X: leadX, Y: leadY, Heading: leadHeading);
        var metresPerUnit = Places.MetresPerUnit(Latitude);

        // The camera holds on until it is told to let go.
        //
        // It used to let go the moment the map was touched, by noticing that the camera was no
        // longer where the chase had left it. That is the wrong way round for watching a chase:
        // a glance at the map with the wheel cost you the car. It would also now be set off by
        // the sample's own doing, since a crash changes the camera's range as well as its aim.
        // Lock is a switch, on the panel and on a key.
        var heading = lead.Heading;
        if (double.IsNaN(_cameraBearing)) _cameraBearing = heading;
        var turn = ((heading - _cameraBearing + 540) % 360) - 180;
        _cameraBearing += turn * Math.Min(1, delta * 2.2);

        var radians = _cameraBearing * Math.PI / 180;
        // Ahead of what is being followed, not behind it. The eye sits back from whatever the
        // camera looks at by (half the frame in pixels x resolution) / tan(half the lens), so
        // looking at a point up the road puts the eye that far minus this behind the subject.
        //
        // Where the camera stands, which is a different shot for each of the three acts.
        //
        // The eye sits back from whatever the camera looks at by about 1375 times the
        // resolution on this window, and above the ground by that times the cosine of the pitch.
        // So the three numbers are one shot each:
        //
        //   chasing   44 m back, 20 of them ahead of the car: 24 m behind it, 14 m up.
        //   crashing  27 m back, looking at the car itself, and flatter so the spin is seen
        //             from above rather than end on.
        //   on foot   25 m back, 2 ahead: 23 m behind the man, with the two officers between
        //             him and the camera. At 0.0085 the eye was 6 m behind his head and the
        //             shot was the back of his collar.
        var (lookAhead, range, wantPitch) = _chase.Act switch
        {
            Act.Crash => (0.0, 0.0196, 63.0),
            Act.Pursuit => (2.0, 0.0182, 68.0),
            _ => (20.0, 0.032, 72.0),
        };
        if (_following)
        {
            var toPitch = Math.Min(1, delta * 1.2);
            _map.Camera.Pitch += (wantPitch - _map.Camera.Pitch) * toPitch;
            _map.Camera.CenterX = lead.X + Math.Sin(radians) * lookAhead / metresPerUnit;
            _map.Camera.CenterY = lead.Y + Math.Cos(radians) * lookAhead / metresPerUnit;
            // Bearing turns the map clockwise, which is the negative of where the camera looks.
            _map.Camera.Bearing = -_cameraBearing;
            // Eased rather than snapped, so the pull-in to the man on foot is a move rather than
            // a cut.
            var step = Math.Min(1, delta * 1.5);
            _map.Camera.Resolution += (range - _map.Camera.Resolution) * step;
        }

        var engine = _map.Engine;
        if (Environment.GetEnvironmentVariable("TILERIDGE_MIAMI_DIAG") == "1" && ++_ticks % 40 == 0)
        {
            var dx = (lead.X - _map.Camera.CenterX) * metresPerUnit;
            var dy = (lead.Y - _map.Camera.CenterY) * metresPerUnit;
            Console.Error.WriteLine(
                $"[diag] res {_map.Camera.Resolution:F3} pitch {_map.Camera.Pitch:F0} "
              + $"bearing {_map.Camera.Bearing:F0} | lead at {lead.X:F0},{lead.Y:F0} "
              + $"({Math.Sqrt(dx * dx + dy * dy):F0} m from the camera) act {_chase.Act} "
              + $"heading {lead.Heading:F0} | ground {engine.GroundMetresAt(lead.X, lead.Y)?.ToString("F1") ?? "null"} "
              + $"| models {engine.PlacedModels.Count} waiting {engine.PlacedModels.AwaitingGround} "
              + $"| frame {engine.LastFrame.FrameMs:F1} ms, {engine.LastFrame}");
        }
        _status.Text =
            $"Miami Beach  \u2014  {_chase.Vehicles.Count} vehicles chased by name, "
          + $"{engine.Instances.Sets.Sum(set => set.Count)} people in {engine.Instances.Count} blocks  \u2014  {_models}\n"
          + $"msaa {engine.Gpu.Multisampling}x  anisotropy {engine.Gpu.Anisotropy:F0}x  "
          + $"facades {engine.Gpu.BuildingFacades:F1}  glass {engine.Gpu.Reflections:F1}  "
          + $"ray shadows {engine.Gpu.RayTracedShadows:F1}  —  {engine.TreeCount} trees ({_treeSource})"
          + $"  —  {_pavementNote}"
          + $"\n{_chase.Lead.Id} at {_chase.Lead.Speed * 3.6:F0} km/h  —  {_chase.Driving}"
          + $"\n{Story(what)}"
          + (_following ? "   —  L free the camera, C next car, X crash"
                        : "   —  camera free: drag to look around, L to lock back on");
    }
}
