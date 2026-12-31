namespace TileRidge.Samples;

/// <summary>
/// The words the demos put on screen: group titles, and the tooltip under each one.
///
/// One table rather than four. The panels for Avalonia, WPF and the two web pages have drifted
/// apart before in this project — the WPF basemap switch quietly lost the roads overlay because
/// the two copies were edited separately — and labels drift more easily than behaviour, because
/// nothing fails when they do.
/// </summary>
public static class UiText
{
    public const string ViewTitle = "View";
    public const string ViewTip =
        "Where the camera is and which way it is pointing. Right-drag on the map tilts and turns "
        + "it as well.";

    public const string GoToTitle = "Go to";
    public const string GoToTip =
        "Type a few letters of a town or city anywhere in the world, or pick one of the landmarks.";

    public const string RealWeatherTitle = "Real weather";
    public const string RealWeatherTip =
        "Live weather over the map, from Open-Meteo and RainViewer. The fields are drawn at a "
        + "regional view and above, where a forecast model has something to say.";
    public const string RealWeatherFieldTip =
        "Which reading is painted over the ground. Radar is what is actually falling; the rest "
        + "are the forecast model's.";
    public const string RealWeatherSymbolTip =
        "Marks at each post of the grid the readings were fetched on.";
    public const string RealWeatherOpacityTip = "How strongly the field is painted over the map.";

    public const string PresetTitle = "Presets";
    public const string PresetTip =
        "Sets most of this panel at once. Low is bare terrain for a slow machine, Medium is the "
        + "everyday map, High turns on everything this renderer can draw. Touch any switch "
        + "below and this drops to Custom, which changes nothing by itself. The sun and the "
        + "time of day are left alone: those are what you are looking at, not a quality setting.";

    public const string NightLightsTip =
        "NASA's Black Marble: the earth's artificial light seen from orbit, drawn only where the "
        + "sun has set. Needs the sun to be followed, and reads best on the globe.";

    public const string CapColourTip =
        "What fills the hole at each pole. Web Mercator stops at 85 degrees, so a globe built "
        + "from its tiles is open at both ends; this is the colour that closes it. Pale ice by "
        + "default, which is what is actually there.";

    public const string TerrainTitle = "Terrain & basemap";
    public const string TerrainTip =
        "3-D ground from elevation tiles. Exaggeration stretches the heights; real relief is "
        + "gentler than people expect, so a little helps.";

    public const string BasemapTitle = TerrainTitle;
    public const string BasemapTip =
        "Which imagery or cartography is drawn on the ground, and whether roads and labels go "
        + "over the top of it. S cycles through them.";

    public const string CityTitle = "Buildings & city";
    public const string CityTip =
        "Buildings extruded from footprints, and the cars and people moving between them.";

    public const string LightTitle = "Sun & time";
    public const string LightTip =
        "Where the sun is, and what it does: relief shading, shadows traced on the graphics card, "
        + "and lit windows after dark.";

    public const string DrawTitle = "Draw";
    public const string DrawTip =
        "Draw a path on the map, then save it as GeoJSON or GPX. Files of either kind can be "
        + "loaded back, including features this demo does not itself write.";

    public const string GpuTitle = "GPU settings";
    public const string GpuTip =
        "Optional hardware features. Each one reports whether this machine actually offers it, "
        + "rather than silently doing nothing.";

    public const string AutoGpuTip =
        "Let the renderer choose these to suit the device it is drawing with. Balanced takes what "
        + "the device can do without slowing the map down; quality adds ray-traced shadows where "
        + "it can trace at all. Anything you set afterwards stands.";

    public const string BuildingColoursTip =
        "Colour each building by what it is for — housing, offices, shops, works, schools — read "
        + "off the tenants on it and the land under it. Nearly all of a suburb, about a third of a "
        + "dense centre; the rest keep the colour they had.";

    public const string RoofsTip =
        "Put pitched roofs on the buildings that look like houses: small, low and simply shaped. "
        + "There is no roof shape in the data, so this is a rule about size, and it rebuilds the "
        + "city's tiles when you change it.";

    public const string TreesTip =
        "Plant trees over the woodland, parks and gardens of the same vector tiles the buildings "
        + "come from. There are no individual trees in the data, so these are planted from the "
        + "areas: conifers or broadleaves according to the latitude, palms only in the tropics, "
        + "bushes on scrub. Changing it rebuilds the tiles.";

    public const string TreeDensityTip =
        "How close together, as a multiple of the usual spacing for the land: a wood is planted "
        + "every 13 metres at 1, every 6 or 7 at 2. More trees cost memory rather than frame "
        + "time, and a tile is capped either way.";

    public const string WeatherTitle = "Weather";

    public const string SkyTitle = "Sky";

    public const string SkyTip =
        "Draws the atmosphere behind the map: Rayleigh scattering off air, which makes the sky "
        + "blue and a low sun red, and Mie scattering off dust, which makes the glare around the "
        + "sun. Visible once the view is tilted past about 67 degrees, where the horizon comes "
        + "into the frame. Glass on buildings reflects the same sky.";

    public const string SkyHazeTip =
        "How much dust is in the air. Higher pales the horizon and widens the glare around the "
        + "sun; lower deepens the blue.";

    public const string SkySunDiscTip =
        "How bright the sun's own disc is. The glare around it comes from the scattering itself "
        + "and stays either way.";

    public const string SkyReflectionTip =
        "How far a reflection off glass is the real sky rather than the simpler approximation "
        + "drawn when there is no sky. At 0 a tower at sunset reflects a blue sky.";

    public const string SkyTiltTip =
        "Tilt far enough and part of the view is sky. The horizon enters the frame at about 67 "
        + "degrees and sits a little above the centre at the full 85.";

    public const string WeatherTip =
        "Rain or snow around the camera. Drawn as one quad per particle in a box that follows "
      + "the view, so it looks the same at any zoom.";

    public const string WeatherIntensityTip =
        "How hard it comes down. More particles, not bigger ones.";

    public const string ReadoutTitle = "Information";
    public const string ReadoutTip =
        "What the renderer did with the last frame, and where the pointer is on the ground.";

    public const string AboutTitle = "About";
    public const string AboutTip = "Who the map data belongs to. Required by most of these licences.";

    // ---- individual controls -------------------------------------------------------------

    public const string PerspectiveTip = "Jump between a flat map, a gentle tilt and a steep one.";
    public const string PitchTip = "Tilt, in degrees from straight down. The ceiling keeps the camera above ground.";
    public const string BearingTip = "Which compass direction is up the screen.";
    public const string GlobeTip =
        "Curve the ground onto a sphere once the view is wide enough to need it. Zoom out past a "
        + "couple of thousand metres a pixel and the horizon rolls over; closer in, nothing changes.";
    public const string GlobeFitTip = "Pull the camera back until the whole planet is in frame.";
    public const string SpinTip = "Turn the view continuously, to see the relief from every side.";
    public const string SpinRateTip = "Degrees of turn per second.";
    public const string SearchTip = "Type at least two letters. Accents are ignored, so \"zurich\" finds Zürich.";
    public const string LandmarkTip = "Somewhere chosen for the view rather than for its size.";
    public const string TerrainOnTip = "Off draws the ground as a flat plane at sea level.";
    public const string ExaggerationTip = "Multiplies every elevation. 1 is life-size.";
    public const string ShadingTip = "Light and shade from the slope of the ground. Aerial photographs already contain shadows, so it defaults to nothing over those.";
    public const string OverlayTip = "Roads, boundaries and place names drawn over the basemap.";
    public const string BasemapListTip = "Each one names its source and its licence.";
    public const string CityBakedTip = "A district of Amsterdam baked into a file that ships with the sample.";
    /// <summary>The button that asks OpenStreetMap for the district on screen.</summary>
    /// <summary>The slider that sets how light the whole map is.</summary>
    public const string LightLevelTip =
        "How light the whole map is, from night at the left to full day at the right.\n\n"
        + "Reaches the ground, the buildings, the relief shading and the cast shadows together, "
        + "because they are all the same daylight. At the top the sun is back in charge.";

    /// <summary>The floodlight on the view centre.</summary>
    public const string FloodlightTip =
        "A lamp standing on the view centre, shining in one direction -- a floodlight, a street "
        + "light, or the cone a camera can see.\n\n"
        + "Over and above the sun, which is one direction for the whole world. Turn the light "
        + "level down first: a floodlight at noon is invisible.";

    /// <summary>Which way the floodlight faces.</summary>
    public const string FloodlightAimTip =
        "Which way the floodlight faces, as a compass bearing: 0 north, 90 east.";

    public const string WaterTip =
        "Gives the sea, lakes and rivers a surface that catches the sky and the sun from wherever "
        + "the camera is \u2014 which the basemap's own painting of the water cannot, because it was "
        + "painted before anyone knew where the camera would be. How much of it you see depends on "
        + "the angle: looked straight down into it all but disappears and the imagery shows through, "
        + "seen across it becomes a mirror. From the same vector tiles the buildings come from.";

    public const string WaterPoolsTip =
        "Draws swimming pools as well. They are the most numerous water feature in a city tile by a "
        + "wide margin \u2014 43 of the 56 bodies in a Miami Beach tile \u2014 and each is a few metres "
        + "across, so at any view where a pool is more than a pixel the camera is on the roof next door.";

    public const string RoadsTip =
        "Draws the carriageways, pavements and lane markings as real geometry on the ground — not the "
        + "raster road overlay in Terrain & basemap, which paints them into the basemap. From the "
        + "same vector tiles the buildings come from. A basemap draws roads already; this is for "
        + "the range at which it cannot, where one of its texels is several screen pixels across.";

    public const string RoadMarkingsTip =
        "Centre lines on two-way roads, lane dividers on one-way ones, and edge lines on the fast "
        + "classes. Paint stops short of a junction.";

    public const string PavementsTip =
        "A pavement on each side of the classes that usually have one. Not on a motorway, a trunk "
        + "road or a service lane, which do not.";

    public const string StopLinesTip =
        "A bar painted across each approach to a junction. A junction is a node two different "
        + "roads share, so a way that merely changes its name mid-block is painted through.";

    public const string FetchCityTip =
        "Asks OpenStreetMap, through Overpass, for the buildings and streets in this view, and "
        + "replaces the baked district with them.\n\n"
        + "Worth the wait because of what the tags carry: the streamed world buildings have a "
        + "height and a colour and no building type at all, so what a building is for has to be "
        + "guessed there from whatever polygon lies over it. OpenStreetMap says outright, and "
        + "gives the roof shape with it.\n\n"
        + "Overpass is a free shared service and takes about a minute. The box is clamped to "
        + "about 2 km around the view centre, because a tilted view reaches the horizon.";

    public const string WorldBuildingsTip = "Footprints streamed as vector tiles, so a city exists wherever the source has data.";
    public const string TrafficTip = "Cars and people on the roads that arrive with those same tiles. Needs the streamed buildings.";
    public const string MarkersTip = "Pins that stand on the ground and can be clicked.";

    public const string VectorLayersTip =
        "Mapsui's own vector layers \u2014 geometry, labels and symbols, styled by Mapsui's "
        + "renderers and drawn into tiles. They drape on the terrain like the basemap does.";
    public const string SunTip = "Move the sun the way the real one moves, for this date and place.";
    public const string SunSpeedTip = "How much faster than real time the clock runs.";
    public const string ShadowTip = "Shadows traced against the terrain and the buildings on the graphics card. Vulkan only.";
    public const string FacadeTip = "Windows, mullions and floor bands on the walls, lit after dark.";

    public const string ReflectionTip =
        "Glass reflects the sky and the sun, more of it the further round the wall you look. "
        + "On Vulkan a pane pointed at another tower reflects the tower instead.";
    public const string DrawModeTip = "While this is on, clicking the map adds a point to the path instead of panning it.";
    public const string SaveTip = "Write the drawn path to a file. The extension chooses the format.";

    public const string RecordTip =
        "Add the view you are looking at to the path as a leg of a tour: where the camera is, "
      + "which way it faces, how far it is tilted and how much ground a pixel covers. Save the "
      + "path and the video renderer will fly it. Composing a flight by typing coordinates is "
      + "the slow way round.";
    public const string LoadTip = "Read a GeoJSON or GPX file and draw everything in it.";
    public const string ClearTip = "Remove everything drawn on the map.";
    public const string HideTip = "Hide this panel to see the whole map. The small tab at the corner brings it back.";
    public const string DetachTip = "Take the map out of the window and put it back, which is what a tab switch does.";
}
