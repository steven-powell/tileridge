using Mapsui;
using SkiaSharp;
using TileRidge.Geo;

namespace TileRidge.Overlays;

/// <summary>
/// A picture pinned to the ground by its corners: a site plan, a survey, a drone photograph of
/// the property.
///
/// <para>Four corners rather than a box, because a photograph is rarely square to north. Give
/// them in the order they appear in the picture - top left, top right, bottom right, bottom left
/// - and the picture is warped onto the ground to match, perspective and all. A rectangle in
/// longitude and latitude is the common case and has its own factory.</para>
///
/// <para>The image is held decoded, so it is drawn straight into each tile that touches it. A
/// large photograph costs its own pixels in memory once, not once per tile.</para>
/// </summary>
public sealed class GroundImage : IDisposable
{
    private readonly bool _ownsImage;
    private bool _disposed;

    /// <param name="image">The picture. Disposed with this object unless <paramref name="ownsImage"/> is false.</param>
    /// <param name="corners">
    /// Four corners in world Mercator, in the order they appear in the picture: top left, top
    /// right, bottom right, bottom left.
    /// </param>
    public GroundImage(SKImage image, IReadOnlyList<MPoint> corners, bool ownsImage = true)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(corners);
        if (corners.Count != 4)
            throw new ArgumentException("A ground image is placed by exactly four corners.", nameof(corners));

        Image = image;
        Corners = [.. corners];
        _ownsImage = ownsImage;

        var minX = Math.Min(Math.Min(Corners[0].X, Corners[1].X), Math.Min(Corners[2].X, Corners[3].X));
        var maxX = Math.Max(Math.Max(Corners[0].X, Corners[1].X), Math.Max(Corners[2].X, Corners[3].X));
        var minY = Math.Min(Math.Min(Corners[0].Y, Corners[1].Y), Math.Min(Corners[2].Y, Corners[3].Y));
        var maxY = Math.Max(Math.Max(Corners[0].Y, Corners[1].Y), Math.Max(Corners[2].Y, Corners[3].Y));
        Bounds = new MRect(minX, minY, maxX, maxY);
    }

    /// <summary>Caller's own name for it. Not required, and not required to be unique.</summary>
    public string? Id { get; init; }

    public SKImage Image { get; }

    /// <summary>Top left, top right, bottom right, bottom left, in world Mercator.</summary>
    public IReadOnlyList<MPoint> Corners { get; }

    /// <summary>The area it covers, in world Mercator. Used to skip tiles it cannot reach.</summary>
    public MRect Bounds { get; }

    /// <summary>0 invisible, 1 solid. The default lets the map show through a little.</summary>
    public float Opacity { get; set; } = 1f;

    /// <summary>Lower draws first, so a higher number sits on top. Equal numbers keep their order.</summary>
    public int ZOrder { get; init; }

    /// <summary>Whether to draw it at all.</summary>
    public bool Visible { get; set; } = true;

    // ---- making one ---------------------------------------------------------

    /// <summary>
    /// A picture over a rectangle of longitude and latitude, north up. The common case: a plan or
    /// an orthophoto exported with its bounds.
    /// </summary>
    public static GroundImage FromLonLatBox(SKImage image, double west, double south, double east, double north,
                                            bool ownsImage = true)
    {
        var tl = GeoJson.ToMercator(Math.Min(west, east), Math.Max(south, north));
        var br = GeoJson.ToMercator(Math.Max(west, east), Math.Min(south, north));
        return new GroundImage(image, [tl, new MPoint(br.X, tl.Y), br, new MPoint(tl.X, br.Y)], ownsImage);
    }

    /// <summary>
    /// A picture whose four corners are known in longitude and latitude, in the order they appear
    /// in it: top left, top right, bottom right, bottom left.
    /// </summary>
    public static GroundImage FromLonLatCorners(SKImage image,
        (double Lon, double Lat) topLeft, (double Lon, double Lat) topRight,
        (double Lon, double Lat) bottomRight, (double Lon, double Lat) bottomLeft,
        bool ownsImage = true)
        => new(image,
            [
                GeoJson.ToMercator(topLeft.Lon, topLeft.Lat),
                GeoJson.ToMercator(topRight.Lon, topRight.Lat),
                GeoJson.ToMercator(bottomRight.Lon, bottomRight.Lat),
                GeoJson.ToMercator(bottomLeft.Lon, bottomLeft.Lat),
            ], ownsImage);

    /// <summary>
    /// A picture over a rectangle of longitude and latitude, from encoded bytes - PNG, JPEG or
    /// anything else Skia reads.
    /// </summary>
    public static GroundImage FromBytes(ReadOnlySpan<byte> encoded,
                                        double west, double south, double east, double north)
        => FromLonLatBox(Decode(encoded), west, south, east, north);

    /// <summary>A picture over a rectangle of longitude and latitude, read from a file.</summary>
    public static GroundImage FromFile(string path, double west, double south, double east, double north)
        => FromBytes(File.ReadAllBytes(path), west, south, east, north);

    /// <summary>
    /// A picture whose corners are known, from encoded bytes, in the order they appear in it.
    /// </summary>
    public static GroundImage FromBytes(ReadOnlySpan<byte> encoded,
        (double Lon, double Lat) topLeft, (double Lon, double Lat) topRight,
        (double Lon, double Lat) bottomRight, (double Lon, double Lat) bottomLeft)
        => FromLonLatCorners(Decode(encoded), topLeft, topRight, bottomRight, bottomLeft);

    private static SKImage Decode(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length == 0) throw new ArgumentException("No image bytes.", nameof(encoded));
        var image = SKImage.FromEncodedData(encoded.ToArray());
        return image ?? throw new ArgumentException(
            "Those bytes are not a picture Skia can read.", nameof(encoded));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsImage) Image.Dispose();
    }
}
