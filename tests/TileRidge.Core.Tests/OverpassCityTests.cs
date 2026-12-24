using System.Text.Json;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Reading OpenStreetMap tags, and turning an Overpass answer into a district.
///
/// The fixture is written here rather than recorded from the live service, on purpose: the thing
/// under test is which tags mean what, so a document that carries every case on purpose tests it
/// far better than whichever tags happened to be on one real block -- and nothing of anyone
/// else's has to be redistributed to run the suite.
/// </summary>
public class OverpassCityTests
{
    private static Func<string, string?> Tags(params (string Key, string Value)[] pairs)
    {
        var map = pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        return key => map.TryGetValue(key, out var v) ? v : null;
    }

    // ---- what a building is, from its tags -------------------------------------------------

    [Theory]
    [InlineData("house", BuildingStyle.Residential)]
    [InlineData("apartments", BuildingStyle.Residential)]
    [InlineData("semidetached_house", BuildingStyle.Residential)]
    [InlineData("commercial", BuildingStyle.Commercial)]
    [InlineData("office", BuildingStyle.Commercial)]
    [InlineData("retail", BuildingStyle.Retail)]
    [InlineData("supermarket", BuildingStyle.Retail)]
    [InlineData("hotel", BuildingStyle.Retail)]
    [InlineData("warehouse", BuildingStyle.Industrial)]
    [InlineData("factory", BuildingStyle.Industrial)]
    [InlineData("school", BuildingStyle.Civic)]
    [InlineData("church", BuildingStyle.Civic)]
    [InlineData("hospital", BuildingStyle.Civic)]
    public void The_building_tag_says_what_a_building_is(string value, BuildingStyle expected)
        => Assert.Equal(expected, OsmBuildingTags.StyleOf(Tags(("building", value))));

    [Theory]
    [InlineData("yes")]
    [InlineData("roof")]
    [InlineData("garage")]
    [InlineData("shed")]
    public void A_building_tag_that_says_nothing_leaves_the_style_unknown(string value)
        => Assert.Equal(BuildingStyle.Unknown, OsmBuildingTags.StyleOf(Tags(("building", value))));

    [Fact]
    public void A_tenant_classifies_a_building_the_building_tag_did_not()
    {
        // `building=yes` is the commonest value in OpenStreetMap by a wide margin, so what is on
        // the footprint is most of what there is to go on.
        Assert.Equal(BuildingStyle.Retail,
            OsmBuildingTags.StyleOf(Tags(("building", "yes"), ("shop", "bakery"))));
        Assert.Equal(BuildingStyle.Commercial,
            OsmBuildingTags.StyleOf(Tags(("building", "yes"), ("office", "lawyer"))));
        Assert.Equal(BuildingStyle.Retail,
            OsmBuildingTags.StyleOf(Tags(("building", "yes"), ("amenity", "restaurant"))));
        Assert.Equal(BuildingStyle.Civic,
            OsmBuildingTags.StyleOf(Tags(("building", "yes"), ("amenity", "school"))));
        Assert.Equal(BuildingStyle.Retail,
            OsmBuildingTags.StyleOf(Tags(("building", "yes"), ("tourism", "hotel"))));
    }

    [Fact]
    public void The_building_tag_beats_a_tenant_when_both_say_something()
    {
        // A shop in the ground floor of a block of flats does not make it a retail block.
        Assert.Equal(BuildingStyle.Residential,
            OsmBuildingTags.StyleOf(Tags(("building", "apartments"), ("shop", "bakery"))));
    }

    // ---- roofs and heights -----------------------------------------------------------------

    [Fact]
    public void A_roof_shape_tag_is_read_as_pitched_flat_or_nothing_said()
    {
        Assert.True(OsmBuildingTags.PitchedRoof(Tags(("roof:shape", "gabled"))));
        Assert.True(OsmBuildingTags.PitchedRoof(Tags(("roof:shape", "hipped"))));
        Assert.False(OsmBuildingTags.PitchedRoof(Tags(("roof:shape", "flat"))));
        // No tag at all means the shape rule decides, which is not the same as "flat".
        Assert.Null(OsmBuildingTags.PitchedRoof(Tags(("building", "house"))));
        Assert.Null(OsmBuildingTags.PitchedRoof(Tags(("roof:shape", "skillion"))));
    }

    [Theory]
    [InlineData("12", 12.0)]
    [InlineData("12 m", 12.0)]
    [InlineData("12.5m", 12.5)]
    [InlineData("30'", 9.144)]
    [InlineData("40 ft", 12.192)]
    public void Height_tags_come_back_in_metres(string raw, double expected)
    {
        Assert.True(OsmBuildingTags.TryMetres(raw, out var metres));
        Assert.Equal(expected, metres, 3);
    }

    [Fact]
    public void Storeys_stand_in_for_a_missing_height_and_a_default_for_neither()
    {
        var levels = OsmBuildingTags.HeightOf(Tags(("building:levels", "5")), out var explicitLevels);
        Assert.Equal(16.0, levels, 1);
        Assert.True(explicitLevels);

        var neither = OsmBuildingTags.HeightOf(Tags(("building", "yes")), out var explicitNone);
        Assert.Equal(8.0, neither, 1);
        Assert.False(explicitNone);

        // An explicit height wins over storeys that disagree with it.
        var both = OsmBuildingTags.HeightOf(Tags(("height", "31"), ("building:levels", "5")), out _);
        Assert.Equal(31.0, both, 1);
    }

    [Fact]
    public void Ways_a_car_would_not_use_are_not_streets()
    {
        Assert.True(OsmBuildingTags.IsDrivableHighway("residential"));
        Assert.True(OsmBuildingTags.IsDrivableHighway("primary"));
        Assert.False(OsmBuildingTags.IsDrivableHighway("footway"));
        Assert.False(OsmBuildingTags.IsDrivableHighway("steps"));
        Assert.False(OsmBuildingTags.IsDrivableHighway(null));
    }

    // ---- the query and the box ---------------------------------------------------------------

    [Fact]
    public void The_query_asks_for_buildings_and_roads_with_geometry()
    {
        var q = OverpassCity.QueryFor(52.36, 4.88, 52.37, 4.90);
        Assert.Contains("way[building](52.36,4.88,52.37,4.9)", q, StringComparison.Ordinal);
        Assert.Contains("way[highway](52.36,4.88,52.37,4.9)", q, StringComparison.Ordinal);
        Assert.Contains("out geom", q, StringComparison.Ordinal);
        // Invariant culture, or a machine set to a comma decimal separator sends a query that
        // asks for a box with twice as many numbers in it as it should have.
        Assert.DoesNotContain("52,36", q, StringComparison.Ordinal);
    }

    [Fact]
    public void A_view_reaching_the_horizon_is_clamped_to_a_district()
    {
        // A tilted view over Amsterdam, two degrees of latitude deep.
        var (south, west, north, east) = OverpassCity.Clamp(51.4, 3.9, 53.4, 5.9);
        Assert.Equal(OverpassCity.MaxSpanDegrees, north - south, 6);
        // Centred where the view was, not moved.
        Assert.Equal(52.4, (south + north) / 2, 6);
        Assert.Equal(4.9, (west + east) / 2, 6);
        // Longitude spans less ground this far north, so the box is wider in degrees to stay
        // roughly square on the ground.
        Assert.True(east - west > north - south,
            $"east-west {east - west:F4} should exceed north-south {north - south:F4} at 52 degrees");
    }

    [Fact]
    public void A_box_already_small_enough_is_left_alone()
    {
        var (south, west, north, east) = OverpassCity.Clamp(52.360, 4.880, 52.365, 4.885);
        Assert.Equal(52.360, south, 6);
        Assert.Equal(52.365, north, 6);
        Assert.Equal(4.880, west, 6);
        Assert.Equal(4.885, east, 6);
    }

    // ---- the conversion ----------------------------------------------------------------------

    /// <summary>
    /// An Overpass answer in the shape the real service returns: a closed way tagged as a house
    /// with a gabled roof, a flat-roofed warehouse, a block of flats with no roof tag, a drivable
    /// street, a footpath that must not become one, and an untagged way that must be skipped.
    /// </summary>
    private const string Answer = """
    {
      "version": 0.6,
      "elements": [
        {
          "type": "way", "id": 1,
          "tags": { "building": "house", "roof:shape": "gabled", "building:levels": "2" },
          "geometry": [
            { "lat": 52.3600, "lon": 4.8800 }, { "lat": 52.3600, "lon": 4.8802 },
            { "lat": 52.3602, "lon": 4.8802 }, { "lat": 52.3602, "lon": 4.8800 },
            { "lat": 52.3600, "lon": 4.8800 }
          ]
        },
        {
          "type": "way", "id": 2,
          "tags": { "building": "warehouse", "roof:shape": "flat", "height": "14" },
          "geometry": [
            { "lat": 52.3610, "lon": 4.8810 }, { "lat": 52.3610, "lon": 4.8820 },
            { "lat": 52.3616, "lon": 4.8820 }, { "lat": 52.3616, "lon": 4.8810 },
            { "lat": 52.3610, "lon": 4.8810 }
          ]
        },
        {
          "type": "way", "id": 3,
          "tags": { "building": "apartments" },
          "geometry": [
            { "lat": 52.3620, "lon": 4.8830 }, { "lat": 52.3620, "lon": 4.8834 },
            { "lat": 52.3623, "lon": 4.8834 }, { "lat": 52.3623, "lon": 4.8830 },
            { "lat": 52.3620, "lon": 4.8830 }
          ]
        },
        {
          "type": "way", "id": 4,
          "tags": { "highway": "residential", "name": "Someplace Straat" },
          "geometry": [ { "lat": 52.3600, "lon": 4.8790 }, { "lat": 52.3630, "lon": 4.8790 } ]
        },
        {
          "type": "way", "id": 5,
          "tags": { "highway": "footway" },
          "geometry": [ { "lat": 52.3600, "lon": 4.8795 }, { "lat": 52.3630, "lon": 4.8795 } ]
        },
        {
          "type": "way", "id": 6,
          "geometry": [ { "lat": 52.3600, "lon": 4.8799 }, { "lat": 52.3630, "lon": 4.8799 } ]
        }
      ]
    }
    """;

    [Fact]
    public void The_conversion_keeps_the_buildings_the_streets_and_what_the_tags_said()
    {
        var result = OverpassCity.Convert(Answer, "Test", 52.359, 4.878, 52.364, 4.884);

        Assert.Equal(3, result.Buildings);
        Assert.Equal(1, result.Streets);            // the footpath and the untagged way are out
        Assert.Equal(3, result.Classified);

        using var doc = JsonDocument.Parse(result.Json);
        var buildings = doc.RootElement.GetProperty("buildings");

        // House: residential, pitched, two storeys turned into metres.
        var house = buildings[0];
        Assert.Equal((int)BuildingStyle.Residential, house.GetProperty("s").GetInt32());
        Assert.Equal(1, house.GetProperty("rf").GetInt32());
        Assert.Equal(6.4, house.GetProperty("h").GetDouble(), 1);

        // Warehouse: industrial, explicitly flat, explicit height.
        var warehouse = buildings[1];
        Assert.Equal((int)BuildingStyle.Industrial, warehouse.GetProperty("s").GetInt32());
        Assert.Equal(0, warehouse.GetProperty("rf").GetInt32());
        Assert.Equal(14.0, warehouse.GetProperty("h").GetDouble(), 1);

        // Flats: residential, and nothing said about the roof, so the shape rule decides.
        var flats = buildings[2];
        Assert.Equal((int)BuildingStyle.Residential, flats.GetProperty("s").GetInt32());
        Assert.Equal(-1, flats.GetProperty("rf").GetInt32());
    }

    [Fact]
    public void A_converted_district_loads_with_its_styles()
    {
        var result = OverpassCity.Convert(Answer, "Test", 52.359, 4.878, 52.364, 4.884);
        using var stream = OverpassCity.ToStream(result.Json);
        var scene = CityScene.Load(stream, cars: 0, walkers: 0);

        Assert.Equal(3, scene.BuildingCount);
        Assert.Equal(3, scene.ClassifiedCount);
        Assert.Equal(1, scene.StreetCount);
    }

    /// <summary>
    /// A district holding one building of a given size with given tags, so what the roof rule
    /// does with it can be read off <see cref="CityScene.RoofedCount"/> alone.
    /// </summary>
    private static CityScene OneBuilding(double metresAcross, double heightMetres, string tags,
                                         bool roofsOn = true)
    {
        var result = OverpassCity.Convert(OneBuildingAnswer(metresAcross, heightMetres, tags),
                                         "One", 52.35, 4.87, 52.37, 4.89);
        Assert.Equal(1, result.Buildings);
        using var stream = OverpassCity.ToStream(result.Json);
        var scene = CityScene.Load(stream, cars: 0, walkers: 0);
        // The engine normally hands its own rule over; here the test plays that part.
        scene.Roofs = new RoofRules { Enabled = roofsOn };
        return scene;
    }

    private static string OneBuildingAnswer(double metresAcross, double heightMetres, string tags)
    {
        // Degrees that come to about this many metres at this latitude, so the sizes below mean
        // what they say against the rule's own thresholds, which are in metres.
        const double lat = 52.36;
        var dLat = metresAcross / 110574.0;
        var dLon = metresAcross / (111320.0 * Math.Cos(lat * Math.PI / 180));
        string C(double la, double lo) =>
            $"{{ \"lat\": {la.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}, "
          + $"\"lon\": {lo.ToString("R", System.Globalization.CultureInfo.InvariantCulture)} }}";

        var answer = $$"""
        { "elements": [ {
            "type": "way", "id": 1,
            "tags": { {{tags}}, "height": "{{heightMetres.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}}" },
            "geometry": [ {{C(lat, 4.88)}}, {{C(lat, 4.88 + dLon)}},
                          {{C(lat + dLat, 4.88 + dLon)}}, {{C(lat + dLat, 4.88)}}, {{C(lat, 4.88)}} ]
        } ] }
        """;
        return answer;
    }

    [Fact]
    public void A_district_with_no_rule_handed_to_it_has_no_roofs()
    {
        // CityScene.Load leaves Roofs null, and nothing -- not even a source that said gabled --
        // puts a roof on until the engine hands a rule over.
        var result = OverpassCity.Convert(Answer, "Test", 52.359, 4.878, 52.364, 4.884);
        using var stream = OverpassCity.ToStream(result.Json);
        Assert.Equal(0, CityScene.Load(stream, cars: 0, walkers: 0).RoofedCount);
    }

    [Fact]
    public void Turning_roofs_off_takes_them_off_a_fetched_district_too()
    {
        // The switch wires the engine's rule, which the district borrows. Off, a tagged gabled
        // roof must come off with the rest -- or the switch would reach the streamed world and
        // leave a fetched district standing with roofs on.
        Assert.Equal(0, OneBuilding(17, 7, "\"building\": \"house\", \"roof:shape\": \"gabled\"",
                                    roofsOn: false).RoofedCount);
    }

    // Each of these four is one building, because a count over a mixed district cannot tell the
    // tags from the shape rule: with the fixture above the answer is two roofs whether the tags
    // are read or ignored. One at a time, each case fails on its own if the tag is dropped.

    [Fact]
    public void A_small_house_gets_a_pitched_roof()
    {
        // 17 m across, 300 square metres, 7 m tall: inside every threshold the rule has.
        Assert.Equal(1, OneBuilding(17, 7, "\"building\": \"house\", \"roof:shape\": \"gabled\"").RoofedCount);
    }

    [Fact]
    public void A_roof_the_source_calls_flat_stays_flat_even_where_the_rule_would_pitch_it()
    {
        // The same house. Only the tag differs, and it is the tag that must win.
        Assert.Equal(0, OneBuilding(17, 7, "\"building\": \"house\", \"roof:shape\": \"flat\"").RoofedCount);
    }

    [Fact]
    public void A_hall_the_source_calls_gabled_is_pitched_even_where_the_rule_declines_it()
    {
        // 67 m across is 4,500 square metres, far past the rule's 600: left to the shape alone
        // this is flat, and a tagged gabled roof is exactly the case the rule cannot reach.
        Assert.Equal(1, OneBuilding(67, 14, "\"building\": \"yes\", \"roof:shape\": \"gabled\"").RoofedCount);
    }

    [Fact]
    public void A_hall_with_no_roof_tag_is_left_flat_by_the_rule()
    {
        Assert.Equal(0, OneBuilding(67, 14, "\"building\": \"warehouse\"").RoofedCount);
    }

    [Fact]
    public void A_district_baked_before_the_tags_existed_still_loads()
    {
        // The old schema: a height and a ring, and neither `s` nor `rf`. This must read exactly
        // as it always did -- no style, and the roof left to the shape rule -- or every district
        // that shipped before today would change under the samples' feet.
        const string old = """
        {
          "name": "Old",
          "bbox": [52.359, 4.878, 52.364, 4.884],
          "buildings": [
            { "h": 12.0, "r": [[4.8800,52.3600],[4.8802,52.3600],[4.8802,52.3602],[4.8800,52.3602],[4.8800,52.3600]] }
          ],
          "streets": [ { "r": [[4.8790,52.3600],[4.8790,52.3630]] } ]
        }
        """;
        using var stream = OverpassCity.ToStream(old);
        var scene = CityScene.Load(stream, cars: 0, walkers: 0);

        Assert.Equal(1, scene.BuildingCount);
        Assert.Equal(0, scene.ClassifiedCount);
        Assert.Equal(1, scene.StreetCount);
    }

    // ---- the engine hands its own rule over -------------------------------------------------

    [Fact]
    public void The_engine_hands_a_district_the_same_roof_rule_the_streamed_world_uses()
    {
        using var engine = new TileRidgeEngine();
        engine.Roofs.Enabled = true;

        var result = OverpassCity.Convert(
            OneBuildingAnswer(17, 7, "\"building\": \"house\", \"roof:shape\": \"gabled\""),
            "One", 52.35, 4.87, 52.37, 4.89);
        using var stream = OverpassCity.ToStream(result.Json);
        var scene = CityScene.Load(stream, cars: 0, walkers: 0);

        // Nothing has been handed over yet, so nothing is roofed.
        Assert.Null(scene.Roofs);
        Assert.Equal(0, scene.RoofedCount);

        engine.Scene = scene;
        Assert.Same(engine.Roofs, scene.Roofs);
        Assert.Equal(1, scene.RoofedCount);
    }

    [Fact]
    public void Turning_the_engines_roofs_off_rebuilds_a_district_already_set()
    {
        // The switch is wired to the engine, and a district is built once and kept, so without
        // the rebuild hook the streamed world would lose its roofs and the district would not.
        using var engine = new TileRidgeEngine();
        engine.Roofs.Enabled = true;

        var result = OverpassCity.Convert(
            OneBuildingAnswer(17, 7, "\"building\": \"house\", \"roof:shape\": \"gabled\""),
            "One", 52.35, 4.87, 52.37, 4.89);
        using var stream = OverpassCity.ToStream(result.Json);
        var scene = CityScene.Load(stream, cars: 0, walkers: 0);
        engine.Scene = scene;
        Assert.Equal(1, scene.RoofedCount);

        engine.Roofs.Enabled = false;
        Assert.Equal(0, scene.RoofedCount);

        engine.Roofs.Enabled = true;
        Assert.Equal(1, scene.RoofedCount);
    }

    [Fact]
    public void An_answer_with_nothing_in_it_converts_to_nothing_rather_than_throwing()
    {
        var empty = OverpassCity.Convert("""{ "version": 0.6, "elements": [] }""",
                                        "Nowhere", 0, 0, 0.01, 0.01);
        Assert.Equal(0, empty.Buildings);
        Assert.Equal(0, empty.Streets);
        // Still valid JSON a scene can be loaded from, so a caller has one path and not two.
        using var stream = OverpassCity.ToStream(empty.Json);
        var scene = CityScene.Load(stream, cars: 0, walkers: 0);
        Assert.Equal(0, scene.BuildingCount);
    }
}
