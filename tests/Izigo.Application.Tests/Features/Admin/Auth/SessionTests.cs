using FluentAssertions;
using Izigo.Application.Common.Settings;
using Izigo.Application.Features.Admin.Auth.Commands;
using Izigo.Application.Features.Admin.Auth.Queries;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using System.IdentityModel.Tokens.Jwt;
using Xunit;

namespace Izigo.Application.Tests.Features.Admin.Auth;

/// Signing out used to leave the session open, because no token said which session it was.
public class SessionTests
{
    [Fact]
    public void The_token_names_its_session()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = new string('k', 64), ["Jwt:SecretKey"] = new string('k', 64), ["Jwt:Key"] = new string('k', 64),
            ["Jwt:Issuer"] = "i", ["Jwt:Audience"] = "a", ["Jwt:AdminAudience"] = "b",
        }).Build();
        var jwt = new TokenService(config).GenerateAdminAccessToken(new Domain.Entities.Staff { Email = "a@b", RoleKey = "admin" }, "s1");
        new JwtSecurityTokenHandler().ReadJwtToken(jwt).Claims.Should().Contain(c => c.Type == "session_token" && c.Value == "s1");
    }

    [Fact]
    public async Task Signing_out_ends_this_session_and_signing_out_elsewhere_spares_it()
    {
        using var db = DbContextFactory.Create();
        foreach (var s in new[] { "here", "phone", "home" })
            db.StaffRefreshTokens.Add(new StaffRefreshToken { StaffId = "stf", Token = s, SessionToken = s, ExpiresAt = DateTime.UtcNow.AddHours(1), DeviceInfo = s });
        await db.SaveChangesAsync();
        async Task<string[]> Open() => (await new GetMySessionsHandler(db).Handle(new("stf", "here"), default))
            .Select(x => x.SessionToken + (x.IsCurrent ? "*" : "")).Order().ToArray();

        (await Open()).Should().Equal("here*", "home", "phone");
        await new AdminLogoutHandler(db, FakeServices.Audit()).Handle(new("stf", "phone"), default);
        (await Open()).Should().Equal("here*", "home");
        await new RevokeOtherSessionsHandler(db).Handle(new("stf", "here"), default);
        (await Open()).Should().Equal("here*");
    }
}
