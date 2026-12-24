# Third-party notices

TileRidge's own source is under the MIT licence in [LICENSE](LICENSE). That licence does **not** cover
everything in this repository: the baked map data below carries its own terms, and the tile
services the samples use are not licensed by this project at all.

## Dependencies

All are permissively licensed and compatible with MIT. BruTile is Apache-2.0, which adds an
express patent grant and a requirement to preserve its notices; the rest are MIT.

| Package | Licence |
|---|---|
| [Mapsui](https://github.com/Mapsui/Mapsui), incl. Mapsui.Tiling and Mapsui.Rendering.Skia | MIT |
| [BruTile](https://github.com/BruTile/BruTile) | Apache-2.0 |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | MIT |
| [Silk.NET](https://github.com/dotnet/Silk.NET) | MIT |
| [Avalonia](https://github.com/AvaloniaUI/Avalonia) (incl. Avalonia.Browser) | MIT |
| [OpenTK.GLWpfControl](https://github.com/opentk/GLWpfControl) | MIT |

## Map data in this repository

`samples/Shared/cities/*.json` holds building footprints, heights and street centrelines baked
from OpenStreetMap by `tools/TileRidge.BakeCity`.

> © OpenStreetMap contributors, available under the
> [Open Database Licence](https://opendatacommons.org/licenses/odbl/) (ODbL).

**The MIT licence does not apply to those files.** They are a derivative database, and ODbL's
share-alike terms travel with them.

The reading this repository works from — not legal advice, and the
[licence text](https://opendatacommons.org/licenses/odbl/1-0/) governs — is that publishing a
modified version of that data, or a database derived from it, means releasing it under ODbL with
attribution, while using the data to *render* a map produces a "Produced Work", which need only
carry the attribution above.

## Other data and images committed here

Besides the baked city data above, these files are redistributed in this repository and are **not**
covered by the MIT licence:

| File | Source | Licence |
|---|---|---|
| `samples/Shared/places/places.bin.gz` | [GeoNames](https://www.geonames.org/) `cities15000`, baked by `tools/TileRidge.BakePlaces` | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) |
| `tests/TileRidge.Core.Tests/assets/openfreemap-whitehorse-14-2045-4691.pbf` | an unmodified vector tile from [OpenFreeMap](https://openfreemap.org/) | ODbL, as OpenStreetMap data |
| `tests/TileRidge.Core.Tests/assets/openfreemap-rainier-14-2652-5774.pbf` | an unmodified vector tile from [OpenFreeMap](https://openfreemap.org/) | ODbL, as OpenStreetMap data |
| `tests/TileRidge.Core.Tests/assets/usgs-nodata.jpg` | the blank "no data" tile USGS returns outside coverage | work of the US federal government; public domain |

The GeoNames credit is written into `places.bin.gz` itself and read back by `PlaceIndex`, so it
travels with the file rather than depending on anyone remembering it.

The screenshots under `docs/` are frames this renderer produced, so the rendering is this
project's, but the imagery drawn in them is the tile providers':

| Image | Imagery shown |
|---|---|
| `docs/perspectives.png`, `docs/terrain.png`, `docs/city-shadows.png`, `docs/render-vulkan.png`, `docs/vector-layers.png`, `docs/building-styles.png`, `docs/roofs.png`, `docs/city-night.png`, `docs/glass.png`, `docs/glass-towers.png` | OpenStreetMap — (c) OpenStreetMap contributors |
| `docs/city.png`, `docs/robson-orbit.png`, `docs/camera-light.png`, `docs/sky.png` | Esri World Imagery — *Source: Esri, Vantor, Earthstar Geographics, and the GIS User Community* |

## Tree models, which are not here

`TreeModelSet.FromFiles` draws a wood from a folder of model files, and the samples and
`TileRidge.Render` take `--tree-models <dir>`. **No such models are committed to this repository
and none ship in any package.** Without a folder, trees are drawn from the five shapes generated
in `Models.cs`, which are TileRidge's own and under its MIT licence.

A pack you point that at carries its own terms, and honouring them is yours to do. Most free
low-poly model packs are CC BY, which wants the author credited wherever the work is shown;
`TreeModelSet.Attribution` is where such a line belongs, and `TileRidge.Render --credits` writes
the attribution across the bottom of every frame. Licences that forbid commercial use, or that
require derivative works to be shared alike, travel into whatever you build — which is the reason
nothing is bundled here rather than an oversight.

## Tile services the samples use

These are fetched at runtime and are **not** redistributed here. This project grants you no rights
to them; each is the provider's to license, and the terms are theirs to change.

- **OpenStreetMap** tiles — © OpenStreetMap contributors. Subject to the
  [tile usage policy](https://operations.osmfoundation.org/policies/tiles/). The public servers are
  volunteer-funded and are for development, not for production traffic.
- **Esri World Imagery** — *Source: Esri, Vantor, Earthstar Geographics, and the GIS User
  Community* (`Basemaps.EsriWorldImageryAttribution`).
- **Esri World Transportation** — *Esri, HERE, Garmin, (c) OpenStreetMap contributors*
  (`Basemaps.EsriWorldTransportationAttribution`).
- **Esri World Topographic** — *Esri, and the GIS User Community.*

  All three are subject to Esri's
  [terms of use](https://doc.arcgis.com/en/arcgis-online/reference/terms-of-use.htm), which are the
  authority. The reading this repository works from, taken from Esri's published summary rather
  than from the binding Master Agreement, is that they permit only temporary caching while
  connected and bar harvesting basemap tiles outside Esri's own content packages — which is why
  the samples do not write Esri tiles to the disk cache. Satisfy yourself before relying on it;
  there are also claims that non-Esri clients need an ArcGIS subscription, which this project has
  not verified.
- **Sentinel-2 cloudless 2016** (EOX) — attribution is a licence condition, and the wording is
  prescribed, so reproduce it exactly:

  > EOxCloudless https://cloudless.eox.at by EOX IT Services GmbH (Contains modified Copernicus
  > Sentinel data 2016)

  Released under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/), per the layer's own
  WMTS capabilities. That is the licence on the *data*; EOX's terms for the *tile service* that
  hosts it are separate, and are the authority on how heavily it may be used. **Only the 2016 layer is CC BY.** Every EOX layer from 2018 onwards declares
  [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/) and may not be used
  commercially; `Basemaps.Sentinel2Cloudless()` requests the 2016 one for that reason. Exposed as
  `Basemaps.Sentinel2CloudlessAttribution`.
- **Canada Base Map – Transportation** (Natural Resources Canada) — under the
  [Open Government Licence – Canada](https://open.canada.ca/en/open-government-licence-canada),
  as declared by the
  [dataset record](https://open.canada.ca/data/en/dataset/296de17c-001c-4435-8f9a-f5acab632e85).
  The required credit, verbatim from the service's own `copyrightText`:

  > © His Majesty the King in Right of Canada, as represented by the Minister of Natural
  > Resources Canada

  Exposed as `Basemaps.CanadaBaseMapAttribution`, with `(c)` in place of the © so the constant
  stays plain ASCII. The licence identifier comes from the dataset record; its text sets out the
  attribution wording and conditions, and is the authority.
- **USGS The National Map** (imagery and topographic) — works of the United States federal
  government are generally in the public domain, which is the basis this repository proceeds on;
  USGS's own policy pages are the authority and some products carry third-party material. The
  services' `copyrightText` fields read *"USDA, USGS The National Map: Orthoimagery"* and a longer
  dataset list beginning *"USGS The National Map"*; the constants on `Basemaps` are shortened from
  those and shown in the samples as a courtesy rather than as a requirement.
- **OpenFreeMap** — the streamed 3D buildings. Its tiles are built with
  [OpenMapTiles](https://openmaptiles.org/) from OpenStreetMap data and carry the same ODbL terms;
  the required string is `BuildingSources.OpenFreeMapAttribution`. The service is free and asks
  only that you credit it and OpenStreetMap.
- **AWS Terrain Tiles** (Mapzen Terrarium) — open data via the
  [AWS Open Data programme](https://registry.opendata.aws/terrain-tiles/), carrying data from SRTM,
  GMTED2010, NED, Natural Earth and others. See the dataset page for the full source list and its
  attribution requirements.

If you ship something built on this, display the attribution for whichever sources you use. The
strings are exposed as constants on `Basemaps` and shown in every sample.
