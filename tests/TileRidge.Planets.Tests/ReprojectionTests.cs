using BruTile;
using TileRidge.Planets;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>
/// That equirectangular tiles come out of the Mercator pyramid in the right place.
///
/// <para>Nothing here touches the network, and nothing here looks at a photograph. The source is
/// a grid that paints its own position into every pixel, so a reprojected tile can be read back
/// as "this output pixel came from that longitude and that latitude" and checked against the
/// projection directly. A mirror, a half-world shift or a flipped row is then an exact failure
/// rather than a picture that still looks like a planet.</para>
///
/// <para>That matters more than it sounds. Longitude east-positive and longitude west-positive
/// differ by a reflection, and a reflected Mars is a perfectly plausible Mars to anyone who has
/// not learnt the map - which is why the second half of this file flips each axis on purpose and
/// insists the checks go red.</para>
/// </summary>
public class ReprojectionTests
{
    private const double Half = 20037508.342789244;

    /// <summary>
    /// An equirectangular source whose pixels encode where they are: red carries the column of
    /// the whole grid, green the row, both scaled into a byte.
    /// </summary>
    private sealed class Ruler : ITileByteSource
    {
        private readonly int _maxLevel;
        private readonly bool _flipLongitude;
        private readonly bool _flipLatitude;

        public Ruler(int maxLevel, bool flipLongitude = false, bool flipLatitude = false)
        {
            _maxLevel = maxLevel;
            _flipLongitude = flipLongitude;
            _flipLatitude = flipLatitude;
            Schema = new BruTile.Predefined.GlobalSphericalMercator("rgba", YAxis.OSM, 0, maxLevel, "ruler");
        }

        public ITileSchema Schema { get; }
        public string Name => "ruler";
        public int Requests { get; private set; }

        public Task<byte[]?> GetTileAsync(TileInfo info, CancellationToken ct)
        {
            Requests++;
            var z = info.Index.Level;
            if (z > _maxLevel) return Task.FromResult<byte[]?>(null);
            var across = 2 << z;
            var down = 1 << z;
            if (info.Index.Col < 0 || info.Index.Col >= across) return Task.FromResult<byte[]?>(null);
            if (info.Index.Row < 0 || info.Index.Row >= down) return Task.FromResult<byte[]?>(null);

            const int size = 256;
            var bytes = new byte[RawTile.SizeOf(size, size)];
            RawTile.WriteHeader(bytes, size, size);
            var at = RawTile.HeaderBytes;
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                // Longitude and latitude of this source pixel, straight from the grid.
                var lon = (info.Index.Col * size + x + 0.5) / (across * size) * 360.0 - 180.0;
                var lat = 90.0 - (info.Index.Row * size + y + 0.5) / (down * size) * 180.0;
                if (_flipLongitude) lon = -lon;
                if (_flipLatitude) lat = -lat;
                bytes[at++] = (byte)Math.Clamp((lon + 180.0) / 360.0 * 255.0 + 0.5, 0, 255);
                bytes[at++] = (byte)Math.Clamp((lat + 90.0) / 180.0 * 255.0 + 0.5, 0, 255);
                bytes[at++] = 0;
                bytes[at++] = 255;
            }
            return Task.FromResult<byte[]?>(bytes);
        }
    }

    private static Extent ExtentOf(int z, int x, int y)
    {
        var span = 2 * Half / (1 << z);
        var minX = -Half + x * span;
        var maxY = Half - y * span;
        return new Extent(minX, maxY - span, minX + span, maxY);
    }

    private static double LatitudeOf(double worldY)
        => Math.Atan(Math.Sinh(worldY / Half * Math.PI)) * 180.0 / Math.PI;

    /// <summary>Reads the longitude and latitude a reprojected pixel says it came from.</summary>
    private static async Task<(double Lon, double Lat)> ReadAsync(
        EquirectangularSource source, int z, int x, int y, int px, int py)
    {
        var info = new TileInfo { Index = new TileIndex(x, y, z), Extent = ExtentOf(z, x, y) };
        var bytes = await source.GetTileAsync(info, CancellationToken.None);
        Assert.NotNull(bytes);
        var tile = ImageTileDecoder.Decode(new TileKey(z, x, y), bytes!);
        Assert.NotNull(tile);
        var at = (py * tile!.Width + px) * 4;
        return (tile.Pixels[at] / 255.0 * 360.0 - 180.0, tile.Pixels[at + 1] / 255.0 * 180.0 - 90.0);
    }

    [Fact]
    public async Task EveryPixelComesFromTheLongitudeAndLatitudeTheProjectionSaysItShould()
    {
        using var source = new EquirectangularSource(new Ruler(6), "ruler", 6, 7);

        // A spread of tiles and pixels: two levels, both hemispheres, corners and middles.
        (int Z, int X, int Y, int Px, int Py)[] samples =
        [
            (2, 0, 1, 10, 10), (2, 3, 1, 200, 40), (2, 1, 2, 128, 128),
            (3, 5, 3, 64, 192), (3, 0, 4, 250, 5), (4, 9, 7, 33, 220),
        ];

        foreach (var (z, x, y, px, py) in samples)
        {
            var (lon, lat) = await ReadAsync(source, z, x, y, px, py);
            var extent = ExtentOf(z, x, y);
            var wantLon = (extent.MinX + (px + 0.5) / 256.0 * (extent.MaxX - extent.MinX)) / Half * 180.0;
            var wantLat = LatitudeOf(extent.MaxY - (py + 0.5) / 256.0 * (extent.MaxY - extent.MinY));

            // One byte over 360 degrees is 1.41 degrees, and bilinear mixing between two source
            // pixels moves it a little further; two degrees is tight enough to catch a flip,
            // which is a whole hemisphere out.
            Assert.True(Math.Abs(lon - wantLon) < 2.0,
                $"tile {z}/{x}/{y} pixel ({px},{py}): longitude {lon:F2}, expected {wantLon:F2}");
            Assert.True(Math.Abs(lat - wantLat) < 2.0,
                $"tile {z}/{x}/{y} pixel ({px},{py}): latitude {lat:F2}, expected {wantLat:F2}");
        }
    }

    [Fact]
    public async Task ASourceWhoseLongitudeRunsTheOtherWayIsCaught()
    {
        using var source = new EquirectangularSource(new Ruler(6, flipLongitude: true), "ruler", 6, 7);
        var (lon, _) = await ReadAsync(source, 2, 3, 1, 200, 40);
        var extent = ExtentOf(2, 3, 1);
        var wantLon = (extent.MinX + 200.5 / 256.0 * (extent.MaxX - extent.MinX)) / Half * 180.0;
        Assert.True(Math.Abs(lon - wantLon) > 20.0,
            $"a mirrored source read as correct: {lon:F2} against {wantLon:F2}");
    }

    [Fact]
    public async Task ASourceWhoseLatitudeRunsTheOtherWayIsCaught()
    {
        using var source = new EquirectangularSource(new Ruler(6, flipLatitude: true), "ruler", 6, 7);
        var (_, lat) = await ReadAsync(source, 2, 1, 2, 128, 128);
        var extent = ExtentOf(2, 1, 2);
        var wantLat = LatitudeOf(extent.MaxY - 128.5 / 256.0 * (extent.MaxY - extent.MinY));
        Assert.True(Math.Abs(lat - wantLat) > 20.0,
            $"an upside-down source read as correct: {lat:F2} against {wantLat:F2}");
    }

    [Fact]
    public async Task TilesEitherSideOfASeamJoinAlongTheEdgeTheyShare()
    {
        using var source = new EquirectangularSource(new Ruler(6), "ruler", 6, 7);
        // The right-hand column of one tile and the left-hand column of its neighbour are half a
        // pixel apart on the ground, so they must read as very nearly the same longitude. This is
        // the check a per-tile extent error fails and a single-tile check cannot see.
        var (leftLon, leftLat) = await ReadAsync(source, 3, 2, 3, 255, 100);
        var (rightLon, rightLat) = await ReadAsync(source, 3, 3, 3, 0, 100);
        Assert.True(Math.Abs(rightLon - leftLon) < 2.5, $"{leftLon:F2} then {rightLon:F2}");
        Assert.True(Math.Abs(rightLat - leftLat) < 0.5, $"{leftLat:F2} then {rightLat:F2}");
    }

    [Fact]
    public async Task TheAntimeridianComesRoundRatherThanRunningOut()
    {
        using var source = new EquirectangularSource(new Ruler(6), "ruler", 6, 7);
        // The westmost tile's left column is 180 west and the eastmost tile's right column is 180
        // east, which is the same meridian. Without the wrap the first of those reads the edge
        // pixel twice and the seam shows.
        var (west, _) = await ReadAsync(source, 2, 0, 1, 0, 100);
        var (east, _) = await ReadAsync(source, 2, 3, 1, 255, 100);
        Assert.True(west < -175.0, $"westmost pixel read {west:F2}");
        Assert.True(east > 175.0, $"eastmost pixel read {east:F2}");
    }

    [Fact]
    public async Task ASourceThatAnswersNothingGivesNoTileRatherThanABlackOne()
    {
        // Answering with black would be recorded as drawn and never retried, which is how a
        // transient outage becomes a permanent hole in the map.
        using var source = new EquirectangularSource(new Ruler(-1), "ruler", 0, 1);
        var info = new TileInfo { Index = new TileIndex(0, 0, 0), Extent = ExtentOf(0, 0, 0) };
        Assert.Null(await source.GetTileAsync(info, CancellationToken.None));
    }

    [Fact]
    public async Task OneOutputTileAsksForOnlyAHandfulOfSourceTiles()
    {
        // The reprojection used to await per pixel, which is 65,536 fetches of four tiles. If
        // this ever climbs back into the thousands, that is what has happened.
        var ruler = new Ruler(6);
        using var source = new EquirectangularSource(ruler, "ruler", 6, 7);
        var info = new TileInfo { Index = new TileIndex(5, 3, 3), Extent = ExtentOf(3, 5, 3) };
        await source.GetTileAsync(info, CancellationToken.None);
        Assert.InRange(ruler.Requests, 1, 12);
    }

    [Theory]
    // A Mercator tile's latitude span decides how deep to read: 180 degrees is the whole source
    // at level 0, 90 is level 1, and so on, which is what keeps one output pixel near one source
    // pixel at the equator and at the pole alike.
    [InlineData(0, 180.0, 8, 0)]
    [InlineData(2, 45.0, 8, 2)]
    [InlineData(5, 5.625, 8, 5)]
    [InlineData(9, 0.1, 8, 8)]   // past the end of the source: clamped, not asked for
    public void TheSourceLevelFollowsTheLatitudeSpanAndStopsAtWhatIsPublished(
        int mercatorLevel, double degrees, int sourceMax, int expected)
        => Assert.Equal(expected, EquirectangularSource.SourceLevelFor(mercatorLevel, degrees, sourceMax));

    [Fact]
    public void AMercatorLevelIsOneDeeperThanTheEquirectangularOneItMatches()
        // A source tile is 180 degrees across at level 0 and a Mercator tile is 360, so the two
        // have the same pixel scale at the equator one level apart. Offering deeper magnifies.
        => Assert.Equal(9, EquirectangularSource.MercatorLevelFor(8));
}
