namespace TileRidge.Data;

/// <summary>
/// A rectangle of numbers over longitude and latitude: what a weather model, a census or a trade
/// table gives you before anybody has decided what colour it should be.
///
/// <para>Deliberately small and dumb. It knows where its corners are, how far apart its posts
/// stand and what the number at each post is, and it can be asked for a value anywhere in
/// between. Everything else - where the numbers came from, what they mean, what colour they
/// should read as - belongs to whoever built it.</para>
///
/// <para><see cref="double.NaN"/> is a hole: a post where there is no reading. A sample touching
/// one falls back to the nearest post that does have a reading rather than dragging NaN across
/// the neighbourhood, so a single gap costs a soft patch instead of a square of nothing.</para>
/// </summary>
public sealed class ValueGrid
{
    private readonly double[] _values;

    /// <param name="west">Longitude of the first column, degrees.</param>
    /// <param name="south">Latitude of the first row, degrees.</param>
    /// <param name="stepLon">Degrees of longitude between columns; positive, going east.</param>
    /// <param name="stepLat">Degrees of latitude between rows; positive, going north.</param>
    /// <param name="columns">Posts across.</param>
    /// <param name="rows">Posts up.</param>
    /// <param name="values">Row-major from the south-west corner, <c>columns * rows</c> of them.</param>
    public ValueGrid(double west, double south, double stepLon, double stepLat,
                     int columns, int rows, double[] values)
    {
        if (columns < 1 || rows < 1) throw new ArgumentException("a grid needs at least one post");
        if (values is null || values.Length != columns * rows)
            throw new ArgumentException($"expected {columns * rows} values, got {values?.Length ?? 0}", nameof(values));
        if (stepLon <= 0 || stepLat <= 0) throw new ArgumentException("steps go east and north, so both are positive");
        West = west; South = south; StepLon = stepLon; StepLat = stepLat;
        Columns = columns; Rows = rows;
        _values = values;
    }

    public double West { get; }
    public double South { get; }
    public double StepLon { get; }
    public double StepLat { get; }
    public int Columns { get; }
    public int Rows { get; }
    public double East => West + StepLon * (Columns - 1);
    public double North => South + StepLat * (Rows - 1);

    /// <summary>The value at a post, row 0 being the southernmost.</summary>
    public double this[int column, int row] => _values[row * Columns + column];

    /// <summary>
    /// The value at a point, mixed between the four posts around it.
    ///
    /// Outside the grid it holds the edge value rather than returning nothing, because a field
    /// fetched for the view is always a shade smaller than the tiles drawn from it and an honest
    /// NaN at the margin would show as a ragged border.
    /// </summary>
    public double Sample(double lon, double lat)
    {
        var fx = Math.Clamp((lon - West) / StepLon, 0, Columns - 1);
        var fy = Math.Clamp((lat - South) / StepLat, 0, Rows - 1);
        var x0 = (int)Math.Floor(fx);
        var y0 = (int)Math.Floor(fy);
        var x1 = Math.Min(x0 + 1, Columns - 1);
        var y1 = Math.Min(y0 + 1, Rows - 1);
        var tx = fx - x0;
        var ty = fy - y0;

        var a = this[x0, y0];
        var b = this[x1, y0];
        var c = this[x0, y1];
        var d = this[x1, y1];

        // A hole takes the nearest reading rather than poisoning the mix.
        if (double.IsNaN(a) || double.IsNaN(b) || double.IsNaN(c) || double.IsNaN(d))
        {
            var near = (tx < 0.5 ? (ty < 0.5 ? a : c) : (ty < 0.5 ? b : d));
            if (!double.IsNaN(near)) return near;
            foreach (var v in new[] { a, b, c, d })
                if (!double.IsNaN(v)) return v;
            return double.NaN;
        }

        var top = a + (b - a) * tx;
        var bottom = c + (d - c) * tx;
        return top + (bottom - top) * ty;
    }

    /// <summary>The smallest and largest reading, holes ignored. For a legend, or for a check.</summary>
    public (double Low, double High) Range()
    {
        var low = double.PositiveInfinity;
        var high = double.NegativeInfinity;
        foreach (var v in _values)
        {
            if (double.IsNaN(v)) continue;
            if (v < low) low = v;
            if (v > high) high = v;
        }
        return double.IsInfinity(low) ? (double.NaN, double.NaN) : (low, high);
    }
}
