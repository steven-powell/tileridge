using TileRidge.Camera;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// A wrong sign or a transposed digit in a coordinate puts the camera in the sea and says
/// nothing about it, so the list is checked rather than trusted.
/// </summary>
public class NotablePlacesTests
{
    [Fact]
    public void CanadianPlacesAreActuallyInCanada()
    {
        Assert.NotEmpty(NotablePlaces.Canada);
        foreach (var place in NotablePlaces.Canada)
        {
            Assert.InRange(place.Latitude, 41.0, 84.0);      // Pelee Island to Ellesmere
            Assert.InRange(place.Longitude, -141.0, -52.0);  // the Yukon border to Newfoundland
        }
    }

    [Fact]
    public void EveryPlaceHasANameAndAUsableZoom()
    {
        foreach (var place in NotablePlaces.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(place.Name));
            Assert.InRange(place.Resolution, 0.1, 10000.0);
        }
    }

    [Theory]
    // Web Mercator: the prime meridian and the equator are the origin, and the projection is
    // square, so a point at 45 degrees north sits at a known fraction of the world's half-height.
    [InlineData(0.0, 0.0, 0.0, 0.0)]
    [InlineData(180.0, 0.0, 20037508.34, 0.0)]
    [InlineData(-180.0, 0.0, -20037508.34, 0.0)]
    public void CenterConvertsToWebMercator(double lon, double lat, double expectedX, double expectedY)
    {
        var place = new Landmark("test", lon, lat, 1);
        var (x, y) = place.Center;
        Assert.Equal(expectedX, x, 0);
        Assert.Equal(expectedY, y, 0);
    }

    [Fact]
    public void NorthernPlacesProjectFurtherNorth()
    {
        var logan = new Landmark("Mount Logan", -140.4055, 60.5672, 1).Center;
        var niagara = new Landmark("Niagara Falls", -79.0750, 43.0779, 1).Center;
        Assert.True(logan.Y > niagara.Y, "Mount Logan is well north of Niagara Falls");
        Assert.True(logan.X < niagara.X, "and well to the west");
    }

    [Fact]
    public void MoraineLakeLandsWhereBanffIs()
    {
        // Sanity-check one entry against independently known Mercator bounds for Banff.
        var (x, y) = NotablePlaces.Canada[0].Center;
        Assert.InRange(x, -13_000_000, -12_900_000);
        Assert.InRange(y, 6_650_000, 6_750_000);
    }
}
