using System.Net;
using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Izigo.Application.Tests.Features.Geo;

/// <summary>
/// Staging's Maps key was refused, so every fare used the straight line and a
/// detour to the airport cost nothing (found by riding with a stop, 26 December 2026).
/// </summary>
public class RouteFallbackTests
{
    private static readonly GeoPoint Kaloum = new(9.5092, -13.7122);
    private static readonly GeoPoint Dixinn = new(9.546512, -13.677388);
    private static readonly GeoPoint Airport = new(9.5769, -13.6120);

    private static GoogleMapsService Service(string? key, Func<string, (HttpStatusCode, string)>? reply = null) =>
        new(new Factory(reply), new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GoogleMaps:ApiKey"] = key }).Build(),
            NullLogger<GoogleMapsService>.Instance);

    [Fact]
    public async Task Without_google_the_estimate_allows_for_roads()
    {
        var route = await Service(null).GetRouteAsync(Kaloum, Dixinn, null, "driving");
        route!.DistanceM.Should().BeInRange(7_200, 7_450);   // 5.6 km straight x 1.3
    }

    [Fact]
    public async Task A_refused_key_still_charges_for_the_detour_to_a_stop()
    {
        var maps = Service("refused", url => url.Contains("computeRoutes")
            ? (HttpStatusCode.Forbidden, "{}")
            : (HttpStatusCode.OK, """{"status":"REQUEST_DENIED","error_message":"refused","routes":[]}"""));

        var direct = await maps.GetRouteAsync(Kaloum, Dixinn, null, "driving");
        var viaAirport = await maps.GetRouteAsync(Kaloum, Dixinn, [Airport], "driving");

        viaAirport!.DistanceM.Should().BeGreaterThan(direct!.DistanceM * 2);
        viaAirport.DurationS.Should().BeGreaterThan(direct.DurationS * 2);
    }

    private static string Place(string type, string address) =>
        $$"""{"types":["{{type}}"],"formatted_address":"{{address}}","geometry":{"location":{"lat":9.9,"lng":-13.9} } }""";

    [Fact]
    public async Task A_position_is_named_by_its_street_never_by_a_map_code()
    {
        var maps = Service("key", _ => (HttpStatusCode.OK, $$"""
            {"status":"OK","results":[{{Place("premise", "G8PC+VHP, Conakry, Guinée")}},{{Place("route", "N1, Conakry, Guinée")}}]}
            """));

        var here = await maps.ReverseGeocodeAsync(9.5370, -13.6785);

        here!.FormattedAddress.Should().Be("N1, Conakry, Guinée");
        here.Lat.Should().Be(9.5370);   // where the rider is, not the middle of the road
    }

    [Fact]
    public async Task With_no_named_street_the_town_is_used()
    {
        var maps = Service("key", url => (HttpStatusCode.OK, url.Contains("result_type")
            ? $$"""{"status":"OK","results":[{{Place("route", "Route Sans Nom, Conakry, Guinée")}}]}"""
            : $$"""{"status":"OK","results":[{{Place("plus_code", "J94W+22 Conakry, Guinée")}},{{Place("locality", "Conakry, Guinée")}}]}"""));

        (await maps.ReverseGeocodeAsync(9.6050, -13.6050))!.FormattedAddress.Should().Be("Conakry, Guinée");
    }

    [Fact]
    public async Task The_directions_backup_sends_the_stops_and_counts_every_leg()
    {
        string? asked = null;
        var maps = Service("key", url =>
        {
            if (url.Contains("computeRoutes")) return (HttpStatusCode.Forbidden, "{}");
            asked = Uri.UnescapeDataString(url);
            return (HttpStatusCode.OK, """
                {"status":"OK","routes":[{"overview_polyline":{"points":"abc"},"legs":[
                  {"distance":{"value":14000},"duration":{"value":1500}},
                  {"distance":{"value":9000},"duration":{"value":1000}}]}]}
                """);
        });

        var route = await maps.GetRouteAsync(Kaloum, Dixinn, [Airport], "driving");

        asked.Should().Contain("waypoints=9.5769,-13.612");
        route!.DistanceM.Should().Be(23_000);
        route.DurationS.Should().Be(2_500);
    }

    private sealed class Factory(Func<string, (HttpStatusCode, string)>? reply) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = reply!(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
