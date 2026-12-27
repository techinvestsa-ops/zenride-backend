using Izigo.Domain.Enums;

namespace Izigo.Application.Common.Helpers;

/// <summary>
/// How a trip can be paid: cash to the driver, or the rider's wallet.
/// Mobile money and cards top the wallet up; nothing charges them when a trip
/// ends, so accepting them here credited the driver for money never collected.
/// </summary>
public static class TripPayments
{
    public static PaymentMethod Parse(string? value)
    {
        if (!Enum.TryParse<PaymentMethod>((value ?? "").Replace("_", ""), true, out var method))
            throw new ArgumentException("VALIDATION_ERROR: Invalid payment method.");
        if (method is not (PaymentMethod.Cash or PaymentMethod.Wallet))
            throw new ArgumentException(
                "VALIDATION_ERROR: Pay with cash or your wallet. You can top up your wallet with mobile money or a card.");
        return method;
    }
}
