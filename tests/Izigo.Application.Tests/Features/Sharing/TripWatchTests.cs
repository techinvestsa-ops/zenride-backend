using FluentAssertions;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Safety.Commands;
using Izigo.Application.Features.Sharing;
using Izigo.Application.Features.Sharing.Commands;
using Izigo.Application.Features.Sharing.Helpers;
using Izigo.Application.Features.Sharing.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Sharing;

public class TripWatchTests
{
    [Theory]
    [InlineData("always", 13, true)]
    [InlineData("night", 13, false)]
    [InlineData("night", 23, true)]
    [InlineData("night", 5, true)]
    [InlineData("never", 23, false)]
    public void Automatic_sharing_follows_the_riders_choice(string choice, int hour, bool shares) =>
        new SafetyPrefs(choice).SharesAt(new DateTime(2026, 12, 27, hour, 0, 0, DateTimeKind.Utc), new SafetySettings()).Should().Be(shares);

    [Fact]
    public async Task Automatic_links_go_to_the_chosen_contacts_once_and_stay_stopped()
    {
        using var w = new SharingWorld();
        await w.Watch();
        w.Db.TripShares.Should().BeEmpty("sharing is off until the rider turns it on");

        await w.Settings("always");
        await w.Watch();
        await w.Watch();
        w.Texts.Should().ContainSingle().Which.To.Should().Be(w.Sister.Phone);
        w.Db.TripShares.Should().ContainSingle(s => s.IsAutomatic);

        await new StopSharingHandler(w.Db).Handle(new StopSharingCommand(w.Rider.Id, w.Trip.Id, null), default);
        await w.Watch();
        w.Db.TripShares.Should().ContainSingle();
    }

    [Theory]
    [InlineData(9.6402, true, 1)]
    [InlineData(9.5500, true, 0)]   // ended elsewhere: never "arrived safely"
    [InlineData(9.6402, false, 0)]  // switched off
    public async Task Arrived_safely_is_only_sent_when_it_is_true(double endLat, bool on, int expected)
    {
        using var w = new SharingWorld();
        await w.Settings(arrived: on);
        await w.Share(w.Sister.Id);
        w.Texts.Clear();
        w.Drive((1, endLat, -13.5802));
        w.Trip.JobState = JobState.Completed;
        w.Trip.CompletedAt = DateTime.UtcNow;
        await w.Db.SaveChangesAsync();
        await w.Watch();
        await w.Watch();
        w.Texts.Should().HaveCount(expected);
        if (expected == 1) w.Texts[0].Text.Should().Contain("arrived safely").And.Contain("Ratoma");
    }

    [Fact]
    public async Task A_long_stop_asks_once_and_an_unanswered_check_reaches_the_team()
    {
        using var w = new SharingWorld();
        w.Drive((9.5, 9.60, -13.65), (7, 9.6001, -13.65), (4, 9.6, -13.6501), (0.2, 9.60, -13.65));
        await w.Watch();
        await w.Watch();
        var check = w.Db.TripSafetyChecks.Should().ContainSingle().Subject;
        check.Reason.Should().Be("stopped");
        w.Realtime.Verify(r => r.PublishToUserAsync(w.Rider.Id, "safety.check", It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
        w.Db.SosIncidents.Should().BeEmpty();
        (await new GetOpenTripCheckHandler(w.Db).Handle(new GetOpenTripCheckQuery(w.Rider.Id), default))!.Id.Should().Be(check.Id);

        await w.Watch(DateTime.UtcNow.AddMinutes(4));
        await w.Watch(DateTime.UtcNow.AddMinutes(5));
        var alert = w.Db.SosIncidents.Should().ContainSingle().Subject;
        alert.Source.Should().Be("trip_check");
        w.Realtime.Verify(r => r.PublishToAdminAsync("ci", "sos.raised", It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);

        // The family is not frightened by our own question.
        (await w.View((await w.Share())[0])).Sos.Should().BeNull();
    }

    [Fact]
    public async Task Answering_ok_keeps_the_team_out_and_help_raises_an_sos()
    {
        using var w = new SharingWorld();
        w.Drive((9.5, 9.60, -13.65), (4, 9.6, -13.65), (0.2, 9.60, -13.65));
        await w.Watch();
        var mediator = new Mock<ISender>();
        mediator.Setup(m => m.Send(It.IsAny<TriggerSosCommand>(), It.IsAny<CancellationToken>()))
            .Returns((IRequest<Izigo.Application.Features.Safety.Dtos.SosDto> c, CancellationToken ct) =>
                new TriggerSosHandler(w.Db, w.Realtime.Object, w.Sms(), NullLogger<TriggerSosHandler>.Instance).Handle((TriggerSosCommand)c, ct));
        var answer = new AnswerTripCheckHandler(w.Db, mediator.Object);

        await answer.Handle(new AnswerTripCheckCommand(w.Rider.Id, w.Db.TripSafetyChecks.Single().Id, "ok"), default);
        await w.Watch(DateTime.UtcNow.AddMinutes(4));
        w.Db.SosIncidents.Should().BeEmpty();
        w.Db.TripSafetyChecks.Should().ContainSingle("a traffic jam must not ask again straight away");

        var second = new TripSafetyCheck { OwnerId = w.Rider.Id, SubjectId = w.Trip.Id, AnswerBy = DateTime.UtcNow.AddMinutes(3) };
        w.Db.TripSafetyChecks.Add(second);
        await w.Db.SaveChangesAsync();
        var result = await answer.Handle(new AnswerTripCheckCommand(w.Rider.Id, second.Id, "help"), default);
        result.SosId.Should().NotBeNull();
        (await w.View((await w.Share())[0])).Sos.Should().NotBeNull();
        w.Texts.Should().Contain(t => t.To == w.Mother.Phone && t.Text.Contains("SOS"));

        await answer.Invoking(h => h.Handle(new AnswerTripCheckCommand("usr_other", second.Id, "ok"), default)).Should().ThrowAsync<KeyNotFoundException>();
    }

    // Straight road north along -13.65 from 9.50 to 9.60.
    private static string Road() => Encode([.. Enumerable.Range(0, 11).Select(i => (9.50 + i * 0.01, -13.65))]);
    private static ShareSubject Ride(double toLat = 9.60, double toLng = -13.65) => new()
    {
        Type = "trip", Id = "t", OwnerId = "o", Code = "c", Status = "s", Phase = "on_board", Market = "ci", JobId = "t", DriverId = "d",
        PickupLat = 9.50, PickupLng = -13.65, PickupLabel = "a", DropoffLat = toLat, DropoffLng = toLng, DropoffLabel = "b", Polyline = Road(),
    };
    private static string? Reason(ShareSubject ride, params (double Ago, double Lat, double Lng)[] points)
    {
        var now = DateTime.UtcNow;
        return TripWatch.UnusualReason(ride, points.Select(p => new TripWatch.TrailPoint("t", p.Lat, p.Lng, now.AddMinutes(-p.Ago))).ToList(), now, new SafetySettings());
    }

    [Fact]
    public void Unusual_means_unusual()
    {
        Reason(Ride(), (4, 9.55, -13.68), (2, 9.54, -13.70), (0.1, 9.53, -13.72)).Should().Be("off_route");
        Reason(Ride(), (4, 9.54, -13.66), (2, 9.56, -13.66), (0.1, 9.58, -13.66)).Should().BeNull("another road that still leads there");
        Reason(Ride(), (4, 9.54, -13.65), (2, 9.55, -13.651), (0.1, 9.56, -13.65)).Should().BeNull("on the route");
        Reason(Ride(), (9.5, 9.599, -13.65), (4, 9.599, -13.65), (0.1, 9.599, -13.65)).Should().BeNull("waiting at the destination");
        Reason(Ride(), (12, 9.55, -13.65), (5, 9.55, -13.65)).Should().BeNull("no signal is not proof");
        Reason(Ride(), (6, 9.55, -13.65), (0.1, 9.55, -13.65)).Should().BeNull("a short traffic jam");
    }

    [Fact]
    public void Polylines_are_read_like_google_writes_them()
    {
        GeoLine.Decode("_p~iF~ps|U_ulLnnqC_mqNvxq`@").Should().Equal((38.5, -120.2), (40.7, -120.95), (43.252, -126.453));
        GeoLine.Decode("encoded_polyline!").Should().BeEmpty();
        GeoLine.Decode(null).Should().BeEmpty();
    }

    private static string Encode((double Lat, double Lng)[] line)
    {
        var sb = new System.Text.StringBuilder();
        int lat = 0, lng = 0;
        void Put(int v) { v = v < 0 ? ~(v << 1) : v << 1; while (v >= 0x20) { sb.Append((char)((0x20 | (v & 0x1f)) + 63)); v >>= 5; } sb.Append((char)(v + 63)); }
        foreach (var (a, b) in line)
        {
            int y = (int)Math.Round(a * 1e5), x = (int)Math.Round(b * 1e5);
            Put(y - lat); Put(x - lng); (lat, lng) = (y, x);
        }
        return sb.ToString();
    }
}
