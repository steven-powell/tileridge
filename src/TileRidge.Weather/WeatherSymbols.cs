using Mapsui;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using TileRidge.Geo;

namespace TileRidge.Weather;

/// <summary>What to draw at each post, beyond the colour of the field itself.</summary>
[Flags]
public enum WeatherSymbolKind
{
    None = 0,
    /// <summary>A mark where it is raining or snowing.</summary>
    Precipitation = 1,
    /// <summary>How much, in millimetres an hour or centimetres of snow.</summary>
    Amounts = 2,
    /// <summary>The temperature, in whole degrees.</summary>
    Temperature = 4,
    /// <summary>An arrow the wind is blowing towards.</summary>
    Wind = 8,
    /// <summary>The wind's speed, in kilometres an hour.</summary>
    WindSpeeds = 16,
}

/// <summary>
/// The weather as marks on the map: icons where it is wet, figures for the readings, arrows for
/// the wind.
///
/// <para>Mapsui features rather than anything of this engine's own, which is the point. The map
/// already composites a Mapsui layer onto the ground, per tile, so these drape over terrain and
/// curve onto the globe with everything else, on all three backends, with no new drawing code
/// anywhere. Anyone adding their own symbols - a trade route, a figure per county - does exactly
/// this and gets exactly that.</para>
///
/// <para>Sized in map units from the resolution they will be seen at, so they stay about the
/// same size on screen. Rebuild them when the view changes by much; <see cref="WeatherOverlay"/>
/// does that part.</para>
/// </summary>
public static class WeatherSymbols
{
    private static readonly GeometryFactory Factory = new();

    private static readonly Color Ink = new(245, 248, 252, 235);
    private static readonly Color Shade = new(14, 20, 30, 170);
    private static readonly Color RainBlue = new(96, 170, 240, 240);
    private static readonly Color SnowWhite = new(236, 244, 255, 245);
    private static readonly Color WindTeal = new(140, 220, 210, 225);

    /// <summary>
    /// Builds the marks for a snapshot.
    /// </summary>
    /// <param name="snapshot">The readings to draw.</param>
    /// <param name="kinds">Which marks are wanted.</param>
    /// <param name="metresPerPixel">
    /// Ground metres a pixel at the view centre, which is what sets how big a mark is in map
    /// units. Pass the camera's; a mark sized in metres and left alone would be a dot at one
    /// zoom and cover a country at the next.
    /// </param>
    /// <param name="maxMarks">
    /// The most posts to put a mark at. The field wants as many readings as the service will
    /// give; the marks want to be legible, and those are different numbers - a hundred icons
    /// across a frame touch each other. Posts are skipped evenly in both directions, so what is
    /// drawn is a coarser lattice of the same readings rather than a crowded corner of them.
    /// </param>
    public static IEnumerable<IFeature> For(WeatherSnapshot snapshot, WeatherSymbolKind kinds,
                                            double metresPerPixel, int maxMarks = 48)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (kinds == WeatherSymbolKind.None || metresPerPixel <= 0) yield break;

        // How many posts to step over, the same in both directions so the lattice stays square.
        var stride = 1;
        if (maxMarks > 0 && snapshot.Readings.Count > maxMarks)
        {
            var columns = Math.Max(1, snapshot.Columns);
            var rows = Math.Max(1, snapshot.Rows);
            while (stride < Math.Max(columns, rows)
                   && CeilDiv(columns, stride) * CeilDiv(rows, stride) > maxMarks)
                stride++;
        }

        for (var index = 0; index < snapshot.Readings.Count; index++)
        {
            if (stride > 1)
            {
                var column = index % Math.Max(1, snapshot.Columns);
                var row = index / Math.Max(1, snapshot.Columns);
                if (column % stride != 0 || row % stride != 0) continue;
            }
            var reading = snapshot.Readings[index];
            if (double.IsNaN(reading.TemperatureC)) continue;
            var centre = GeoJson.ToMercator(reading.Lon, reading.Lat);
            double x = centre.X, y = centre.Y;
            // Map units at this latitude, from pixels: Mercator stretches by sec(latitude), and
            // a symbol that ignored it would shrink towards the poles.
            var unit = metresPerPixel * TileRidge.Terrain.MercatorElevation.UnitsPerMetre(y);

            if (kinds.HasFlag(WeatherSymbolKind.Wind) && !double.IsNaN(reading.WindFromDegrees)
                && reading.WindSpeedKmh > 1)
            {
                foreach (var f in WindArrow(x, y, reading, unit)) yield return f;
            }

            if (kinds.HasFlag(WeatherSymbolKind.Precipitation) && reading.IsWet)
                yield return WetMark(x, y, reading, unit);

            var lines = new List<string>(3);
            if (kinds.HasFlag(WeatherSymbolKind.Temperature) && !double.IsNaN(reading.TemperatureC))
                lines.Add($"{reading.TemperatureC:0}\u00b0");
            if (kinds.HasFlag(WeatherSymbolKind.Amounts) && reading.IsWet)
                lines.Add(reading.IsSnow ? $"{reading.SnowfallCm:0.#} cm" : $"{reading.PrecipitationMm:0.#} mm");
            if (kinds.HasFlag(WeatherSymbolKind.WindSpeeds) && reading.WindSpeedKmh > 1)
                lines.Add($"{reading.WindSpeedKmh:0} km/h");

            if (lines.Count > 0)
                yield return Label(x, y - unit * 26, string.Join('\n', lines));
        }

        static int CeilDiv(int a, int b) => (a + b - 1) / b;
    }

    /// <summary>A short shaft with a head, pointing the way the wind is going.</summary>
    private static IEnumerable<IFeature> WindArrow(double x, double y, WeatherReading reading, double unit)
    {
        // Meteorology names the direction wind comes FROM; an arrow is more use pointing where
        // it is going, which is that plus half a turn.
        var towards = (reading.WindFromDegrees + 180.0) * Math.PI / 180.0;
        var ex = Math.Sin(towards);
        var ny = Math.Cos(towards);

        // Longer in a gale, but not without bound: past about 60 km/h the arrows would overlap
        // their neighbours and the field would read as a mat rather than as a flow.
        var length = unit * (14 + Math.Clamp(reading.WindSpeedKmh, 0, 60) * 0.45);
        var head = unit * 5.5;

        var tailX = x - ex * length * 0.5;
        var tailY = y - ny * length * 0.5;
        var tipX = x + ex * length * 0.5;
        var tipY = y + ny * length * 0.5;

        var shaft = new GeometryFeature(Factory.CreateLineString(new[]
        {
            new Coordinate(tailX, tailY),
            new Coordinate(tipX, tipY),
        }));
        shaft.Styles.Add(new VectorStyle
        {
            Line = new Pen(WindTeal, Math.Max(1.0, unit * 1.6)),
            Outline = null,
            Fill = null,
        });
        yield return shaft;

        // The head, as a filled triangle rather than two more lines: a line cap at this size
        // reads as a blob and the direction stops being legible.
        var leftX = tipX - ex * head + ny * head * 0.55;
        var leftY = tipY - ny * head - ex * head * 0.55;
        var rightX = tipX - ex * head - ny * head * 0.55;
        var rightY = tipY - ny * head + ex * head * 0.55;
        var tip = new GeometryFeature(Factory.CreatePolygon(new[]
        {
            new Coordinate(tipX, tipY),
            new Coordinate(leftX, leftY),
            new Coordinate(rightX, rightY),
            new Coordinate(tipX, tipY),
        }));
        tip.Styles.Add(new VectorStyle { Fill = new Brush(WindTeal), Outline = null, Line = null });
        yield return tip;
    }

    /// <summary>A drop or a flake, drawn as a small filled shape so it reads at any size.</summary>
    private static IFeature WetMark(double x, double y, WeatherReading reading, double unit)
    {
        var r = unit * (3.0 + reading.Intensity * 4.0);
        var colour = reading.IsSnow ? SnowWhite : RainBlue;
        var points = new List<Coordinate>();
        if (reading.IsSnow)
        {
            // A six-pointed star: unmistakably snow even at a few pixels across.
            for (var i = 0; i < 12; i++)
            {
                var a = i * Math.PI / 6;
                var rad = (i % 2 == 0) ? r : r * 0.42;
                points.Add(new Coordinate(x + Math.Cos(a) * rad, y + Math.Sin(a) * rad));
            }
        }
        else
        {
            // A drop: round at the bottom, drawn to a point at the top.
            for (var i = 0; i <= 14; i++)
            {
                var a = Math.PI * 1.5 + i * (Math.PI * 2 / 14);
                points.Add(new Coordinate(x + Math.Cos(a) * r, y + Math.Sin(a) * r * 0.9));
            }
            points.Add(new Coordinate(x, y + r * 2.1));
        }
        points.Add(points[0]);

        var mark = new GeometryFeature(Factory.CreatePolygon(points.ToArray()));
        mark.Styles.Add(new VectorStyle
        {
            Fill = new Brush(colour),
            Outline = new Pen(Shade, Math.Max(0.5, unit * 0.5)),
            Line = null,
        });
        return mark;
    }

    private static IFeature Label(double x, double y, string text)
    {
        var point = new GeometryFeature(Factory.CreatePoint(new Coordinate(x, y)));
        point.Styles.Add(new LabelStyle
        {
            Text = text,
            ForeColor = Ink,
            BackColor = new Brush(Shade),
            Halo = new Pen(new Color(0, 0, 0, 150), 2),
            Font = new Font { Size = 13, Bold = true },
            HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
            VerticalAlignment = LabelStyle.VerticalAlignmentEnum.Center,
            LineHeight = 1.15,
        });
        return point;
    }
}
