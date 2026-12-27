using FluentAssertions;
using Izigo.Application.Features.Auth.Commands;
using Izigo.Application.Tests.Helpers;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Xunit;

namespace Izigo.Application.Tests.Features.Auth;

public class PasswordResetGuessingTests
{
    [Fact]
    public async Task FiveWrongGuesses_LockTheCode_EvenForTheRightOne()
    {
        using var db = DbContextFactory.Create();
        db.Users.Add(new User { Phone = "+2250700000001", Role = UserRole.Rider });
        db.OtpRecords.Add(new OtpRecord
        {
            OtpToken = "tok", Identifier = "+2250700000001", Role = "rider",
            CodeHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("123456"u8)),
            ExpiresAt = DateTime.UtcNow.AddMinutes(10),
        });
        await db.SaveChangesAsync();
        Task Reset(string code) => new ResetPasswordHandler(db, FakeServices.Hasher())
            .Handle(new ResetPasswordCommand("tok", code, "newpassword", "newpassword"), default);

        for (var i = 0; i < 5; i++)
            await FluentActions.Awaiting(() => Reset("000000")).Should().ThrowAsync<ArgumentException>();

        await FluentActions.Awaiting(() => Reset("123456")).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*Too many*");
    }
}
