using System.Numerics;
using BruTile;
using TileRidge.Camera;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// That a click picks the building the pixel shows, rather than the footprint the ground under
/// the pointer happens to fall in.
///
/// <para>The two agree only in plan view. At any tilt, a tower's wall covers pixels whose ground
/// point is somewhere behind the tower - which is why the keystone test here asserts that the
/// ground point is <em>outside</em> the footprint before asking what was picked. A test that did
/// not would pass just as happily against a footprint lookup.</para>
/// </summary>
public class BuildingPickTests
{
    /// <summary>A tile at Oshawa's latitude, where the Mercator stretch is 1.39 and not 1.</summary>
    private static Extent OshawaTile() => new(-8_790_000, 5_440_000, -8_787_556, 5_442_444);

    private const double OshawaUnitsPerMetre = 1.3878;   // MercatorElevation.UnitsPerMetre at that y

    /// <summary>
    /// One square building, given in tile-local map units as the mesh builder is given them.
    /// </summary>
    private static BuildingPickTile Tile(
        Extent extent, double unitsPerMetre,
        double localX, double localY, double sideMetres,
        float heightMetres, float groundMetres = 0, float minHeightMetres = 0)
    {
        var half = sideMetres * 0.5 * unitsPerMetre;
        var builder = new BuildingPickBuilder();
        builder.Add(
        [
            new Vector2((float)(localX - half), (float)(localY - half)),
            new Vector2((float)(localX + half), (float)(localY - half)),
            new Vector2((float)(localX + half), (float)(localY + half)),
            new Vector2((float)(localX - half), (float)(localY + half)),
        ], heightMetres, minHeightMetres, groundMetres);
        var tile = builder.Finish(extent, unitsPerMetre);
        Assert.NotNull(tile);
        return tile!;
    }

    private static MapCamera Camera(Extent extent, double localX, double localY,
                                    double resolution, double pitch, double bearing = 0)
        => new()
        {
            Width = 1200,
            Height = 800,
            CenterX = extent.MinX + localX,
            CenterY = extent.MinY + localY,
            Resolution = resolution,
            Pitch = pitch,
            Bearing = bearing,
        };

    /// <summary>The whole of a building ray: as far as the ground, treated as flat at zero.</summary>
    private static double ToGround(CameraGeometry.Ray ray)
    {
        if (ray.Direction.Z > -1e-9) return 0;
        return -ray.Origin.Z / ray.Direction.Z;
    }

    [Fact]
    public void Looking_straight_down_at_a_building_picks_its_roof()
    {
        var extent = OshawaTile();
        var tile = Tile(extent, OshawaUnitsPerMetre, 1200, 1200, sideMetres: 40, heightMetres: 30);
        var cam = Camera(extent, 1200, 1200, resolution: 0.5, pitch: 0);

        var ray = cam.ScreenToRay(600, 400);
        var hit = BuildingPicker.At([tile], ray, ToGround(ray), groundUnitsPerMetre: OshawaUnitsPerMetre);

        Assert.NotNull(hit);
        Assert.True(hit!.Value.OnRoof, "straight down onto a flat top is a roof hit");
        Assert.Equal(30.0, hit.Value.RoofMetres, 1);
        Assert.Equal(0.0, hit.Value.GroundMetres, 3);
        // 40 m square, at a latitude where a map unit is not a metre.
        Assert.Equal(1600.0, hit.Value.FloorplateMetres, 0);
    }

    /// <summary>
    /// The keystone. A tilted camera looking at the side of a tower: the pixel shows the wall, and
    /// the ground beneath that pixel is well past the far side of the building.
    /// </summary>
    [Fact]
    public void A_click_on_a_wall_picks_the_tower_whose_ground_point_is_behind_it()
    {
        var extent = OshawaTile();
        const double side = 40, height = 120;
        var tile = Tile(extent, OshawaUnitsPerMetre, 1200, 1200, side, heightMetres: (float)height);

        // Standing south of the tower, tilted well over, looking north at its face.
        var cam = Camera(extent, 1200, 1200, resolution: 0.25, pitch: 65, bearing: 0);

        // Walk up the middle column of the window until a pixel's ground point is outside the
        // footprint while the pixel still shows the tower. That is the whole class of pixel a
        // footprint lookup gets wrong, and there is no point asserting anything until one is found.
        var half = side * 0.5 * OshawaUnitsPerMetre;
        double minX = extent.MinX + 1200 - half, maxX = extent.MinX + 1200 + half;
        double minY = extent.MinY + 1200 - half, maxY = extent.MinY + 1200 + half;
        bool Outside(double x, double y) => x < minX || x > maxX || y < minY || y > maxY;

        MapBuildingHit? wallHit = null;
        var groundWasOutside = false;
        for (var screenY = 400.0; screenY > 40; screenY -= 2)
        {
            var ray = cam.ScreenToRay(600, screenY);
            var t = ToGround(ray);
            if (t <= 0) continue;
            var gx = ray.Origin.X + ray.Direction.X * t;
            var gy = ray.Origin.Y + ray.Direction.Y * t;
            var hit = BuildingPicker.At([tile], ray, t, groundUnitsPerMetre: OshawaUnitsPerMetre);
            if (hit is null || hit.Value.OnRoof) continue;
            if (!Outside(gx, gy)) continue;
            wallHit = hit;
            groundWasOutside = true;
            break;
        }

        Assert.True(groundWasOutside,
            "no pixel was found showing a wall whose ground point is off the footprint - the test proves nothing");
        Assert.NotNull(wallHit);
        Assert.False(wallHit!.Value.OnRoof);
        Assert.Equal(height, wallHit.Value.RoofMetres, 1);
        // The point the ray met is on the building's own outline, not behind it.
        Assert.False(Outside(wallHit.Value.Point.X, wallHit.Value.Point.Y),
            "the hit point should be on the tower, not where the ground pick landed");
    }

    [Fact]
    public void Ground_in_front_of_a_building_hides_it()
    {
        var extent = OshawaTile();
        var tile = Tile(extent, OshawaUnitsPerMetre, 1200, 1200, sideMetres: 40, heightMetres: 30);
        var cam = Camera(extent, 1200, 1200, resolution: 0.5, pitch: 0);
        var ray = cam.ScreenToRay(600, 400);
        var full = ToGround(ray);

        Assert.NotNull(BuildingPicker.At([tile], ray, full, groundUnitsPerMetre: OshawaUnitsPerMetre));
        // A hillside struck a tenth of the way along stops the ray before the roof.
        Assert.Null(BuildingPicker.At([tile], ray, full * 0.1, groundUnitsPerMetre: OshawaUnitsPerMetre));
    }

    /// <summary>
    /// The exaggeration slider moves after a tile is baked, so the prism has to be lifted at pick
    /// time, exactly as the shader lifts the mesh's ground channel.
    /// </summary>
    [Fact]
    public void Stretching_the_terrain_lifts_the_prism_without_changing_what_it_reports_in_metres()
    {
        var extent = OshawaTile();
        var tile = Tile(extent, OshawaUnitsPerMetre, 1200, 1200, sideMetres: 60,
                        heightMetres: 30, groundMetres: 100);
        var cam = Camera(extent, 1200, 1200, resolution: 0.5, pitch: 0);
        var ray = cam.ScreenToRay(600, 400);

        var flat = BuildingPicker.At([tile], ray, 1e9, groundUnitsPerMetre: OshawaUnitsPerMetre);
        var stretched = BuildingPicker.At([tile], ray, 1e9, groundUnitsPerMetre: OshawaUnitsPerMetre * 2);

        Assert.NotNull(flat);
        Assert.NotNull(stretched);
        // Metres are metres whatever the slider says.
        Assert.Equal(130.0, flat!.Value.RoofMetres, 1);
        Assert.Equal(130.0, stretched!.Value.RoofMetres, 1);

        // Render units are not: only the ground term stretches, so the roof rises by one more
        // hundred metres' worth of map units and not by the building's own thirty.
        var expected = 100 * OshawaUnitsPerMetre;
        Assert.Equal(expected, stretched.Value.HeightUnits - flat.Value.HeightUnits, 1.0);
    }

    /// <summary>
    /// A part that starts in the air has nothing under it, and a ray that passes beneath it must
    /// find nothing.
    ///
    /// <para>The ray is built here rather than taken from a camera, because what this has to do is
    /// pass horizontally under the overhang - which no camera in these tests is low enough to do,
    /// and the camera path is covered by every other test in this file. Reading the heights back
    /// off the hit is not enough on its own: they are reported straight from the prism, so a test
    /// that only read them passed with the underside set to the ground.</para>
    /// </summary>
    [Fact]
    public void Nothing_is_picked_under_a_part_that_starts_in_the_air()
    {
        var extent = OshawaTile();
        // An upper storey hanging between 20 m and 40 m, with open air beneath it.
        var tile = Tile(extent, OshawaUnitsPerMetre, 1200, 1200, sideMetres: 40,
                        heightMetres: 40, minHeightMetres: 20);

        var at = 10 * OshawaUnitsPerMetre;                 // ten metres up: under the overhang
        var under = new CameraGeometry.Ray(
            (extent.MinX + 600, extent.MinY + 1200, at), (1, 0, 0));
        Assert.Null(BuildingPicker.At([tile], under, 1e9, groundUnitsPerMetre: OshawaUnitsPerMetre));

        // Thirty metres up, through the middle of it, is a wall hit on the near face.
        var through = new CameraGeometry.Ray(
            (extent.MinX + 600, extent.MinY + 1200, 30 * OshawaUnitsPerMetre), (1, 0, 0));
        var hit = BuildingPicker.At([tile], through, 1e9, groundUnitsPerMetre: OshawaUnitsPerMetre);
        Assert.NotNull(hit);
        Assert.False(hit!.Value.OnRoof);
        Assert.Equal(40.0, hit.Value.RoofMetres, 1);
        Assert.Equal(20.0, hit.Value.BaseMetres, 1);
    }

    [Fact]
    public void A_ray_that_misses_every_building_picks_nothing()
    {
        var extent = OshawaTile();
        var tile = Tile(extent, OshawaUnitsPerMetre, 300, 300, sideMetres: 40, heightMetres: 30);
        // Looking down a long way from it.
        var cam = Camera(extent, 2000, 2000, resolution: 0.5, pitch: 0);
        var ray = cam.ScreenToRay(600, 400);

        Assert.Null(BuildingPicker.At([tile], ray, ToGround(ray), groundUnitsPerMetre: OshawaUnitsPerMetre));
        Assert.Null(BuildingPicker.At([], ray, ToGround(ray), groundUnitsPerMetre: OshawaUnitsPerMetre));
    }

    /// <summary>
    /// The one thing the NVR case asks of this: that a pick can be turned straight into a camera
    /// standing on that roof. The README prints this sequence, so it is worth a test rather than
    /// a claim - a pose's height is above the ground beneath it, and the hit reports the roof
    /// above sea level, so the two only compose through GroundMetres.
    /// </summary>
    [Fact]
    public void A_pick_places_a_camera_on_that_roof()
    {
        var extent = OshawaTile();
        // A sixty-metre building on ground a hundred metres up.
        var tile = Tile(extent, OshawaUnitsPerMetre, 1200, 1200, sideMetres: 50,
                        heightMetres: 60, groundMetres: 100);
        var cam = Camera(extent, 1200, 1200, resolution: 0.5, pitch: 0);
        var ray = cam.ScreenToRay(600, 400);
        var hit = BuildingPicker.At([tile], ray, 1e9, groundUnitsPerMetre: OshawaUnitsPerMetre);
        Assert.NotNull(hit);

        const double mast = 3;
        var pose = new MapCameraPose(hit!.Value.Centre.X, hit.Value.Centre.Y,
            HeightMetres: hit.Value.RoofMetres - hit.Value.GroundMetres + mast,
            BearingDegrees: 180, TiltDegrees: 25, RangeMetres: 200);
        Assert.Equal(63.0, pose.HeightMetres, 1);

        var view = new MapCamera { Width = 1200, Height = 800 };
        CameraSimulation.Apply(view, pose, hit.Value.GroundMetres);

        // Where Apply put the eye: 63 m over a ground reference 100 m up, so 163 m above sea
        // level, in map units at this latitude.
        var eyeUnits = view.GroundHeight + view.Distance * Math.Cos(view.Pitch * Math.PI / 180);
        Assert.Equal(163.0 * OshawaUnitsPerMetre, eyeUnits, 163.0 * OshawaUnitsPerMetre * 0.02);
    }
}
