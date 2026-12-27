using FluentAssertions;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Safety.Commands;
using Izigo.Application.Features.Safety.Dtos;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Izigo.Application.Tests.Features.Rides;

public class SosTests
{
    [Theory]
    [InlineData("", "117")]
    [InlineData("+224620000000", "+224620000000")]
    public async Task Sos_TextsTheContacts_AndReturnsTheLocalNumber(string configured, string expected)
    {
        using var db = DbContextFactory.Create();
        db.PlatformConfigs.Add(new PlatformConfig { Market = "ci", SosPhone = configured });
        db.EmergencyContacts.Add(new EmergencyContact { UserId = "r1", Name = "Sister", Phone = "+224621111111" });
        await db.SaveChangesAsync();
        var sms = new Mock<ISmsService>();
        // A provider failure must not lose the SOS.
        sms.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException());

        var result = await new TriggerSosHandler(db, FakeServices.Realtime(), sms.Object,
                NullLogger<TriggerSosHandler>.Instance)
            .Handle(new TriggerSosCommand("r1", new TriggerSosRequest("medical", "rider", 9.64, -13.57, null, null)), default);

        result.EmergencyNumber.Should().Be(expected);
        db.SosIncidents.Should().ContainSingle();
        sms.Verify(s => s.SendAsync("+224621111111", It.Is<string>(m => m.Contains("9.64,-13.57")),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
