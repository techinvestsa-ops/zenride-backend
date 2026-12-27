using FluentAssertions;
using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Notifications;

public class NoticesTests
{
    private static UserDevice Phone(string userId, string locale, string? token) => new()
        { UserId = userId, DeviceId = userId + locale, FcmToken = token, Platform = "ios", Locale = locale };

    [Theory]
    [InlineData("en", "Trip started", "Enjoy your ride to Kaloum.")]
    [InlineData("fr", "Course commencée", "Bon trajet vers Kaloum.")]
    public async Task Send_KeepsAndPushes_InThePhonesLanguage(string locale, string title, string body)
    {
        using var db = DbContextFactory.Create();
        db.UserDevices.Add(Phone("u1", locale, "token"));
        await db.SaveChangesAsync();
        var push = new Mock<IPushService>();

        await Notices.SendAsync(db, push.Object, "u1", "Trip started", "Enjoy your ride to Kaloum.",
            "ride.status_changed", "t1", "izigo://ride/t1", NotificationGroup.Trip, CancellationToken.None);

        var kept = db.Notifications.Single();
        (kept.UserId, kept.Title, kept.Body, kept.IsRead).Should().Be(("u1", title, body, false));
        push.Verify(p => p.SendAsync("token", title, body, "ride.status_changed", "t1", "izigo://ride/t1",
            It.IsAny<string?>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Send_WithoutAPushToken_StillKeepsTheMessage()
    {
        using var db = DbContextFactory.Create();
        db.UserDevices.Add(Phone("u1", "en", null));
        await db.SaveChangesAsync();
        var push = new Mock<IPushService>(MockBehavior.Strict);

        await Notices.SendAsync(db, push.Object, "u1", "Trip completed", "Thank you for riding with ZenRide",
            "ride.status_changed", "t1", null, NotificationGroup.Trip, CancellationToken.None);

        db.Notifications.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Awa is on the way", "Awa est en route")]
    [InlineData("Enjoy your ride to Kaloum. A waiting charge of 1,000 GNF was added after the free wait.",
        "Bon trajet vers Kaloum. Des frais d'attente de 1,000 GNF ont été ajoutés.")]
    [InlineData("Please pay 14,657 GNF in cash to your driver.", "Veuillez payer 14,657 GNF en espèces à votre chauffeur.")]
    [InlineData("2 seat(s) booked · Kaloum → Madina at 08:30", "2 place(s) réservée(s) · Kaloum → Madina à 08:30")]
    [InlineData("50,000 GNF is now in your wallet", "50,000 GNF sont dans votre portefeuille")]
    [InlineData("Photo floue", "Photo floue")]
    public async Task French_FillsInNamesAndAmounts_AndLeavesStaffTextAlone(string english, string french)
    {
        using var db = DbContextFactory.Create();
        db.UserDevices.Add(Phone("u1", "fr", null));
        await db.SaveChangesAsync();

        var (note, _) = await Notices.KeepAsync(db, "u1", "Trip started", english, "x", null,
            NotificationGroup.Trip, CancellationToken.None);

        note.Body.Should().Be(french);
    }

    [Fact]
    public async Task Broadcast_ReachesActiveRidersOnly()
    {
        using var db = DbContextFactory.Create();
        User Person(UserRole role, UserStatus status) => new()
            { FirstName = "A", LastName = "B", Phone = Guid.NewGuid().ToString()[..12], Role = role, Status = status };
        var rider = Person(UserRole.Rider, UserStatus.Active);
        db.Users.AddRange(rider, Person(UserRole.Rider, UserStatus.Suspended), Person(UserRole.Driver, UserStatus.Active));
        await db.SaveChangesAsync();

        await Notices.KeepBroadcastAsync(db,
            new Broadcast { Audience = "all_riders", Channel = "push", Title = "20% off", Body = "ZEN20" }, CancellationToken.None);

        var kept = db.Notifications.Single();
        (kept.UserId, kept.Group).Should().Be((rider.Id, NotificationGroup.Promo));
    }
}
