using System.Security.Cryptography;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Sharing.Dtos;
using Izigo.Domain.Entities;

namespace Izigo.Application.Features.Sharing.Helpers;

public static class ShareLinks
{
    /// <summary>128 random bits, so links cannot be guessed or counted through.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>With a base ending in "#" the token stays in the browser and out of the website's logs.</summary>
    public static string Url(string baseUrl, string token) =>
        baseUrl.EndsWith('#') || baseUrl.EndsWith('/') ? baseUrl + token : $"{baseUrl}/{token}";

    public static TripShareDto ToDto(TripShare s, string baseUrl) => new(
        s.Id, s.Kind, s.ContactId, s.Name, s.Phone, Url(baseUrl, s.Token), s.IsAutomatic, s.LinkTextedAt != null,
        s.FirstViewedAt, s.LastViewedAt, s.LastReply, s.LastReplyAt, s.CreatedAt);

    public static string FirstName(string? name) =>
        name?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
}

/// <summary>The text messages. Short, because each one costs money, and in the rider's language.</summary>
public static class ShareTexts
{
    public static string Link(bool fr, string type, string who, string url) => type == ShareSubject.PackageType
        ? fr ? $"ZenRide: {who} partage le suivi d'un colis avec vous: {url}"
             : $"ZenRide: {who} shared a package with you. Follow it: {url}"
        : fr ? $"ZenRide: {who} partage son trajet avec vous. Suivez-le en direct: {url}"
             : $"ZenRide: {who} shared a trip with you. Follow it live: {url}";

    public static string Passenger(bool fr, string booker, string driver, string car, string pin, string url) => fr
        ? $"ZenRide: {booker} vous a réservé une course. Chauffeur: {driver}, {car}. Code de départ: {pin}. Suivre: {url}"
        : $"ZenRide: {booker} booked you a ride. Driver: {driver}, {car}. Start code: {pin}. Follow: {url}";

    public static string Arrived(bool fr, string who, string place) => fr
        ? $"ZenRide: {who} est bien arrivé(e): {place}."
        : $"ZenRide: {who} arrived safely at {place}.";

    /// <summary>Sends and marks. A failed or impossible text is never marked as sent.</summary>
    public static async Task<bool> TrySendAsync(ISmsService sms, string? phone, string text, CancellationToken ct)
    {
        if (sms.NotSetUp || string.IsNullOrWhiteSpace(phone)) return false;
        try
        {
            await sms.SendAsync(phone, text, ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;   // the provider logs the reason
        }
    }
}
