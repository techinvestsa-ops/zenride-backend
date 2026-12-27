namespace Izigo.Application.Common.Exceptions;

/// <summary>Raised when a payment gateway is not configured, refuses a payment, or cannot be reached.</summary>
public sealed class PaymentUnavailableException : InvalidOperationException
{
    public PaymentUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}
