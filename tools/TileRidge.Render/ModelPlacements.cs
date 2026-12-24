using System.Text.Json;
using Mapsui;
using TileRidge.ModelFiles;
using TileRidge.Scene;

namespace TileRidge.Render;

/// <summary>
/// Models a path file asks to be stood on the map.
///
/// A Point feature with a <c>model</c> property names a file beside it; the rest of the
/// properties say how big the real thing is, which way it faces and which way is up in the file.
/// Nothing in a model file says any of that, and the file that places it is the right place to
/// say it: the same GLB is a toy at one coordinate and a monument at another.
///
/// A Point carrying a model is still only a pin as far as the camera is concerned — it does not
/// become a leg — so a tour can stand a dozen models about without flying to each of them.
/// </summary>
public static class ModelPlacements
{
    /// <summary>What one feature asked for, before the file was read.</summary>
    public readonly record struct Request(
        string Id, MPoint Position, string Path, ModelFit Fit, double YawDegrees, ShapeColour? Tint);

    /// <summary>Finds every model a set of shapes asks for, without reading any of them.</summary>
    public static IReadOnlyList<Request> Find(IEnumerable<MapShape> shapes, string folder)
    {
        ArgumentNullException.ThrowIfNull(shapes);
        var requests = new List<Request>();
        foreach (var shape in shapes)
        {
            if (shape.Properties is null || shape.Points.Count == 0) continue;
            var properties = new Dictionary<string, object?>();
            foreach (var kv in shape.Properties)
                properties[Normalise(kv.Key)] = kv.Value;

            if (Text(properties, "model") is not { } file) continue;

            var fit = new ModelFit
            {
                HeightMetres = Positive(properties, "modelheightmetres") ?? Positive(properties, "modelheight"),
                WidthMetres = Positive(properties, "modelwidthmetres") ?? Positive(properties, "modelwidth"),
                DepthMetres = Positive(properties, "modeldepthmetres") ?? Positive(properties, "modeldepth"),
                Scale = Positive(properties, "modelscale"),
                // The yaw is not baked in: it belongs to this copy of the model, and three
                // pyramids turned three ways should still be one file read once.
                Up = string.Equals(Text(properties, "modelup"), "z", StringComparison.OrdinalIgnoreCase)
                    ? ModelAxis.ZUp : ModelAxis.YUp,
                // A model whose paint is all in a picture arrives white without this. 12 suits a
                // vehicle or a figure; 0, the default, leaves the file's own materials alone.
                TextureColours = (int)(Number(properties, "modeltexturecolours")
                                    ?? Number(properties, "modeltexturecolors") ?? 0),
            };
            if (fit.KeepsOwnSize)
                throw new ArgumentException(
                    $"{shape.Id ?? file}: a model needs modelHeightMetres, modelWidthMetres, "
                  + "modelDepthMetres or modelScale. Nothing in a model file says how big the "
                  + "thing it depicts is.");

            requests.Add(new Request(
                shape.Id ?? file, shape.Points[0], Path.Combine(folder, file), fit,
                Number(properties, "modelyaw") ?? 0,
                ShapeColour.TryParse(Text(properties, "modelcolour") ?? Text(properties, "modelcolor"))));
        }
        return requests;
    }

    /// <summary>Reads each model and makes a placement of it. Throws with the file's own name.</summary>
    public static IReadOnlyList<MapModelPlacement> Load(
        IEnumerable<Request> requests, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var placements = new List<MapModelPlacement>();
        var alreadyRead = new Dictionary<string, ModelMesh>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
        {
            // Read once however many times it is placed: three pyramids are one file.
            var key = Path.GetFullPath(request.Path) + "|" + request.Fit;
            if (!alreadyRead.TryGetValue(key, out var mesh))
            {
                if (!File.Exists(request.Path))
                    throw new FileNotFoundException(
                        $"{request.Id}: no model at {request.Path}", request.Path);
                mesh = ModelImport.Load(request.Path, request.Fit);
                alreadyRead[key] = mesh;
                log?.Invoke($"  {request.Id}: {mesh}, scaled by {mesh.AppliedScale:G4}");
            }
            placements.Add(new MapModelPlacement(
                request.Id, request.Position.X, request.Position.Y, mesh,
                request.YawDegrees, request.Tint));
        }
        return placements;
    }

    private static string Normalise(string key) =>
        new string(key.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant()
            .Replace("meters", "metres");

    private static string? Text(Dictionary<string, object?> p, string key)
    {
        if (!p.TryGetValue(key, out var raw) || raw is null) return null;
        var text = raw switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static double? Number(Dictionary<string, object?> p, string key)
    {
        if (!p.TryGetValue(key, out var raw) || raw is null) return null;
        return raw switch
        {
            double d => d,
            int i => i,
            JsonElement { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
            _ => null,
        };
    }

    private static double? Positive(Dictionary<string, object?> p, string key)
    {
        var value = Number(p, key);
        if (value is null) return null;
        return value > 0 ? value : throw new ArgumentException($"{key}: must be more than zero.");
    }
}
