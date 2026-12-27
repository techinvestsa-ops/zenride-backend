using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Chat.Dtos;
using Izigo.Application.Features.Chat.Helpers;
using Izigo.Application.Features.Chat.Queries;
using Izigo.Application.Features.Realtime.Dtos;
using Izigo.Domain.Common;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Chat.Commands;

// ── POST /conversations/trip/{tripId} — get or create ────────────────────────

public record GetOrCreateTripConversationCommand(string UserId, string TripId)
    : IRequest<ConversationDto>;

public class GetOrCreateTripConversationHandler(IApplicationDbContext db)
    : IRequestHandler<GetOrCreateTripConversationCommand, ConversationDto>
{
    public async Task<ConversationDto> Handle(GetOrCreateTripConversationCommand cmd, CancellationToken ct)
    {
        var trip = await db.Trips
            .Include(t => t.Conversation)
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId &&
                (t.RiderId == cmd.UserId || t.DriverId == cmd.UserId), ct);
        // The apps open a co-ride chat with the seat's booking id.
        if (trip is null) return await ForBookingAsync(cmd, ct);

        if (trip.Conversation != null)
        {
            var existing = trip.Conversation;
            return new ConversationDto(existing.Id, existing.Kind.ToString().ToLower(),
                existing.TripId, trip.Code, Counterpart: null, 0, null,
                existing.IsClosed, existing.CreatedAt);
        }

        var conv = new Conversation
        {
            Kind   = ConversationKind.Trip,
            TripId = trip.Id,
        };
        db.Conversations.Add(conv);
        await db.SaveChangesAsync(ct);

        return new ConversationDto(conv.Id, "trip", trip.Id, trip.Code,
            Counterpart: null, 0, null, false, conv.CreatedAt);
    }

    private async Task<ConversationDto> ForBookingAsync(GetOrCreateTripConversationCommand cmd, CancellationToken ct)
    {
        var isParty = await db.CoRideBookings.AnyAsync(b => b.Id == cmd.TripId &&
            (b.RiderId == cmd.UserId || b.Listing.DriverId == cmd.UserId), ct);
        if (!isParty) throw new KeyNotFoundException("Trip not found or access denied.");

        var conv = await db.Conversations.FirstOrDefaultAsync(c => c.CoRideBookingId == cmd.TripId, ct);
        if (conv is null)
        {
            conv = new Conversation { Kind = ConversationKind.Trip, CoRideBookingId = cmd.TripId };
            db.Conversations.Add(conv);
            await db.SaveChangesAsync(ct);
        }
        return new ConversationDto(conv.Id, "trip", cmd.TripId, TripCode: null,
            Counterpart: null, 0, null, conv.IsClosed, conv.CreatedAt);
    }
}

// ── POST /conversations/{id}/messages ────────────────────────────────────────

public record SendMessageCommand(string SenderId, string SenderRole, string ConversationId, SendMessageRequest Request)
    : IRequest<MessageDto>;

public class SendMessageHandler(IApplicationDbContext db, IRealtimeService realtime, IPushService push)
    : IRequestHandler<SendMessageCommand, MessageDto>
{
    public async Task<MessageDto> Handle(SendMessageCommand cmd, CancellationToken ct)
    {
        var req = cmd.Request;

        var (conv, parties) = await ChatParties.RequireAsync(db, cmd.ConversationId, cmd.SenderId, ct);
        var senderRole = parties.RoleOf(cmd.SenderId);

        if (!Enum.TryParse<MessageType>(req.Type, true, out var msgType))
            throw new ArgumentException("VALIDATION_ERROR: Invalid message type.");

        // Deduplicate on LocalId (client-side idempotency)
        if (req.LocalId != null)
        {
            var dup = await db.Messages
                .FirstOrDefaultAsync(m => m.LocalId == req.LocalId &&
                                          m.ConversationId == cmd.ConversationId, ct);
            if (dup != null) return GetConversationsHandler.MapMessage(dup);
        }

        var message = new Message
        {
            ConversationId = cmd.ConversationId,
            SenderId       = cmd.SenderId,
            SenderRole     = senderRole,
            Type           = msgType,
            Body           = req.Body,
            MediaUrl       = req.MediaUrl,
            DurationS      = req.DurationS,
            LocalId        = req.LocalId,
        };

        db.Messages.Add(message);
        await db.SaveChangesAsync(ct);

        var dto = GetConversationsHandler.MapMessage(message);

        var msgEvent = new ChatMessageEvent(cmd.ConversationId, new ChatMessageInfo(
            dto.Id, dto.SenderId, dto.SenderRole, dto.Type, dto.Body, dto.MediaUrl,
            dto.DurationS, dto.LocalId, dto.IsRead, dto.SentAt), parties.SubjectId);

        // chat.message → presence-trip channel (both parties see it in real-time)
        // Also push to the recipient's private channel in case they're not in the trip room.
        // Co-ride seats have no room, so the private channel is their only route.
        if (conv.TripId != null)
            await realtime.PublishToTripAsync(conv.TripId, "chat.message", msgEvent, ct);

        var recipientId = senderRole == "driver" ? parties.RiderId : parties.DriverId;
        if (recipientId != null)
        {
            if (senderRole == "driver")
                await realtime.PublishToUserAsync(recipientId, "chat.message", msgEvent, ct);
            else
                await realtime.PublishToDriverAsync(recipientId, "chat.message", msgEvent, ct);

            // A push too, so the message reaches a recipient whose app is closed
            // or in the background, where realtime events do not arrive.
            await PushChatAsync(recipientId, cmd.SenderId, parties.SubjectId, req.Body, ct);
        }

        return dto;
    }

    private async Task PushChatAsync(
        string recipientId, string senderId, string tripId, string? body, CancellationToken ct)
    {
        var token = await db.UserDevices
            .Where(d => d.UserId == recipientId && d.FcmToken != null)
            .OrderByDescending(d => d.UpdatedAt)
            .Select(d => d.FcmToken!)
            .FirstOrDefaultAsync(ct);
        if (token == null) return;

        var sender = await db.Users
            .Where(u => u.Id == senderId)
            .Select(u => u.FirstName)
            .FirstOrDefaultAsync(ct);
        var preview = string.IsNullOrWhiteSpace(body) ? "Sent you a message" : body.Trim();
        if (preview.Length > 120) preview = preview[..117] + "…";

        await push.SendAsync(token,
            string.IsNullOrWhiteSpace(sender) ? "New message" : sender,
            preview,
            type:         "chat.message",
            entityId:     tripId,
            deepLink:     $"izigo://chat/{tripId}",
            highPriority: true,
            ct:           ct);
    }
}

// ── POST /conversations/{id}/read ────────────────────────────────────────────

public record MarkConversationReadCommand(string UserId, string ConversationId) : IRequest;

public class MarkConversationReadHandler(IApplicationDbContext db)
    : IRequestHandler<MarkConversationReadCommand>
{
    public async Task Handle(MarkConversationReadCommand cmd, CancellationToken ct)
    {
        await ChatParties.RequireAsync(db, cmd.ConversationId, cmd.UserId, ct);
        var now = DateTime.UtcNow;
        await db.Messages
            .Where(m => m.ConversationId == cmd.ConversationId &&
                        m.SenderId != cmd.UserId &&
                        m.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ReadAt, now), ct);
    }
}

// ── POST /calls/mask ──────────────────────────────────────────────────────────

public record InitiateMaskedCallCommand(string UserId, string TripId) : IRequest<MaskedCallDto>;

public class InitiateMaskedCallHandler(IApplicationDbContext db)
    : IRequestHandler<InitiateMaskedCallCommand, MaskedCallDto>
{
    public async Task<MaskedCallDto> Handle(InitiateMaskedCallCommand cmd, CancellationToken ct)
    {
        _ = await db.Trips
            .FirstOrDefaultAsync(t => t.Id == cmd.TripId &&
                (t.RiderId == cmd.UserId || t.DriverId == cmd.UserId), ct)
            ?? throw new KeyNotFoundException("Trip not found or access denied.");

        // Needs a number-masking provider (Twilio, Africa's Talking). Until one is
        // connected, say so: a placeholder number would be dialled for real.
        throw new InvalidOperationException(
            "CONFLICT: Calls are not available yet. Please use the in-app chat.");
    }
}
