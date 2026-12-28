using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Admin.Safety.Commands;
using Izigo.Application.Features.Admin.Safety.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Admin.Safety;

/// What staff see and do on an alert: the reason it was raised must never be lost.
public class SosDashboardTests
{
    private const string Why = "Car stopped for a long time. The rider did not answer \"Are you OK?\". Trip ZR-1A2B3C.";

    private static SosIncident Alert() => new()
    {
        UserId = "usr_1", Source = "trip_check", Type = SosType.Other, Market = "ci",
        Lat = 9.509m, Lng = -13.712m, Notes = Why
    };

    [Fact]
    public async Task Closing_KeepsTheReason_AddsAStaffNote_AndTellsOtherDashboards()
    {
        using var db = DbContextFactory.Create();
        var alert = Alert();
        db.SosIncidents.Add(alert);
        await db.SaveChangesAsync();
        var live = new Mock<IRealtimeService>();

        await new ResolveSosIncidentHandler(db, FakeServices.Audit(), live.Object)
            .Handle(new ResolveSosIncidentCommand(alert.Id, "resolved", "Called, all fine", "stf_1", "Ada"), default);

        var saved = db.SosIncidents.Single();
        saved.Notes.Should().Be(Why);
        saved.AcknowledgedAt.Should().NotBeNull("closing an alert nobody had taken also takes it");
        db.SosNotes.Single().Text.Should().Be("Called, all fine");
        live.Verify(r => r.PublishToAdminAsync("ci", "sos.updated", It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Escalating_WithNoNote_KeepsTheReason_AndTheFirstPersonWhoTookIt()
    {
        using var db = DbContextFactory.Create();
        var alert = Alert();
        alert.AcknowledgedAt = DateTime.UtcNow.AddMinutes(-2);
        alert.AcknowledgedByStaffId = "stf_first";
        db.SosIncidents.Add(alert);
        await db.SaveChangesAsync();

        await new EscalateSosIncidentHandler(db, FakeServices.Audit())
            .Handle(new EscalateSosIncidentCommand(alert.Id, "police", null, "", "stf_2", "Bo"), default);

        var saved = db.SosIncidents.Single();
        saved.Notes.Should().Be(Why);
        saved.AcknowledgedByStaffId.Should().Be("stf_first");
        db.SosNotes.Should().BeEmpty();
    }

    [Fact]
    public async Task Detail_ShowsReason_StaffNotes_ZoneAndTripCode()
    {
        using var db = DbContextFactory.Create();
        var alert = Alert();
        var staff = new Izigo.Domain.Entities.Staff { Name = "Ada", Email = "ada@zenride.test" };
        alert.AcknowledgedByStaffId = staff.Id;
        alert.AcknowledgedAt = DateTime.UtcNow;
        db.Staff.Add(staff);
        db.SosIncidents.Add(alert);
        db.SosNotes.Add(new SosNote { IncidentId = alert.Id, StaffId = staff.Id, Text = "On the phone" });
        db.Zones.Add(new Zone { Name = "Kaloum", Market = "ci", CenterLat = 9.51m, CenterLng = -13.71m, Status = "live" });
        await db.SaveChangesAsync();

        var dto = await new GetSosIncidentDetailHandler(db, Options.Create(new OpsSettings()), FakeServices.Options<SafetySettings>())
            .Handle(new GetSosIncidentDetailQuery(alert.Id), default);

        dto!.Incident.Note.Should().Be(Why);
        dto.Incident.TripCode.Should().Be("ZR-1A2B3C");
        dto.Incident.Zone.Should().Be("Kaloum");
        dto.Incident.AcknowledgedByName.Should().Be("Ada");
        dto.StaffNotes.Single().Should().BeEquivalentTo(new { By = "Ada", Text = "On the phone" });
    }

    [Fact]
    public async Task Detail_ForARideBookedForSomeoneElse_GivesThePassengerToCall()
    {
        using var db = DbContextFactory.Create();
        var trip = new Trip { Code = "ZR-9", RiderId = "usr_1", Market = "ci", ForSomeoneElseName = "Mariama", ForSomeoneElsePhone = "+224600000001" };
        var alert = Alert();
        alert.TripId = trip.Id;
        db.Trips.Add(trip);
        db.SosIncidents.Add(alert);
        await db.SaveChangesAsync();

        var dto = await new GetSosIncidentDetailHandler(db, Options.Create(new OpsSettings()), FakeServices.Options<SafetySettings>())
            .Handle(new GetSosIncidentDetailQuery(alert.Id), default);

        dto!.Rider!.Name.Should().Be("Mariama");
        dto.Rider.Phone.Should().Be("+224600000001");
        dto.Incident.TripCode.Should().Be("ZR-9");
    }
}
