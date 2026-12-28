using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Sharing;
using Izigo.Application.Features.Sharing.Commands;
using Izigo.Application.Features.Sharing.Dtos;
using Izigo.Application.Features.Sharing.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Izigo.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Izigo.Application.Tests.Features.Sharing;

/// <summary>Aïssata rides with Mamadou in Conakry; her sister and mother are contacts.</summary>
internal sealed class SharingWorld : IDisposable
{
    public readonly ApplicationDbContext Db = DbContextFactory.Create();
    public readonly Mock<IRealtimeService> Realtime = new();
    public readonly List<(string To, string Text)> Texts = [];
    public readonly User Rider = new() { FirstName = "Aïssata", LastName = "Bah", Phone = "+224620000001", Role = UserRole.Rider, Language = "en" };
    public readonly User Driver = new() { FirstName = "Mamadou", LastName = "Secretsurname", Phone = "+224629999999", Role = UserRole.Driver, Rating = 4.8m };
    public readonly DriverProfile Profile;
    public readonly Trip Trip;
    public readonly EmergencyContact Sister, Mother;
    public readonly IOptions<SafetySettings> Safety = FakeServices.Options<SafetySettings>();
    public bool SmsReady = true;

    public SharingWorld(JobState state = JobState.PickedUp)
    {
        var now = DateTime.UtcNow;
        Profile = new DriverProfile { UserId = Driver.Id, User = Driver, LastLat = 9.60m, LastLng = -13.65m, LastLocationAt = now };
        Trip = new Trip
        {
            Code = "ZR-TEST", RiderId = Rider.Id, DriverId = Driver.Id, Market = "ci", Vertical = Vertical.Ride,
            JobState = state, StartOtp = "4821", FareGross = 77_123, FareBase = 77_123,
            PickupLat = 9.51m, PickupLng = -13.71m, PickupLabel = "Kaloum",
            DropoffLat = 9.64m, DropoffLng = -13.58m, DropoffLabel = "Ratoma",
            AssignedAt = now.AddMinutes(-40), ArrivedAt = now.AddMinutes(-35),
            StartedAt = state >= JobState.PickedUp ? now.AddMinutes(-30) : null,
        };
        Sister = new EmergencyContact { UserId = Rider.Id, Name = "Fatou Bah", Phone = "+224621111111", NotifyOnTripStart = true };
        Mother = new EmergencyContact { UserId = Rider.Id, Name = "Maman", Phone = "+224622222222", NotifyOnTripStart = false };
        Db.AddRange(Rider, Driver, Profile, Trip, Sister, Mother);
        Db.SaveChanges();
        Db.Vehicles.Add(new Vehicle { DriverId = Driver.Id, Make = "Toyota", Model = "Corolla", Color = "Grey", Plate = "RC-1234", IsActive = true });
        Db.SaveChangesAsync().GetAwaiter().GetResult();   // links the car to the profile
    }

    public ISmsService Sms()
    {
        var sms = new Mock<ISmsService>();
        sms.SetupGet(s => s.NotSetUp).Returns(() => !SmsReady);
        sms.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string to, string text, CancellationToken _) => Texts.Add((to, text))).Returns(Task.CompletedTask);
        return sms.Object;
    }

    public Task<List<TripShareDto>> Share(params string[] contactIds) => ShareId(Trip.Id, contactIds);
    public Task<List<TripShareDto>> ShareId(string id, params string[] contactIds) =>
        new CreateSharesHandler(Db, Sms(), FakeServices.Geo(), FakeServices.AppSettings(), Safety)
            .Handle(new CreateSharesCommand(Rider.Id, id, contactIds), default);

    public Task<SharedTripDto> View(string token) => new GetSharedTripHandler(Db, Realtime.Object, Safety)
        .Handle(new GetSharedTripQuery(token), default);
    public Task<SharedTripDto> View(TripShareDto share) => View(Token(share));
    public static string Token(TripShareDto share) => share.ShareUrl[(share.ShareUrl.IndexOf('#') + 1)..];

    public Task Watch(DateTime? at = null) => new TripWatch(Db, Sms(), FakeServices.Push(), Realtime.Object,
        FakeServices.AppSettings(), Safety, NullLogger<TripWatch>.Instance).RunAsync(at ?? DateTime.UtcNow, default);

    public Task<SafetySettingsDto> Settings(string? auto = null, bool? arrived = null, bool? check = null) =>
        new UpdateSafetySettingsHandler(Db, Sms(), Safety)
            .Handle(new UpdateSafetySettingsCommand(Rider.Id, new UpdateSafetySettingsRequest(auto, arrived, check)), default);

    public void Drive(params (double MinutesAgo, double Lat, double Lng)[] points)
    {
        foreach (var (ago, lat, lng) in points)
            Db.DriverLocationPoints.Add(new DriverLocationPoint
            {
                DriverId = Driver.Id, JobId = Trip.Id, Lat = (decimal)lat, Lng = (decimal)lng, RecordedAt = DateTime.UtcNow.AddMinutes(-ago),
            });
        Db.SaveChanges();
    }

    public void Dispose() => Db.Dispose();
}
