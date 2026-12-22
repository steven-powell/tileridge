namespace TileRidge.Render;

/// <summary>
/// Which way the camera faces on a given frame.
///
/// Worked out from the frame number alone, never from what the previous frame left behind. That
/// is the whole point of it: both ways this can go wrong were live in the renderer, and both are
/// invisible in a still.
///
/// The spin used to be added to the camera's current bearing. With a path that is harmless,
/// because the path overwrites the bearing at the start of every frame — but with nothing to
/// overwrite it the offsets compound, so frame n lands at the sum of every step before it. The
/// view accelerates through the video instead of turning steadily, and a second render of the
/// same command starts wherever the first one stopped, so no two runs agree.
/// </summary>
public static class FlightBearing
{
    /// <summary>
    /// Degrees clockwise from north for one frame.
    /// </summary>
    /// <param name="frame">Which frame, counted from zero.</param>
    /// <param name="basis">
    /// What the frame would face with no spin: a fixed bearing if one was given, the path's own
    /// direction at this point if it is being flown, and otherwise where the camera started.
    /// </param>
    /// <param name="degreesPerSecond">Spin rate; zero for none.</param>
    /// <param name="frameSeconds">One frame of simulated time.</param>
    public static double At(int frame, double basis, double degreesPerSecond, double frameSeconds)
    {
        var spun = basis + degreesPerSecond * frameSeconds * frame;
        // Normalised into 0..360 rather than left to the sign of the remainder: a negative spin
        // rate otherwise hands the camera a negative bearing.
        return ((spun % 360) + 360) % 360;
    }
}
