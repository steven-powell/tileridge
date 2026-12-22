namespace TileRidge.Tiles;

/// <summary>Identifies one tile in a BruTile schema. Value type so it can key a dictionary cheaply.</summary>
public readonly record struct TileKey(int Level, int Col, int Row)
{
    public override string ToString() => $"{Level}/{Col}/{Row}";

    /// <summary>The tile one level coarser that contains this one, used for fallback while loading.</summary>
    public TileKey? Parent => Level <= 0 ? null : new TileKey(Level - 1, Col >> 1, Row >> 1);
}
