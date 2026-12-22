# TileRidge

A 3D map renderer built on [Mapsui](https://github.com/Mapsui/Mapsui)'s map model and
[BruTile](https://github.com/BruTile/BruTile)'s tile sources: classic 2D, or tilted with true
perspective over real terrain.

One engine draws through three backends — **OpenGL**, **Vulkan** and **WebGL2** — and runs in
Avalonia, WPF, the browser, and headlessly as a console renderer that writes video frames.

## Packages

| Package | What it is |
|---|---|
| `TileRidge.Core` | The engine: camera, tiles, terrain, hillshading, 3D buildings, markers, shapes. No UI framework. |
| `TileRidge.Avalonia` | An Avalonia control, drawing with OpenGL. |
| `TileRidge.Wpf` | A WPF control, drawing with OpenGL. |
| `TileRidge.Vulkan` | The Vulkan backend, including ray-traced shadows where the card supports `VK_KHR_ray_query`. |
| `TileRidge.Avalonia.Vulkan` | An Avalonia control drawing with Vulkan. |
| `TileRidge.Web` | A WebGL2 control for WebAssembly, for Avalonia in the browser or a plain canvas in an ASP.NET page. |
| `TileRidge.Render` | A command-line renderer that flies a camera along a path file and writes video frames. Installed as a .NET tool; needs the **.NET 10 SDK**. |

## A map in an Avalonia window

```csharp
var map = new TileRidgeControl();
map.Engine.SetTileSource(Basemaps.Sentinel2Cloudless("MyApp/1.0 (+https://example.com)"));
map.Engine.SetPitch(45);
```

## A video from the command line

```
dotnet tool install -g TileRidge.Render
tileridge-render --path flight.geojson --out frames
```

## Mapsui vector layers

A `TileLayer` is raster and goes down the ordinary path. Geometry, labels and symbols are styled
by Mapsui's own renderers, so Mapsui draws those into tiles and they are composited over the
basemap:

```csharp
engine.SetVectorSource(new MapsuiVectorSource(existingMapsuiMap));
```

## What it draws

Raster tiles over a power-of-two quadtree in EPSG:3857, real elevation, hillshading, streamed 3D
buildings, markers, lines, polygons, models from `.glb`/`.gltf`/`.obj` files, and Mapsui's own
vector layers. Mapsui's widgets are not drawn: they are screen-space furniture, and the sample
hosts draw their own.

## Attribution

Tile services are licensed by their providers, not by this package, and several require
attribution — the strings are constants on `Basemaps` and `BuildingSources`. Always send a
user agent that identifies **your application**, never the person using it.

Full documentation, the samples and the third-party notices are at
**https://github.com/steven-powell/tileridge**.

MIT licensed.
