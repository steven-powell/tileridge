using BruTile;
using BruTile.Predefined;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using SkiaSharp;
using TileRidge.Interop;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Mapsui's vector layers reach the map as tiles this source renders. What can go wrong without
/// anything throwing is that the tile is rendered for the wrong extent, so the geometry is drawn
/// into a tile that does not contain it — or into none at all.
/// </summary>
public class MapsuiVectorSourceTests
{
    private static readonly GlobalSphericalMercator Schema = new();

    // Somewhere with no round numbers in it, so a sign or an axis swap cannot pass by luck.
    private const double CentreX = 544_000, CentreY = 6_868_000, HalfSpan = 1_200;

    private static Map MapWithAZone()
    {
        var ring = new LinearRing(
        [
            new Coordinate(CentreX - HalfSpan, CentreY - HalfSpan),
            new Coordinate(CentreX + HalfSpan, CentreY - HalfSpan),
            new Coordinate(CentreX + HalfSpan, CentreY + HalfSpan),
            new Coordinate(CentreX - HalfSpan, CentreY + HalfSpan),
            new Coordinate(CentreX - HalfSpan, CentreY - HalfSpan),
        ]);
        var zone = new GeometryFeature(new Polygon(ring));
        zone.Styles.Add(new VectorStyle
        {
            Fill = new Brush(new Color(220, 30, 30)),
            Outline = new Pen(new Color(0, 0, 0), 3),
        });

        var map = new Map();
        map.Layers.Add(new MemoryLayer("zones") { Features = [zone] });
        return map;
    }

    /// <summary>The tile covering a point, on the schema's own grid rather than by arithmetic here.</summary>
    private static TileInfo TileAt(double x, double y, int level)
    {
        var res = Schema.Resolutions[level].UnitsPerPixel;
        var span = res * Schema.GetTileWidth(level);
        var col = (int)Math.Floor((x - Schema.Extent.MinX) / span);
        var fromBottom = (int)Math.Floor((y - Schema.Extent.MinY) / span);
        var row = Schema.YAxis == YAxis.OSM ? (1 << level) - 1 - fromBottom : fromBottom;
        return new TileInfo
        {
            Index = new TileIndex(col, row, level),
            Extent = TileTransform.TileToWorld(new TileRange(col, row), level, Schema),
        };
    }

    [Fact]
    public async Task A_tile_holding_the_geometry_comes_back_with_something_on_it()
    {
        using var source = new MapsuiVectorSource(MapWithAZone());
        var bytes = await source.GetTileAsync(TileAt(CentreX, CentreY, 14), CancellationToken.None);

        Assert.NotNull(bytes);
        using var bitmap = SKBitmap.Decode(bytes);
        Assert.NotNull(bitmap);
        Assert.Equal(Schema.GetTileWidth(14), bitmap.Width);

        var covered = bitmap.Pixels.Count(p => p.Alpha > 8);
        Assert.True(covered > bitmap.Pixels.Length / 100,
                    $"only {covered} of {bitmap.Pixels.Length} pixels were drawn on");
    }

    /// <summary>
    /// The one that catches an extent computed wrongly: a tile a long way from the geometry must
    /// come back empty, and empty must mean null rather than a transparent texture to upload.
    /// </summary>
    [Fact]
    public async Task A_tile_a_long_way_off_comes_back_empty()
    {
        using var source = new MapsuiVectorSource(MapWithAZone());
        var faraway = TileAt(CentreX + 2_000_000, CentreY - 1_500_000, 14);
        Assert.Null(await source.GetTileAsync(faraway, CancellationToken.None));
        Assert.Equal(1, source.EmptyCount);
    }

    [Fact]
    public async Task A_map_with_nothing_but_tile_layers_renders_nothing()
    {
        var map = new Map();
        using var source = new MapsuiVectorSource(map);
        Assert.Null(await source.GetTileAsync(TileAt(CentreX, CentreY, 14), CancellationToken.None));
    }

    /// <summary>
    /// Whether rendering wider than the tile and cropping back buys anything.
    ///
    /// It was put in to stop a label or a symbol whose anchor is in the next tile being cut off
    /// at the seam. Measured, it does not: Mapsui draws whatever reaches the viewport wherever
    /// its anchor is, so a label anchored ten pixels outside paints the same 442 pixels either
    /// way and a symbol the same 3,382 against 3,381 — one pixel of antialiasing at the clip.
    /// So the default is none, and this is here to notice if that ever stops being true.
    /// </summary>
    [Fact]
    public async Task Rendering_wider_than_the_tile_and_cropping_back_changes_nothing()
    {
        const int level = 15;
        var tile = TileAt(CentreX, CentreY, level);
        var metresPerPixel = Schema.Resolutions[level].UnitsPerPixel;
        var justOutside = tile.Extent.MinX - metresPerPixel * 10;

        var label = new PointFeature(justOutside, tile.Extent.CenterY);
        label.Styles.Add(new LabelStyle
        {
            Text = "WESTGATE",
            ForeColor = Color.White,
            BackColor = new Brush(Color.Black),
        });
        var symbol = new PointFeature(justOutside, tile.Extent.MinY + (tile.Extent.MaxY - tile.Extent.MinY) * 0.25);
        symbol.Styles.Add(new SymbolStyle { SymbolScale = 3, Fill = new Brush(Color.Red) });

        var map = new Map();
        map.Layers.Add(new MemoryLayer("edge") { Features = [label, symbol] });

        using var wide = new MapsuiVectorSource(map, gutterPixels: 32);
        using var exact = new MapsuiVectorSource(map, gutterPixels: 0);

        var a = await wide.GetTileAsync(tile, CancellationToken.None);
        var b = await exact.GetTileAsync(tile, CancellationToken.None);
        Assert.NotNull(a);
        Assert.NotNull(b);

        using var ba = SKBitmap.Decode(a);
        using var bb = SKBitmap.Decode(b);
        var drawnWide = ba.Pixels.Count(p => p.Alpha > 8);
        var drawnExact = bb.Pixels.Count(p => p.Alpha > 8);
        Assert.InRange(drawnExact, drawnWide - 4, drawnWide + 4);
        Assert.True(drawnExact > 1000, $"only {drawnExact} pixels were drawn on, so this proves nothing");
    }
}
