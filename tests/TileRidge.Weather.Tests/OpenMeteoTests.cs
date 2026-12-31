using System.Net;
using System.Text;
using TileRidge.Weather;
using Xunit;

namespace TileRidge.Weather.Tests;

/// <summary>
/// The client, against a stub rather than the service: what it asks for, and what it makes of
/// the answer. Nothing here goes near the network.
/// </summary>
public class OpenMeteoTests
{
    /// <summary>Answers every request with the same body, and keeps the URLs it was asked.</summary>
    private sealed class Stub : HttpMessageHandler
    {
        private readonly string _body;
        private readonly HttpStatusCode _status;

        public Stub(string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            _body = body;
            _status = status;
        }

        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            });
        }
    }

    // Two places, as the service answers for several: a list, each with its own "current".
    private const string TwoPlaces = """
        [
          {"latitude":43.0,"longitude":-80.0,
           "current":{"time":"2026-12-31T15:15","temperature_2m":-1.0,"precipitation":0.0,
                      "snowfall":0.0,"cloud_cover":100,"wind_speed_10m":10.4,"wind_direction_10m":237}},
          {"latitude":44.0,"longitude":-79.0,
           "current":{"time":"2026-12-31T15:15","temperature_2m":3.5,"precipitation":1.2,
                      "snowfall":0.4,"cloud_cover":20,"wind_speed_10m":4.0,"wind_direction_10m":90}}
        ]
        """;

    private static OpenMeteoClient ClientFor(Stub stub) => new(new HttpClient(stub));

    [Fact]
    public async Task ItReadsTheReadingsOutOfTheAnswer()
    {
        var stub = new Stub(TwoPlaces);
        using var client = ClientFor(stub);

        var snapshot = await client.FetchAsync(-80, 43, -79, 44, columns: 2, rows: 1);

        Assert.NotNull(snapshot);
        Assert.Equal(2, snapshot!.Readings.Count);
        Assert.Equal(-1.0, snapshot.Readings[0].TemperatureC);
        Assert.Equal(100, snapshot.Readings[0].CloudCoverPercent);
        Assert.Equal(237, snapshot.Readings[0].WindFromDegrees);
        Assert.Equal(3.5, snapshot.Readings[1].TemperatureC);
        Assert.True(snapshot.Readings[1].IsWet);
        Assert.True(snapshot.Readings[1].IsSnow);
        Assert.False(snapshot.Readings[0].IsWet);
    }

    /// <summary>
    /// The place a reading is put is the place we asked about, not the one the model answered
    /// for. Open-Meteo snaps every request to its own grid and says where it landed, which is
    /// honest and useless for a lattice of marks: two posts a few kilometres apart snap to one
    /// cell, and two icons end up on the same pixel.
    /// </summary>
    [Fact]
    public async Task AReadingSitsWhereWeAskedRatherThanWhereTheModelAnswered()
    {
        var stub = new Stub(TwoPlaces);
        using var client = ClientFor(stub);

        var snapshot = await client.FetchAsync(-80, 43, -70, 53, columns: 2, rows: 1);

        Assert.NotNull(snapshot);
        // The answer says 43.0/-80.0 and 44.0/-79.0; we asked about the ends of the box.
        Assert.Equal(-80, snapshot!.Readings[0].Lon, 6);
        Assert.Equal(-70, snapshot.Readings[1].Lon, 6);
    }

    [Fact]
    public async Task ItAsksForEveryPostInOneRequest()
    {
        var stub = new Stub(TwoPlaces);
        using var client = ClientFor(stub);

        await client.FetchAsync(-80, 43, -70, 53, columns: 4, rows: 3);

        Assert.Single(stub.Urls);
        var url = stub.Urls[0];
        Assert.Contains("latitude=", url);
        // Twelve posts, so eleven commas in each list.
        var lats = url.Split("latitude=")[1].Split('&')[0];
        Assert.Equal(12, lats.Split(',').Length);
    }

    [Fact]
    public async Task ItNeverAsksForMorePostsThanItSaysItWill()
    {
        var stub = new Stub(TwoPlaces);
        using var client = ClientFor(stub);
        client.MaxPoints = 20;

        await client.FetchAsync(-80, 43, -70, 53, columns: 20, rows: 20);

        var lats = stub.Urls[0].Split("latitude=")[1].Split('&')[0];
        Assert.True(lats.Split(',').Length <= 20, $"asked for {lats.Split(',').Length} posts");
    }

    [Fact]
    public async Task AServiceHavingABadDayGivesNothingRatherThanThrowing()
    {
        using var client = ClientFor(new Stub("", HttpStatusCode.ServiceUnavailable));
        Assert.Null(await client.FetchAsync(-80, 43, -70, 53));
    }

    [Fact]
    public async Task NonsenseBackGivesNothingRatherThanThrowing()
    {
        using var client = ClientFor(new Stub("{ this is not json"));
        Assert.Null(await client.FetchAsync(-80, 43, -70, 53));
    }

    [Fact]
    public async Task ABackwardsBoxIsRefusedRatherThanFetched()
    {
        var stub = new Stub(TwoPlaces);
        using var client = ClientFor(stub);
        Assert.Null(await client.FetchAsync(10, 10, 0, 0));
        Assert.Empty(stub.Urls);
    }

    [Theory]
    [InlineData(0.0, 0.0, 0.0)]          // dry
    [InlineData(10.0, 0.0, 1.0)]         // a downpour, at the top of the scale
    [InlineData(0.5, 0.0, 0.2236)]       // and drizzle well up it, not lost near zero
    public void IntensityKeepsTheInterestingEndOfTheScaleLegible(double mm, double cm, double expected)
    {
        var reading = new WeatherReading(0, 0, 5, mm, cm, 50, 10, 180);
        Assert.Equal(expected, reading.Intensity, 3);
    }
}
