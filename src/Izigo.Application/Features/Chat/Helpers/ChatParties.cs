using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Chat.Helpers;

/// <summary>The rider and driver a conversation belongs to. SubjectId is the trip, or the co-ride booking.</summary>
internal sealed record ChatParties(string SubjectId, string RiderId, string? DriverId)
{
    public bool Has(string userId) => userId == RiderId || userId == DriverId;
    public string RoleOf(string userId) => userId == DriverId ? "driver" : "rider";

    /// <summary>
    /// Loads a conversation for one of its two people. Anyone else gets "not found",
    /// so knowing a conversation's id is not enough to read it or write in it.
    /// </summary>
    public static async Task<(Conversation Conversation, ChatParties Parties)> RequireAsync(
        IApplicationDbContext db, string conversationId, string userId, CancellationToken ct)
    {
        var conv = await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId, ct);
        var parties = conv is null ? null : await OfAsync(db, conv, ct);
        if (conv is null || parties is null || !parties.Has(userId))
            throw new KeyNotFoundException("Conversation not found.");
        return (conv, parties);
    }

    private static async Task<ChatParties?> OfAsync(IApplicationDbContext db, Conversation conv, CancellationToken ct)
    {
        if (conv.TripId is { } tripId)
            return await db.Trips.Where(t => t.Id == tripId)
                .Select(t => new ChatParties(t.Id, t.RiderId, t.DriverId)).FirstOrDefaultAsync(ct);
        if (conv.CoRideBookingId is { } bookingId)
            return await db.CoRideBookings.Where(b => b.Id == bookingId)
                .Select(b => new ChatParties(b.Id, b.RiderId, b.Listing.DriverId)).FirstOrDefaultAsync(ct);
        return null;
    }
}
