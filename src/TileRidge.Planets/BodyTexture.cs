using BruTile;
using TileRidge.Tiles;

namespace TileRidge.Planets;

/// <summary>
/// A whole body as one equirectangular image, ready to wrap on a sphere.
///
/// <para>This is the other way to draw a planet, and it is the right one for a planetarium. The
/// map in this library is a tile pyramid because a map is something you zoom into; a body a few
/// hundred pixels across among a dozen others is not. One image per body, one sphere each, no
/// pyramid, no cache, no camera - and no hole at the poles, because an equirectangular image
/// covers them and Web Mercator does not.</para>
///
/// <para>It also makes a gas giant no different from anything else. Jupiter and Saturn have no
/// surface to map and NASA publishes no tiles for them, but they are a single cloud-top picture,
/// which is exactly what this returns - so a planetarium that can draw this can draw them from
/// any image with the same convention.</para>
///
/// <para>The image is returned rather than uploaded, and that is deliberate: the sphere belongs
/// to whatever surface the planetarium already draws its stars on, and this library has no
/// business deciding what that is.</para>
/// </summary>
public static class BodyTexture
{
    /// <summary>
    /// The deepest level this will build, whatever a layer publishes.
    ///
    /// <para>Level 4 is 8,192 by 4,096 - 134 MB of RGBA and 512 tiles - and each level after it
    /// is four times both. Level 6 overflows the <c>int</c> that sizes the array before it
    /// overflows anything else, so the limit has to be here rather than left to the catalogue:
    /// Venus publishes level 10, which would be 68 terabytes.</para>
    ///
    /// <para>It is not a real restriction. A body wants about twice its drawn width in texture,
    /// and level 4 covers a sphere four thousand pixels across - larger than any screen a
    /// planetarium draws a moon on.</para>
    /// </summary>
    public const int DeepestLevel = 4;

    /// <summary>A whole body unrolled: RGBA8, rows from the north pole down, columns from 180 west.</summary>
    /// <param name="Pixels">Row-major RGBA8, <c>Width * Height * 4</c> bytes.</param>
    /// <param name="Width">Pixels across, always twice <see cref="Height"/>.</param>
    /// <param name="Height">Pixels from pole to pole.</param>
    /// <param name="Level">Which level of the service it was built from, or -1 for an image supplied directly.</param>
    /// <param name="Attribution">Who to credit for the imagery.</param>
    /// <param name="MissingTiles">
    /// How many of the tiles it was built from never arrived. <b>Check this.</b> Each one is a
    /// transparent square in an otherwise plausible planet, and a texture that is 3% holes still
    /// looks like a texture - which is how a bad network turns into a permanent artefact nobody
    /// traces back.
    /// </param>
    public readonly record struct Unrolled(
        byte[] Pixels, int Width, int Height, int Level, string Attribution, int MissingTiles = 0)
    {
        /// <summary>Whether every tile arrived.</summary>
        public bool Complete => MissingTiles == 0;

        /// <summary>
        /// An image somebody already has, in the same convention: rows from the north pole down,
        /// columns from 180 west, twice as wide as it is tall.
        ///
        /// <para>This is how a gas giant gets drawn. Jupiter and Saturn have no surface to map
        /// and no tile service publishes them, but a cloud-top picture is exactly this shape -
        /// so one goes on a sphere with no catalogue entry and no network at all.</para>
        /// </summary>
        /// <exception cref="ArgumentException">If the image is not twice as wide as it is tall.</exception>
        public static Unrolled FromImage(byte[] imageBytes, string attribution)
        {
            ArgumentNullException.ThrowIfNull(imageBytes);
            var (pixels, width, height) = TileRidge.Tiles.ImageTileDecoder.DecodeToRgba(imageBytes);
            if (pixels is null || width <= 0 || height <= 0)
                throw new ArgumentException("Not an image this can decode.", nameof(imageBytes));
            // Checked rather than trusted: an image that is not 2:1 wraps onto the sphere with
            // the poles in the wrong place, which reads as a planet tilted by an amount nobody
            // asked for.
            if (width != height * 2)
                throw new ArgumentException(
                    $"An equirectangular image must be twice as wide as it is tall; this is {width}x{height}.",
                    nameof(imageBytes));
            return new Unrolled(pixels, width, height, -1, attribution ?? "");
        }

        /// <summary>Longitude and latitude of a pixel's centre, which is what a UV sphere needs.</summary>
        public (double Longitude, double Latitude) At(int x, int y)
            => ((x + 0.5) / Width * 360.0 - 180.0, 90.0 - (y + 0.5) / Height * 180.0);
    }

    /// <summary>
    /// Builds the image for a body at a given level: <c>2^(level+1)</c> by <c>2^level</c> tiles,
    /// so level 3 is 4096 by 2048 and level 5 is 16384 by 8192.
    ///
    /// <para>Pick the level from how big the body will be on screen, not from what is published.
    /// A moon two hundred pixels across shows nothing a 1024-wide image does not already have,
    /// and the tile count is four times larger each level: level 3 is 128 tiles, level 6 is
    /// 8,192.</para>
    /// </summary>
    /// <param name="body">Which world.</param>
    /// <param name="layer">Which mosaic, or the body's first if none is named.</param>
    /// <param name="level">
    /// The service level to read. Clamped to what the layer actually publishes, because asking
    /// deeper gives blank tiles with a 200 beside them.
    /// </param>
    /// <param name="httpClient">Optional, to share a client and its connection pool.</param>
    /// <param name="cancellationToken">Cancels the fetch.</param>
    /// <returns>The image, or null if nothing at all came back.</returns>
    public static async Task<Unrolled?> BuildAsync(
        PlanetaryBody body,
        PlanetaryLayer? layer = null,
        int level = 3,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var chosen = layer ?? body.Default;
        level = Math.Clamp(level, 0, Math.Min(chosen.MaxLevel, DeepestLevel));

        const int tileSize = 256;
        var across = 2 << level;
        var down = 1 << level;
        var width = across * tileSize;
        var height = down * tileSize;

        var pixels = new byte[width * height * 4];
        using var source = new TrekTileSource(body.TrekName, chosen.Layer, chosen.Extension, chosen.MaxLevel, httpClient);

        var drew = 0;
        var missing = 0;
        // A row at a time rather than all at once: level 5 is 2,048 tiles, and firing every
        // request at a public service in one go is neither polite nor faster.
        for (var ty = 0; ty < down; ty++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = Enumerable.Range(0, across).Select(async tx =>
            {
                var info = new TileInfo { Index = new TileIndex(tx, ty, level) };
                try
                {
                    var bytes = await source.GetTileAsync(info, cancellationToken).ConfigureAwait(false);
                    if (bytes is null or { Length: 0 }) return (tx, (DecodedTile?)null);
                    return (tx, ImageTileDecoder.Decode(new TileKey(level, tx, ty), bytes));
                }
                catch (OperationCanceledException) { throw; }
                catch (HttpRequestException) { return (tx, (DecodedTile?)null); }
                catch (IOException) { return (tx, (DecodedTile?)null); }
            });

            foreach (var (tx, tile) in await Task.WhenAll(row).ConfigureAwait(false))
            {
                if (tile is null) { missing++; continue; }
                drew++;
                for (var y = 0; y < tile.Height && y < tileSize; y++)
                {
                    var into = ((ty * tileSize + y) * width + tx * tileSize) * 4;
                    var from = y * tile.Width * 4;
                    var run = Math.Min(tile.Width, tileSize) * 4;
                    Array.Copy(tile.Pixels, from, pixels, into, run);
                }
            }
        }

        if (drew == 0) return null;
        return new Unrolled(pixels, width, height, level, chosen.Attribution, missing);
    }

    /// <summary>
    /// The level whose image is about as detailed as a body of this many pixels across can show.
    ///
    /// <para>A sphere <c>d</c> pixels wide needs about <c>2d</c> pixels of texture around its
    /// equator for one texel a pixel at the middle of the disc, so the level follows from the
    /// width and nothing else. Clamped to what the layer publishes.</para>
    /// </summary>
    public static int LevelFor(PlanetaryBody body, double diameterPixels, PlanetaryLayer? layer = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        var chosen = layer ?? body.Default;
        if (diameterPixels <= 0) return 0;
        // width = 2^(level+1) * 256, and we want width >= 2 * diameter.
        var wanted = Math.Log2(Math.Max(diameterPixels, 1) / 256.0);
        return Math.Clamp((int)Math.Ceiling(wanted), 0, Math.Min(chosen.MaxLevel, DeepestLevel));
    }

    /// <summary>
    /// A unit sphere with equirectangular texture coordinates: the mesh this image goes on.
    ///
    /// <para>Positions are on the unit sphere with +Z through the north pole and +X through
    /// longitude zero; scale by the body's radius in whatever units the caller draws in. The
    /// seam at 180 degrees is doubled - the last column of vertices repeats the first with
    /// <c>u = 1</c> rather than <c>u = 0</c> - because a single wrapped column makes the whole
    /// texture run backwards across one strip of triangles, which is a thin bright line of the
    /// entire map squeezed into a degree.</para>
    /// </summary>
    /// <param name="segments">Divisions around the equator. Twice that many is a good number of rows.</param>
    public static (float[] Positions, float[] TexCoords, int[] Indices) UnitSphere(int segments = 64)
    {
        segments = Math.Max(segments, 4);
        var rows = Math.Max(segments / 2, 2);
        var positions = new float[(rows + 1) * (segments + 1) * 3];
        var uv = new float[(rows + 1) * (segments + 1) * 2];
        var indices = new List<int>(rows * segments * 6);

        for (var r = 0; r <= rows; r++)
        {
            var v = (double)r / rows;                 // 0 at the north pole, 1 at the south
            var lat = (0.5 - v) * Math.PI;
            var cosLat = Math.Cos(lat);
            var sinLat = Math.Sin(lat);
            for (var c = 0; c <= segments; c++)
            {
                var u = (double)c / segments;         // 0 at 180 west, 1 at 180 east
                var lon = (u - 0.5) * 2 * Math.PI;
                var i = r * (segments + 1) + c;
                positions[i * 3] = (float)(cosLat * Math.Cos(lon));
                positions[i * 3 + 1] = (float)(cosLat * Math.Sin(lon));
                positions[i * 3 + 2] = (float)sinLat;
                uv[i * 2] = (float)u;
                uv[i * 2 + 1] = (float)v;
            }
        }

        for (var r = 0; r < rows; r++)
        for (var c = 0; c < segments; c++)
        {
            var a = r * (segments + 1) + c;
            var b = a + segments + 1;
            // Counter-clockwise seen from outside, which is the winding whose normal points out.
            indices.Add(a); indices.Add(b); indices.Add(a + 1);
            indices.Add(a + 1); indices.Add(b); indices.Add(b + 1);
        }

        return (positions, uv, [.. indices]);
    }
}
