using Izigo.Application.Common.Interfaces;
using Izigo.Application.Common.Validators;
using Izigo.Application.Features.Profile.Dtos;
using Izigo.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Profile.Commands;

// ── Add ───────────────────────────────────────────────────────────────────────

public record AddEmergencyContactCommand(
    string UserId,
    string Name,
    string Phone,
    string? Relationship,
    bool NotifyOnTripStart
) : IRequest<EmergencyContactDto>;

public class AddEmergencyContactHandler(IApplicationDbContext db)
    : IRequestHandler<AddEmergencyContactCommand, EmergencyContactDto>
{
    private const int MaxContacts = 5;

    public async Task<EmergencyContactDto> Handle(AddEmergencyContactCommand req, CancellationToken ct)
    {
        PhoneValidator.Validate(req.Phone, "phone");
        var phone = req.Phone.Trim();

        // The same person twice would get two links to every trip: keep one entry.
        var known = await db.EmergencyContacts.FirstOrDefaultAsync(e => e.UserId == req.UserId && e.Phone == phone, ct);
        if (known is not null)
        {
            known.Name = req.Name.Trim();
            known.Relationship = req.Relationship?.Trim() ?? known.Relationship;
            known.NotifyOnTripStart = req.NotifyOnTripStart;
            await db.SaveChangesAsync(ct);
            return new EmergencyContactDto(known.Id, known.Name, known.Phone, known.Relationship, known.NotifyOnTripStart);
        }

        var count = await db.EmergencyContacts.CountAsync(e => e.UserId == req.UserId, ct);
        if (count >= MaxContacts)
            throw new InvalidOperationException($"CONFLICT: Maximum {MaxContacts} emergency contacts allowed.");

        var contact = new EmergencyContact
        {
            UserId = req.UserId,
            Name = req.Name.Trim(),
            Phone = phone,
            Relationship = req.Relationship?.Trim(),
            NotifyOnTripStart = req.NotifyOnTripStart
        };

        db.EmergencyContacts.Add(contact);
        await db.SaveChangesAsync(ct);

        return new EmergencyContactDto(contact.Id, contact.Name, contact.Phone,
            contact.Relationship, contact.NotifyOnTripStart);
    }
}

// ── Edit ──────────────────────────────────────────────────────────────────────

public record UpdateEmergencyContactCommand(string UserId, string ContactId, UpdateEmergencyContactRequest Request)
    : IRequest<EmergencyContactDto>;

public class UpdateEmergencyContactHandler(IApplicationDbContext db)
    : IRequestHandler<UpdateEmergencyContactCommand, EmergencyContactDto>
{
    public async Task<EmergencyContactDto> Handle(UpdateEmergencyContactCommand req, CancellationToken ct)
    {
        var contact = await db.EmergencyContacts
            .FirstOrDefaultAsync(e => e.Id == req.ContactId && e.UserId == req.UserId, ct)
            ?? throw new KeyNotFoundException("Emergency contact not found.");
        var r = req.Request;
        if (r.Phone is not null)
        {
            PhoneValidator.Validate(r.Phone.Trim(), "phone");
            var phone = r.Phone.Trim();
            if (await db.EmergencyContacts.AnyAsync(e => e.UserId == req.UserId && e.Id != contact.Id && e.Phone == phone, ct))
                throw new InvalidOperationException("CONFLICT: You already have a contact with this number.");
            contact.Phone = phone;
        }
        if (!string.IsNullOrWhiteSpace(r.Name)) contact.Name = r.Name.Trim();
        if (r.Relationship is not null) contact.Relationship = r.Relationship.Trim();
        contact.NotifyOnTripStart = r.NotifyOnTripStart ?? contact.NotifyOnTripStart;
        await db.SaveChangesAsync(ct);
        return new EmergencyContactDto(contact.Id, contact.Name, contact.Phone,
            contact.Relationship, contact.NotifyOnTripStart);
    }
}

// ── Delete ────────────────────────────────────────────────────────────────────

public record DeleteEmergencyContactCommand(string UserId, string ContactId) : IRequest;

public class DeleteEmergencyContactHandler(IApplicationDbContext db)
    : IRequestHandler<DeleteEmergencyContactCommand>
{
    public async Task Handle(DeleteEmergencyContactCommand req, CancellationToken ct)
    {
        var contact = await db.EmergencyContacts
            .FirstOrDefaultAsync(e => e.Id == req.ContactId && e.UserId == req.UserId, ct)
            ?? throw new KeyNotFoundException("Emergency contact not found.");

        db.EmergencyContacts.Remove(contact);
        await db.SaveChangesAsync(ct);
    }
}
