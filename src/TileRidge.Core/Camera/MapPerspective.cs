namespace TileRidge.Camera;

/// <summary>A named viewing perspective. These are the presets; <see cref="MapCamera.Pitch"/> is continuous.</summary>
public enum MapPerspective
{
    /// <summary>Classic top-down 2D, orthographic. Pixel-exact with Mapsui.</summary>
    TopDown2D,
    /// <summary>Top-down, but through the perspective pipeline. Visually identical to <see cref="TopDown2D"/>.</summary>
    TopDownPerspective,
    /// <summary>A gentle tilt, enough to read relief without much horizon.</summary>
    Tilted30,
    /// <summary>The classic tilted map view.</summary>
    Tilted45,
    /// <summary>A shallow, near-horizon view.</summary>
    Tilted60
}

public static class MapPerspectiveExtensions
{
    /// <summary>Pitch and projection for a preset.</summary>
    public static (double Pitch, ProjectionMode Projection) Settings(this MapPerspective p) => p switch
    {
        MapPerspective.TopDown2D => (0, ProjectionMode.Orthographic),
        MapPerspective.TopDownPerspective => (0, ProjectionMode.Perspective),
        MapPerspective.Tilted30 => (30, ProjectionMode.Perspective),
        MapPerspective.Tilted45 => (45, ProjectionMode.Perspective),
        MapPerspective.Tilted60 => (60, ProjectionMode.Perspective),
        _ => (0, ProjectionMode.Orthographic)
    };

    /// <summary>Applies a preset to a camera, raising <see cref="MapCamera.MaxPitch"/> if the preset needs it.</summary>
    public static void Apply(this MapCamera camera, MapPerspective perspective)
    {
        var (pitch, projection) = perspective.Settings();
        if (pitch > camera.MaxPitch) camera.MaxPitch = pitch;
        camera.Projection = projection;
        camera.Pitch = pitch;
    }
}
