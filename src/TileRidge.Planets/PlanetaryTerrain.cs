using TileRidge.Terrain;
using TileRidge.Tiles;

namespace TileRidge.Planets;

/// <summary>
/// Relief on another world, from the elevation layers NASA's Solar System Treks publishes.
///
/// <para><b>You have to supply the two ends, and that is not laziness.</b> The underlying
/// products are real: Trek's own catalogue gives the lunar LOLA DEM as <c>Float32</c>, a single
/// 2.2 GB raster. What the <i>tile</i> service serves is an 8-bit rendering of it, and neither
/// the WMTS capabilities nor the catalogue record says what grey 0 and grey 255 mean. Measured
/// over one tile it is plainly a continuous height ramp - 102 distinct values in 256 pixels
/// square, not a shaded picture - so the shape is there and only the scale is missing.</para>
///
/// <para>Inventing the scale would give relief that looks entirely convincing and is wrong by a
/// factor nobody could spot. So the numbers come from the caller, who can take them from the
/// published description of whichever product they are using. For the Moon's LOLA that is about
/// -9,100 m to +10,800 m against a 1,737.4 km sphere; nothing here asserts that, because this
/// library has not measured it.</para>
///
/// <para>Eight bits over such a range is about 78 m a step, so expect terracing on a gentle
/// slope. It is approximate relief, not a survey.</para>
/// </summary>
public static class PlanetaryTerrain
{
    /// <summary>
    /// Turns an 8-bit greyscale elevation tile into heights, given what its two ends mean.
    /// </summary>
    /// <param name="minMetres">The elevation grey 0 stands for.</param>
    /// <param name="maxMetres">The elevation grey 255 stands for.</param>
    public static Func<TileKey, byte[], HeightTile?> GreyscaleDecoder(double minMetres, double maxMetres)
    {
        if (!double.IsFinite(minMetres) || !double.IsFinite(maxMetres) || maxMetres <= minMetres)
            throw new ArgumentException("The maximum has to be above the minimum, and both finite.", nameof(maxMetres));

        var span = (float)(maxMetres - minMetres);
        var baseline = (float)minMetres;

        return (key, bytes) =>
        {
            var (pixels, width, height) = ImageTileDecoder.DecodeToRgba(bytes);
            if (pixels is null || width <= 0 || height <= 0) return null;

            var heights = new float[width * height];
            for (var i = 0; i < heights.Length; i++)
            {
                // Red, because the three colour channels of a greyscale PNG decoded to RGBA all
                // carry the same value - and the fourth is alpha, which on these layers is where
                // "no data" lives rather than any part of the height.
                var alpha = pixels[i * 4 + 3];
                heights[i] = alpha < 128 ? float.NaN : baseline + pixels[i * 4] / 255f * span;
            }

            var tile = new HeightTile { Key = key, Width = width, Height = height, Heights = heights };
            tile.ComputeRange();
            return tile;
        };
    }

    /// <summary>
    /// Shows a body's relief, using the elevation layer named and the range you give for it.
    ///
    /// <para>Call it after <see cref="PlanetView.Show"/>, which turns terrain off - deliberately,
    /// since on most of these worlds there is nothing to turn on.</para>
    /// </summary>
    /// <param name="engine">The engine already showing this body.</param>
    /// <param name="body">Which world.</param>
    /// <param name="layer">The elevation layer, which must be one of this body's.</param>
    /// <param name="minMetres">What grey 0 means.</param>
    /// <param name="maxMetres">What grey 255 means.</param>
    /// <param name="httpClient">Optional, to share a client.</param>
    public static void Show(
        TileRidgeEngine engine,
        PlanetaryBody body,
        PlanetaryLayer layer,
        double minMetres,
        double maxMetres,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(layer);

        engine.SetTerrainSource(
            body.CreateSource(layer, httpClient),
            GreyscaleDecoder(minMetres, maxMetres));
    }
}
