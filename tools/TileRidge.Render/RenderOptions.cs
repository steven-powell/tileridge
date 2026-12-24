using System.Globalization;
using TileRidge.Tiles;

namespace TileRidge.Render;

/// <summary>Which renderer draws the frames.</summary>
public enum RenderBackend
{
    /// <summary>Desktop OpenGL 3.3 through a hidden window. Works anywhere.</summary>
    OpenGl,

    /// <summary>
    /// Vulkan, with no window and no swapchain at all.
    ///
    /// Everything the OpenGL backend draws, plus the one thing only it can: ray-traced cast
    /// shadows. It also sidesteps the compositor entirely, which on
    /// a machine whose Vulkan or WPF presentation path has gone wrong is the only way to see
    /// what the renderer is actually drawing.
    /// </summary>
    Vulkan,
}

/// <summary>What to render, read off the command line.</summary>
public sealed class RenderOptions
{
    public string? PathFile { get; private set; }
    public string Output { get; private set; } = "-";
    public int Width { get; private set; } = 1280;
    public int Height { get; private set; } = 720;
    public int Fps { get; private set; } = 30;
    public double Seconds { get; private set; } = 12;

    public RenderBackend Backend { get; private set; } = RenderBackend.OpenGl;

    /// <summary>
    /// Turn the Vulkan validation layers on. Off by default, and deliberately.
    ///
    /// They need the Vulkan SDK installed, which a machine that only wants to render a video has
    /// no reason to have — asking for them unconditionally is why the backend comparison tool
    /// cannot run without it.
    /// </summary>
    public bool Validate { get; private set; }

    public double Pitch { get; private set; } = 55;
    public double Resolution { get; private set; } = 6;
    public double? Bearing { get; private set; }

    /// <summary>Where to look when there is no path to fly. Longitude and latitude, degrees.</summary>
    public (double Lon, double Lat)? At { get; private set; }

    /// <summary>Flat and face-on, the way a paper map is drawn, rather than a tilted perspective.</summary>
    public bool Orthographic { get; private set; }

    public bool Terrain { get; private set; } = true;
    public double Exaggeration { get; private set; } = 1.4;

    /// <summary>
    /// Relief shading strength, 0 to 1. Unset means take whatever suits the basemap.
    ///
    /// Aerial photography already carries the sun's own shadows and wants none; the flat-coloured
    /// basemaps carry no lighting at all and want plenty. The renderer used to set neither, so
    /// every video came out with the engine's own default regardless of what it was drawing, and
    /// a view that looked right in the window came out of here shaded differently.
    /// </summary>
    public double? Hillshade { get; private set; }

    /// <summary>Fixed light direction, degrees: azimuth clockwise from north, then altitude.</summary>
    public (double Azimuth, double Altitude)? Light { get; private set; }

    public bool Buildings { get; private set; }

    /// <summary>
    /// Plant trees over the woodland and parkland of the same tiles, at this density. Zero for
    /// none, which is the default; 1 is the spacing the land itself implies.
    /// </summary>
    public double Trees { get; private set; }

    /// <summary>A folder of tree models to draw the wood from, or null for the built-in shapes.</summary>
    public string? TreeModels { get; private set; }

    /// <summary>What is falling: none, rain or snow.</summary>
    /// <summary>
    /// Draws the atmosphere behind the map. Only visible where the flight tilts past about 67
    /// degrees, which is where the horizon comes into a 45 degree frame.
    /// </summary>
    public bool Sky { get; private set; }

    /// <summary>How dusty that sky is: 1 is clear air, higher pales the horizon.</summary>
    public double SkyHaze { get; private set; } = 1.0;

    public string? Weather { get; private set; }

    /// <summary>How hard, 0 to 1.</summary>
    public double WeatherIntensity { get; private set; } = 0.5;
    public bool Traffic { get; private set; }
    public bool Shapes { get; private set; } = true;

    /// <summary>
    /// Fly every line in the file, in file order, with a hard cut between each, instead of only
    /// the longest one. Each leg gets an equal share of the running time unless the file says
    /// otherwise.
    /// </summary>
    public bool AllLines { get; private set; }

    /// <summary>
    /// Letter each leg's title across the middle of the frame as it opens.
    ///
    /// On by default, because a title only appears where a tour file asked for one. Turning it
    /// off renders the same flight with no lettering, which is what you want for a clip that is
    /// going to be captioned somewhere else.
    /// </summary>
    public bool Titles { get; private set; } = true;

    /// <summary>
    /// Fly a smooth line over the ground rather than sitting on it.
    ///
    /// On, because a camera on the ground pumps up and down over every hollow it passes, which
    /// nothing that actually flies does. Off restores the old behaviour exactly.
    /// </summary>
    public bool SmoothAltitude { get; private set; } = true;

    /// <summary>How far the altitude smoothing reaches along the ground, in metres.</summary>
    public double AltitudeSmoothing { get; private set; } = 1200;

    /// <summary>The most the camera may rise or fall, in metres per metre travelled.</summary>
    public double AltitudeClimb { get; private set; } = 0.2;

    /// <summary>How far above the ground the eye is kept, in metres.</summary>
    public double AltitudeClearance { get; private set; } = 60;

    /// <summary>
    /// Seconds of dissolve at the start of each leg after the first. Zero for a hard cut.
    /// </summary>
    public double Crossfade { get; private set; } = 0.4;

    /// <summary>Write the credits along the bottom of every frame. Off by default.</summary>
    public bool Credits { get; private set; }

    /// <summary>Stand the models the path file names on the map. On by default.</summary>
    public bool Models { get; private set; } = true;

    /// <summary>First frame to keep, counted from zero. Null for the beginning.</summary>
    public int? FromFrame { get; private set; }

    /// <summary>Last frame to keep, counted from zero. Null for the end.</summary>
    public int? ToFrame { get; private set; }

    /// <summary>Keep only this leg of a tour, counted from one. Null for all of them.</summary>
    public int? OnlyLeg { get; private set; }

    /// <summary>
    /// Write one picture holding this many frames of each leg, instead of the frames themselves.
    ///
    /// Composing a flight is a loop of aim, render, look, adjust, and looking at a whole video to
    /// judge one leg's framing is most of the cost of it. Zero for an ordinary render.
    /// </summary>
    public int SheetPerLeg { get; private set; }

    /// <summary>Turn the file's Point features into standing pins rather than flat discs.</summary>
    public bool Markers { get; private set; }

    /// <summary>A baked city's streets, cars and people: a file, or a name under <c>cities/</c>.</summary>
    public string? City { get; private set; }

    /// <summary>Roads and labels over the basemap, where the chosen basemap has an overlay.</summary>
    public bool Overlay { get; private set; }
    public double OverlayOpacity { get; private set; } = 0.85;

    public int Multisampling { get; private set; }

    /// <summary>
    /// Anisotropic filtering, 1 to 16. Null leaves the engine's own default alone.
    ///
    /// Nullable rather than defaulting to 1, because 1 is not "unset" — it is "off", and the
    /// engine starts at 8. A fixed default of 1 here quietly turned the filtering off on every
    /// render that did not name it, which on a tilted map is exactly where the ground blurs to
    /// mush towards the horizon.
    /// </summary>
    public double? Anisotropy { get; private set; }

    /// <summary>Procedural windows and floor bands on the buildings, 0 to 1. Vulkan only.</summary>
    public double Facades { get; private set; }

    /// <summary>
    /// How strongly glass reflects, 0 to 1. Null follows the facades, which is what the samples
    /// do: there is no glass to reflect with until the facades are drawn.
    /// </summary>
    public double? Reflections { get; private set; }

    /// <summary>Ray-traced cast shadows, 0 to 1. Vulkan with ray query only.</summary>
    public double Shadows { get; private set; }

    /// <summary>Report the card's own timing of each frame on standard error.</summary>
    public bool GpuTiming { get; private set; }

    /// <summary>
    /// Carry on when a requested graphics feature turns out to be unavailable.
    ///
    /// Off by default: asking for shadows and silently getting none is four hundred frames of
    /// wasted render and a video that looks like the feature does nothing. The backends all
    /// report what they could not do and why, so the default is to say so and stop.
    /// </summary>
    public bool BestEffort { get; private set; }

    /// <summary>
    /// Render the flight twice and compare, instead of writing anything.
    ///
    /// The one property this tool rests on is that nothing in it reads the wall clock: the sun,
    /// the traffic, the spin and the camera all move by exactly one frame of simulated time. If
    /// that ever stops being true, two runs of the same command give two different videos, and
    /// the way to find out is to do it.
    /// </summary>
    public bool SelfTest { get; private set; }
    public double SpinDegreesPerSecond { get; private set; }

    public bool Sun { get; private set; }
    public DateTimeOffset SunStart { get; private set; } = new(2026, 6, 21, 9, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// False when <c>--sun-start</c> was not given, so the time can be chosen from where the
    /// flight is. A fixed UTC default is the middle of the night over half the planet: the first
    /// run of this over Mount Rainier was lit by nothing at all, and looked like a bug.
    /// </summary>
    public bool SunStartGiven { get; private set; }
    public double SunSpeed { get; private set; } = 600;

    /// <summary>
    /// Mid-morning where the camera is, as UTC.
    ///
    /// Solar time from the longitude, which is near enough: a time zone is a political thing and
    /// the sun is not. Half an hour out is invisible in a shadow.
    /// </summary>
    public DateTimeOffset LocalMorningAt(double longitudeDegrees)
    {
        if (SunStartGiven) return SunStart;
        var offset = TimeSpan.FromHours(longitudeDegrees / 15.0);
        return new DateTimeOffset(SunStart.Year, SunStart.Month, SunStart.Day, 9, 0, 0, TimeSpan.Zero) - offset;
    }

    /// <summary>Longest a single frame may wait for its tiles before being drawn as it is.</summary>
    public double SettleSeconds { get; private set; } = 8;

    public string Basemap { get; private set; } = "sentinel";
    public string UserAgent { get; private set; } = "TileRidge-Render/0.1 (+https://github.com/steven-powell/tileridge)";

    /// <summary>The catalogue entry <see cref="Basemap"/> names.</summary>
    public BasemapChoice Choice => BasemapCatalog.Find(Basemap)
        ?? throw new InvalidOperationException($"no basemap \"{Basemap}\"");

    public int FrameCount => Math.Max(1, (int)Math.Round(Fps * Seconds));

    public static RenderOptions Parse(string[] args)
    {
        var o = new RenderOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next(string name) => i + 1 < args.Length
                ? args[++i]
                : throw new ArgumentException($"{name} needs a value");
            double Number(string name) => double.Parse(Next(name), CultureInfo.InvariantCulture);
            (double, double) Pair(string name)
            {
                var text = Next(name);
                var parts = text.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length != 2
                    || !double.TryParse(parts[0], CultureInfo.InvariantCulture, out var a)
                    || !double.TryParse(parts[1], CultureInfo.InvariantCulture, out var b))
                    throw new ArgumentException($"{name} wants two numbers separated by a comma, as in 315,45; got \"{text}\"");
                return (a, b);
            }

            switch (args[i])
            {
                case "--path": o.PathFile = Next("--path"); break;
                case "--out": o.Output = Next("--out"); break;
                case "--width": o.Width = (int)Number("--width"); break;
                case "--height": o.Height = (int)Number("--height"); break;
                case "--fps": o.Fps = (int)Number("--fps"); break;
                case "--seconds": o.Seconds = Number("--seconds"); break;
                case "--backend":
                    o.Backend = Next("--backend").ToLowerInvariant() switch
                    {
                        "opengl" or "gl" => RenderBackend.OpenGl,
                        "vulkan" or "vk" => RenderBackend.Vulkan,
                        var other => throw new ArgumentException($"--backend wants opengl or vulkan; got \"{other}\""),
                    };
                    break;
                case "--validate": o.Validate = true; break;
                case "--pitch": o.Pitch = Number("--pitch"); break;
                case "--resolution": o.Resolution = Number("--resolution"); break;
                case "--bearing": o.Bearing = Number("--bearing"); break;
                case "--at": o.At = Pair("--at"); break;
                case "--2d": o.Orthographic = true; o.Pitch = 0; break;
                case "--spin": o.SpinDegreesPerSecond = Number("--spin"); break;
                case "--exaggeration": o.Exaggeration = Number("--exaggeration"); break;
                case "--hillshade": o.Hillshade = Number("--hillshade"); break;
                case "--light": o.Light = Pair("--light"); break;
                case "--no-terrain": o.Terrain = false; break;
                case "--buildings": o.Buildings = true; break;
                case "--traffic": o.Traffic = true; o.Buildings = true; break;
                // Trees come out of the vector tiles the footprints do, so this implies them.
                case "--trees":
                {
                    // The density is optional: "--trees" on its own means the spacing the land
                    // implies, and anything that is not a number is the next flag.
                    var density = 1.0;
                    if (i + 1 < args.Length
                        && double.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var given))
                    {
                        density = given;
                        i++;
                    }
                    o.Trees = density;
                    o.Buildings = true;
                    break;
                }
                case "--tree-models": o.TreeModels = Next("--tree-models"); break;
                case "--sky": o.Sky = true; break;
                case "--sky-haze": o.SkyHaze = Number("--sky-haze"); break;
                case "--weather": o.Weather = Next("--weather").ToLowerInvariant(); break;
                case "--weather-intensity": o.WeatherIntensity = Number("--weather-intensity"); break;
                case "--city": o.City = Next("--city"); break;
                case "--markers": o.Markers = true; break;
                case "--overlay": o.Overlay = true; break;
                case "--overlay-opacity": o.OverlayOpacity = Number("--overlay-opacity"); break;
                case "--msaa": o.Multisampling = (int)Number("--msaa"); break;
                case "--anisotropy": o.Anisotropy = Number("--anisotropy"); break;
                case "--no-anisotropy": o.Anisotropy = 1; break;
                case "--facades": o.Facades = Number("--facades"); break;
                case "--reflections": o.Reflections = Number("--reflections"); break;
                case "--shadows": o.Shadows = Number("--shadows"); break;
                case "--gpu-time": o.GpuTiming = true; break;
                case "--best-effort": o.BestEffort = true; break;
                case "--no-shapes": o.Shapes = false; break;
                case "--all-lines": o.AllLines = true; break;
                case "--no-titles": o.Titles = false; break;
                case "--no-models": o.Models = false; break;
                case "--no-crossfade": o.Crossfade = 0; break;
                case "--crossfade": o.Crossfade = Math.Max(0, Number("--crossfade")); break;
                case "--credits": o.Credits = true; break;
                case "--no-smooth-altitude": o.SmoothAltitude = false; break;
                case "--from": o.FromFrame = (int)Number("--from"); break;
                case "--to": o.ToFrame = (int)Number("--to"); break;
                case "--leg": o.OnlyLeg = (int)Number("--leg"); break;
                case "--sheet": o.SheetPerLeg = Math.Max(1, (int)Number("--sheet")); break;
                case "--altitude-smoothing": o.AltitudeSmoothing = Math.Max(0, Number("--altitude-smoothing")); break;
                case "--altitude-climb": o.AltitudeClimb = Number("--altitude-climb") is var g && g > 0 ? g
                    : throw new ArgumentException("--altitude-climb must be more than zero"); break;
                case "--altitude-clearance": o.AltitudeClearance = Math.Max(0, Number("--altitude-clearance")); break;
                case "--selftest": o.SelfTest = true; break;
                case "--sun": o.Sun = true; break;
                case "--sun-start":
                    o.SunStart = DateTimeOffset.Parse(Next("--sun-start"), CultureInfo.InvariantCulture);
                    o.SunStartGiven = true;
                    break;
                case "--sun-speed": o.SunSpeed = Number("--sun-speed"); break;
                case "--settle": o.SettleSeconds = Number("--settle"); break;
                case "--basemap": o.Basemap = Next("--basemap"); break;
                case "--user-agent": o.UserAgent = Next("--user-agent"); break;
                case "--help" or "-h" or "/?": throw new HelpRequested();
                default: throw new ArgumentException($"unknown argument \"{args[i]}\"");
            }
        }

        // Even dimensions, because most video encoders refuse odd ones and the error they give
        // is about chroma subsampling rather than about the width being 1281.
        if (o.Width % 2 != 0 || o.Height % 2 != 0)
            throw new ArgumentException($"width and height must both be even; got {o.Width}x{o.Height}");
        if (o.Width < 16 || o.Height < 16) throw new ArgumentException("width and height must be at least 16");
        if (o.Fps < 1) throw new ArgumentException("fps must be at least 1");
        if (BasemapCatalog.Find(o.Basemap) is null)
            throw new ArgumentException($"no basemap \"{o.Basemap}\"; the choices are {BasemapCatalog.Keys}");
        if (o.Multisampling is not (0 or 1 or 2 or 4 or 8 or 16))
            throw new ArgumentException($"--msaa wants 0, 2, 4, 8 or 16; got {o.Multisampling}");
        if (o.Facades is < 0 or > 1) throw new ArgumentException("--facades wants 0 to 1");
        if (o.Trees is < 0 or > 4) throw new ArgumentException("--trees wants 0 to 4");
        if (o.TreeModels is { } treeModels && !Directory.Exists(treeModels))
            throw new ArgumentException($"--tree-models: no folder at '{treeModels}'");
        if (o.SkyHaze is < 0.2 or > 4)
            throw new ArgumentException("--sky-haze wants 0.2 to 4");
        if (o.Weather is { } weather && weather is not ("none" or "rain" or "snow"))
            throw new ArgumentException("--weather wants none, rain or snow");
        if (o.WeatherIntensity is < 0 or > 1)
            throw new ArgumentException("--weather-intensity wants 0 to 1");
        if (o.Reflections is < 0 or > 1) throw new ArgumentException("--reflections wants 0 to 1");
        if (o.Shadows is < 0 or > 1) throw new ArgumentException("--shadows wants 0 to 1");
        if (o.Hillshade is < 0 or > 1) throw new ArgumentException("--hillshade wants 0 to 1");
        if (o.Anisotropy is < 1 or > 16) throw new ArgumentException("--anisotropy wants 1 to 16");
        if (o.OverlayOpacity is < 0 or > 1) throw new ArgumentException("--overlay-opacity wants 0 to 1");
        if (o.At is { } at && (at.Lon is < -180 or > 180 || at.Lat is < -85.05 or > 85.05))
            throw new ArgumentException("--at wants a longitude in -180..180 and a latitude in -85..85");

        // Caught here rather than by a confusing picture: ray tracing only exists on one
        // backend, and the backends all report an unavailable feature rather than quietly
        // ignoring it — but the report goes by on standard error, and a video is long.
        // Facades are not in this list: every backend draws them now.
        if (o.Backend != RenderBackend.Vulkan && !o.BestEffort && o.Shadows > 0)
            throw new ArgumentException("--shadows needs --backend vulkan (or --best-effort to carry on without them)");
        return o;
    }

    public sealed class HelpRequested : Exception;

    public static string Usage => $"""
        TileRidge.Render - renders the map to a stream of frames, for ffmpeg or anything else.

        What to draw
          --path FILE          a GeoJSON or GPX file; the camera flies along its longest line
          --at LON,LAT         where to look when there is no path
          --basemap NAME       {BasemapCatalog.Keys}; default sentinel
          --overlay            roads and labels over it, where that basemap has them
          --overlay-opacity N  0 to 1, default 0.85
          --no-terrain         flat ground
          --exaggeration N     terrain exaggeration, default 1.4
          --hillshade N        relief shading 0 to 1; the default suits the basemap
          --light AZ,ALT       fixed light: azimuth clockwise from north, then altitude
          --buildings          streamed 3D buildings, anywhere in the world
          --traffic            cars and people on the streamed roads (implies --buildings)
          --city NAME|FILE     a baked city's streets, cars and people, as the samples ship
          --markers            the file's Point features as standing pins, not flat discs
          --no-shapes          do not draw the path file itself on the map
          --all-lines          fly every line in the file in turn, cutting between them,
                               rather than only the longest one
          --no-titles          do not letter each leg's title across the frame
          --no-models          do not stand the models the path file names on the map
          --crossfade S        seconds of dissolve at each cut; default 0.4
          --no-crossfade       hard cuts between legs, as before
          --credits            write the attribution along the bottom of every frame

        A model the path file stands on the map
          A Point feature with a model property names a file beside it, and is still only a pin
          as far as the camera is concerned. Nothing in a model file says how big the thing it
          depicts is, so one of the sizes below is required. Reads .glb, .gltf and .obj.

          model                the file, relative to the path file
          modelHeightMetres    how tall the real thing is; or modelWidth/modelDepth/modelScale
          modelYaw             which way it faces, clockwise from north
          modelUp              y (default, what glTF says) or z
          modelColour          a hex colour for all of it, instead of its own materials

        Looking at part of a flight
          --from N, --to N     keep only these frames, counted from zero
          --leg N              keep only this leg of a tour, counted from one
          --sheet N            write one picture of N frames per leg instead of the frames

        How the camera flies over the ground
          --no-smooth-altitude   sit on the ground, rising and falling with every hollow
          --altitude-smoothing M how far the smoothing reaches along the ground; default 1200
          --altitude-climb G     most the camera may rise or fall per metre flown; default 0.2
          --altitude-clearance M how far above the ground the eye is kept; default 60

        A tour file's own camera directions
          Any line --all-lines flies, and any Point that carries one of these, may set them in
          its GeoJSON properties. A file that sets none of them flies exactly as it always did.

          title                words across the middle of the frame as the leg opens
          titleSeconds         how long they stay, fades included; default 3.5
          titleSize            how big they are, as a multiple of the usual size
          seconds              how long this leg lasts; the rest share what is left of --seconds
          pitch, pitchTo       camera tilt at the leg's start and end, eased between
          metresPerPixel       ground each pixel covers, in real metres, at the leg's start
          metresPerPixelTo     the same at its end; eased between, so the view zooms
          spin                 degrees a second added to the heading, from this leg's own start
          bearing              a fixed heading, instead of the direction the line runs in
          ease                 linear (default), in, out or in-out: how the leg is paced
          basemap              draw this leg on another basemap, by its catalogue key
          buildings            false stops the streamed buildings being drawn over this leg
          weather              none, rain or snow over this leg, instead of --weather
          weatherIntensity     how hard, 0 to 1, over this leg

          A Point that sets a bearing, a spin, a pitch or a scale becomes a leg that holds over
          that spot, which is how a tour orbits a peak rather than crossing it. A title alone
          does not: pins drawn in a map editor carry one as a matter of course.

        The camera
          --width N            default 1280, must be even
          --height N           default 720, must be even
          --fps N              default 30
          --seconds N          default 12
          --pitch DEG          camera tilt, default 55
          --2d                 flat and face-on, the way a paper map is drawn
          --resolution N       map units per pixel, default 6
          --bearing DEG        fixed bearing; the default follows the path's direction
          --spin DEG/S         turn the view as it flies

        The light
          --sun                move the sun with the simulated clock
          --sun-start TIME     when the flight starts, UTC; the default is mid-morning where
                               the camera is, worked out from its longitude
          --sun-speed N        simulated seconds of sun per second of video, default 600

        The graphics card
          --backend NAME       opengl (default) or vulkan
          --msaa N             0, 2, 4, 8 or 16 samples per pixel; default 0
          --anisotropy N       1 to 16; the engine's own default is 8
          --no-anisotropy      turn it off, which is the same as --anisotropy 1
          --trees [N]          plant trees over woodland and parkland; N is the density,
                               0.25 to 4, and 1 the spacing the land implies. Implies
                               --buildings, because they come from the same tiles
          --tree-models DIR    draw the trees from the models in this folder instead of the
                               built-in shapes. Any folder whose file names say what each
                               model is; nothing is bundled, and a pack's own licence and
                               credit are yours to honour
          --sky                draw the atmosphere behind the map, and reflect it in glass
          --sky-haze N         how much dust is in it, 0.2 to 4; 1 is clear air
          --weather KIND       none (default), rain or snow, falling around the camera
          --weather-intensity N  how hard, 0 to 1; default 0.5. Drives how many
                               particles there are, not how big they are
          --facades N          windows and floor bands on the buildings, 0 to 1
          --reflections N      how strongly glass reflects, 0 to 1; follows --facades
          --shadows N          ray-traced cast shadows, 0 to 1 (Vulkan with ray query)
          --gpu-time           report the card's own frame timing
          --validate           Vulkan validation layers; needs the Vulkan SDK
          --best-effort        carry on when a feature turns out to be unavailable

        Output
          --out -              raw RGBA frames to standard output (the default)
          --out DIR            numbered PNGs in a directory instead
          --settle SECONDS     longest a frame waits for its tiles, default 8
          --selftest           render the flight three times and check the last two are
                               identical, instead of writing anything
          --user-agent TEXT    what to tell the tile servers

        Frames go to standard output and everything else to standard error, so this works:

          TileRidge.Render --path flight.gpx --out - ^
            | ffmpeg -f rawvideo -pixel_format rgba -video_size 1280x720 -framerate 30 ^
                     -i - -c:v libx264 -pix_fmt yuv420p flight.mp4

        On Windows run that from cmd rather than PowerShell, which rewrites bytes going
        through a pipe and will corrupt the frames.
        """;
}
