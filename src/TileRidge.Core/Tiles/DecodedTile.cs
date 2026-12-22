namespace TileRidge.Tiles;

/// <summary>
/// Tile pixels decoded off the UI thread and waiting to become a GL texture.
/// Decoding is CPU work and texture creation is GL-thread-only, so the two are kept apart.
/// </summary>
public sealed class DecodedTile
{
    public required TileKey Key { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    /// <summary>Tightly packed RGBA8, top row first.</summary>
    public required byte[] Pixels { get; init; }
}
