using System.Globalization;

namespace MapGl.Render;

/// <summary>What to render, read off the command line.</summary>
public sealed class RenderOptions
{
    public string? PathFile { get; private set; }
    public string Output { get; private set; } = "-";
    public int Width { get; private set; } = 1280;
    public int Height { get; private set; } = 720;
    public int Fps { get; private set; } = 30;
    public double Seconds { get; private set; } = 12;

    public double Pitch { get; private set; } = 55;
    public double Resolution { get; private set; } = 6;
    public double? Bearing { get; private set; }

    public bool Terrain { get; private set; } = true;
    public double Exaggeration { get; private set; } = 1.4;
    public bool Buildings { get; private set; }
    public bool Traffic { get; private set; }
    public bool Shapes { get; private set; } = true;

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
    public string UserAgent { get; private set; } = "MapGl-Render/0.1 (+https://github.com/unknown/mapgl)";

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

            switch (args[i])
            {
                case "--path": o.PathFile = Next("--path"); break;
                case "--out": o.Output = Next("--out"); break;
                case "--width": o.Width = (int)Number("--width"); break;
                case "--height": o.Height = (int)Number("--height"); break;
                case "--fps": o.Fps = (int)Number("--fps"); break;
                case "--seconds": o.Seconds = Number("--seconds"); break;
                case "--pitch": o.Pitch = Number("--pitch"); break;
                case "--resolution": o.Resolution = Number("--resolution"); break;
                case "--bearing": o.Bearing = Number("--bearing"); break;
                case "--spin": o.SpinDegreesPerSecond = Number("--spin"); break;
                case "--exaggeration": o.Exaggeration = Number("--exaggeration"); break;
                case "--no-terrain": o.Terrain = false; break;
                case "--buildings": o.Buildings = true; break;
                case "--traffic": o.Traffic = true; o.Buildings = true; break;
                case "--no-shapes": o.Shapes = false; break;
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
        return o;
    }

    public sealed class HelpRequested : Exception;

    public const string Usage = """
        MapGl.Render - renders the map to a stream of frames, for ffmpeg or anything else.

          --path FILE          a GeoJSON or GPX file; the camera flies along its first line
          --out -              raw RGBA frames to standard output (the default)
          --out DIR            numbered PNGs in a directory instead
          --width N            default 1280, must be even
          --height N           default 720, must be even
          --fps N              default 30
          --seconds N          default 12
          --pitch DEG          camera tilt, default 55
          --resolution N       map units per pixel, default 6
          --bearing DEG        fixed bearing; the default follows the path's direction
          --spin DEG/S         turn the view as it flies
          --exaggeration N     terrain exaggeration, default 1.4
          --no-terrain         flat ground
          --buildings          streamed 3D buildings
          --traffic            cars and people on the streamed roads (implies --buildings)
          --no-shapes          do not draw the path file itself on the map
          --selftest           render the flight twice and check the two are identical,
                               instead of writing anything
          --sun                move the sun with the simulated clock
          --sun-start TIME     when the flight starts, UTC; the default is mid-morning where
                               the camera is, worked out from its longitude
          --sun-speed N        simulated seconds of sun per second of video, default 600
          --settle SECONDS     longest a frame waits for its tiles, default 8
          --basemap NAME       sentinel, osm, topo, canada or usgs; default sentinel
          --user-agent TEXT    what to tell the tile servers

        Frames go to standard output and everything else to standard error, so this works:

          MapGl.Render --path flight.gpx --out - ^
            | ffmpeg -f rawvideo -pixel_format rgba -video_size 1280x720 -framerate 30 ^
                     -i - -c:v libx264 -pix_fmt yuv420p flight.mp4

        On Windows run that from cmd rather than PowerShell, which rewrites bytes going
        through a pipe and will corrupt the frames.
        """;
}
