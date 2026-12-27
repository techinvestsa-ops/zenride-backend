using Izigo.Application.Features.Auth.Dtos;
using MediatR;

namespace Izigo.Application.Features.Auth.Commands;

public record SocialLoginCommand(
    string Provider,
    string IdToken,
    string Role,
    DeviceDto Device
) : IRequest<object>; // returns AuthBundleDto or SocialPendingDto

/// <summary>
/// Refused until the id_token's signature is checked against the provider's
/// published keys. The earlier version read the email out of an unverified
/// token, so anyone could sign in as any user whose email they knew. Neither
/// app offers social sign-in.
/// </summary>
public class SocialLoginHandler : IRequestHandler<SocialLoginCommand, object>
{
    public Task<object> Handle(SocialLoginCommand req, CancellationToken ct) =>
        throw new ArgumentException(
            "VALIDATION_ERROR: Social sign-in is not available. Sign in with your phone number.");
}
