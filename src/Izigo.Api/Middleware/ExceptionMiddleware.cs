using System.Net;
using System.Text.Json;
using Izigo.Application.Common.Exceptions;
using Izigo.Application.Common.Models;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Api.Middleware;

public class ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path);
            await HandleExceptionAsync(context, ex);
        }
    }

    private static Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var (status, code, message) = exception switch
        {
            UnauthorizedAccessException => (HttpStatusCode.Unauthorized, "UNAUTHORIZED", exception.Message),
            KeyNotFoundException => (HttpStatusCode.NotFound, "NOT_FOUND", exception.Message),
            InvalidOperationException e when e.Message.StartsWith("CONFLICT:") =>
                (HttpStatusCode.Conflict, "CONFLICT", e.Message[9..].TrimStart()),
            InvalidOperationException e when e.Message.StartsWith("FORBIDDEN:") =>
                (HttpStatusCode.Forbidden, "FORBIDDEN", e.Message[10..].TrimStart()),
            ArgumentException e => (HttpStatusCode.UnprocessableEntity, "VALIDATION_ERROR", e.Message),
            MapsUnavailableException e => (HttpStatusCode.ServiceUnavailable, "MAPS_UNAVAILABLE", e.Message),
            SmsUnavailableException e => (HttpStatusCode.ServiceUnavailable, "SMS_UNAVAILABLE", e.Message),
            PaymentUnavailableException e => (HttpStatusCode.ServiceUnavailable, "PAYMENT_UNAVAILABLE", e.Message),
            DbUpdateConcurrencyException => (HttpStatusCode.Conflict, "CONFLICT",
                "This was just updated by someone else. Please try again."),
            _ => (HttpStatusCode.InternalServerError, "SERVER_ERROR", "An unexpected error occurred.")
        };

        var response = ApiResponse.Fail(code, message);
        context.Response.ContentType = "application/json";
        context.Response.StatusCode = (int)status;
        return context.Response.WriteAsync(JsonSerializer.Serialize(response, JsonOptions));
    }
}
