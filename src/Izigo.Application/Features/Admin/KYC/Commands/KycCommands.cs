using Izigo.Application.Common.Helpers;
using Izigo.Application.Common.Interfaces;
using Izigo.Application.Features.Driver.Helpers;
using Izigo.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Features.Admin.Kyc.Commands;

public record KycCommandResult(bool Success, string? ErrorCode);

// ── Shared step helper ────────────────────────────────────────────────────────

file static class StepHelper
{
    internal static OnboardingStepStatus GetStepStatus(Domain.Entities.DriverOnboarding o, string step) =>
        step.ToLower() switch
        {
            "personal"  => o.PersonalStatus,
            "identity"  => o.IdentityStatus,
            "license"   => o.LicenseStatus,
            "vehicle"   => o.VehicleStatus,
            "insurance" => o.InsuranceStatus,
            "guarantor" => o.GuarantorStatus,
            "payout"    => o.PayoutStatus,
            "selfie"    => o.SelfieStatus,
            _           => throw new ArgumentException($"Unknown step: {step}")
        };

    internal static void SetStepStatus(Domain.Entities.DriverOnboarding o,
        string step, OnboardingStepStatus status, string? reason = null)
    {
        switch (step.ToLower())
        {
            case "personal":   o.PersonalStatus   = status; o.PersonalRejectionReason   = reason; break;
            case "identity":   o.IdentityStatus   = status; o.IdentityRejectionReason   = reason; break;
            case "license":    o.LicenseStatus    = status; o.LicenseRejectionReason    = reason; break;
            case "vehicle":    o.VehicleStatus    = status; o.VehicleRejectionReason    = reason; break;
            case "insurance":  o.InsuranceStatus  = status; o.InsuranceRejectionReason  = reason; break;
            case "guarantor":  o.GuarantorStatus  = status; o.GuarantorRejectionReason  = reason; break;
            case "payout":     o.PayoutStatus     = status; o.PayoutRejectionReason     = reason; break;
            case "selfie":     o.SelfieStatus     = status; break;
        }
    }

    internal static bool AllStepsApproved(Domain.Entities.DriverOnboarding o) =>
        o.PersonalStatus   == OnboardingStepStatus.Approved &&
        o.IdentityStatus   == OnboardingStepStatus.Approved &&
        o.LicenseStatus    == OnboardingStepStatus.Approved &&
        o.VehicleStatus    == OnboardingStepStatus.Approved &&
        o.InsuranceStatus  == OnboardingStepStatus.Approved &&
        o.GuarantorStatus  == OnboardingStepStatus.Approved &&
        o.PayoutStatus     == OnboardingStepStatus.Approved &&
        o.SelfieStatus     == OnboardingStepStatus.Approved;

    internal static string[] UnapprovedSteps(Domain.Entities.DriverOnboarding o)
    {
        var unapproved = new List<string>();
        if (o.PersonalStatus   != OnboardingStepStatus.Approved) unapproved.Add("personal");
        if (o.IdentityStatus   != OnboardingStepStatus.Approved) unapproved.Add("identity");
        if (o.LicenseStatus    != OnboardingStepStatus.Approved) unapproved.Add("license");
        if (o.VehicleStatus    != OnboardingStepStatus.Approved) unapproved.Add("vehicle");
        if (o.InsuranceStatus  != OnboardingStepStatus.Approved) unapproved.Add("insurance");
        if (o.GuarantorStatus  != OnboardingStepStatus.Approved) unapproved.Add("guarantor");
        if (o.PayoutStatus     != OnboardingStepStatus.Approved) unapproved.Add("payout");
        if (o.SelfieStatus     != OnboardingStepStatus.Approved) unapproved.Add("selfie");
        return [.. unapproved];
    }
}

// ── Papers ────────────────────────────────────────────────────────────────────
// Approving a step approves the papers sent with it. Without this they stay "submitted"
// for ever, and nobody is told when an approved driver's papers run out.

internal static class DriverPapers
{
    private static DocumentType[] For(string? step) => step switch
    {
        null        => Enum.GetValues<DocumentType>(),
        "identity"  => [DocumentType.GovernmentId],
        "license"   => [DocumentType.DriversLicense],
        "vehicle"   => [DocumentType.VehicleRegistration, DocumentType.VehiclePhoto],
        "insurance" => [DocumentType.Insurance],
        "guarantor" => [DocumentType.GuarantorId],
        "selfie"    => [DocumentType.Selfie],
        _           => []
    };

    public static async Task ApproveAsync(IApplicationDbContext db, string[] ownerIds, string? step, string staffId, CancellationToken ct)
    {
        var types = For(step?.ToLowerInvariant());
        if (types.Length == 0) return;
        var docs = await db.DriverDocuments
            .Where(d => ownerIds.Contains(d.DriverId) && types.Contains(d.Type) && d.Status == OnboardingStepStatus.Submitted)
            .ToListAsync(ct);
        foreach (var d in docs)
        {
            d.Status            = OnboardingStepStatus.Approved;
            d.ReviewedByStaffId = staffId;
            d.ReviewedAt        = DateTime.UtcNow;
        }
    }
}

// ── Review claims ─────────────────────────────────────────────────────────────
// One reviewer works an application at a time. A claim is refreshed by every action
// and lapses after ClaimTtl without one, so an abandoned review does not lock it.

public static class KycClaim
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    public static bool IsActive(Domain.Entities.DriverOnboarding o, DateTime now) =>
        o.AssignedReviewerStaffId is not null && o.AssignedAt is not null && o.AssignedAt.Value + Ttl > now;

    public static bool HeldByOther(Domain.Entities.DriverOnboarding o, string staffId, DateTime now) =>
        IsActive(o, now) && o.AssignedReviewerStaffId != staffId;

    internal static void Take(Domain.Entities.DriverOnboarding o, string staffId, DateTime now)
    {
        o.AssignedReviewerStaffId = staffId;
        o.AssignedAt              = now;
    }

    internal static void Clear(Domain.Entities.DriverOnboarding o)
    {
        o.AssignedReviewerStaffId = null;
        o.AssignedAt              = null;
    }
}

// ── POST /admin/kyc/{driver_id}/steps/{step}/approve ─────────────────────────
// Permission: kyc.approve

public record ApproveKycStepCommand(string DriverId, string Step,
    string StaffId, string StaffName) : IRequest<KycCommandResult>;

public class ApproveKycStepHandler(IApplicationDbContext db, IAuditService audit, IRealtimeService realtime)
    : IRequestHandler<ApproveKycStepCommand, KycCommandResult>
{
    public async Task<KycCommandResult> Handle(ApproveKycStepCommand cmd, CancellationToken ct)
    {
        var driver = await KycDriverLookup.FindDriverAsync(db, cmd.DriverId, ct);
        var onboarding = await KycDriverLookup.FindOnboardingAsync(
            db, KycDriverLookup.OwnerIds(driver, cmd.DriverId), ct);
        if (onboarding is null) return new(false, "APPLICATION_NOT_FOUND");

        OnboardingStepStatus before;
        try { before = StepHelper.GetStepStatus(onboarding, cmd.Step); }
        catch (ArgumentException) { return new(false, "INVALID_STEP"); }

        var now = DateTime.UtcNow;
        if (KycClaim.HeldByOther(onboarding, cmd.StaffId, now)) return new(false, "CLAIMED_BY_OTHER");
        KycClaim.Take(onboarding, cmd.StaffId, now);

        StepHelper.SetStepStatus(onboarding, cmd.Step, OnboardingStepStatus.Approved);
        await DriverPapers.ApproveAsync(db, KycDriverLookup.OwnerIds(driver, cmd.DriverId), cmd.Step, cmd.StaffId, ct);

        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.KycStepApprove,
            "DriverOnboarding", cmd.DriverId, reason: $"Step {cmd.Step} approved",
            before: new { Step = cmd.Step, Status = before.ToString() },
            after: new { Step = cmd.Step, Status = "Approved" }, ct: ct);
        await db.SaveChangesAsync(ct);
        await KycNotify.InvalidateAdminQueueAsync(db, realtime, driver?.UserId ?? cmd.DriverId, ct);
        return new(true, null);
    }
}

// ── POST /admin/kyc/{driver_id}/steps/{step}/reject ──────────────────────────
// reason (required, display-ready) — pushes kyc.status_changed, re-opens just that step

public record RejectKycStepCommand(string DriverId, string Step, string Reason,
    string StaffId, string StaffName) : IRequest<KycCommandResult>;

public class RejectKycStepHandler(IApplicationDbContext db, IAuditService audit,
    IRealtimeService realtime, IPushService push) : IRequestHandler<RejectKycStepCommand, KycCommandResult>
{
    public async Task<KycCommandResult> Handle(RejectKycStepCommand cmd, CancellationToken ct)
    {
        var driver = await KycDriverLookup.FindDriverAsync(db, cmd.DriverId, ct);
        var onboarding = await KycDriverLookup.FindOnboardingAsync(
            db, KycDriverLookup.OwnerIds(driver, cmd.DriverId), ct);
        if (onboarding is null) return new(false, "APPLICATION_NOT_FOUND");

        OnboardingStepStatus before;
        try { before = StepHelper.GetStepStatus(onboarding, cmd.Step); }
        catch (ArgumentException) { return new(false, "INVALID_STEP"); }

        var now = DateTime.UtcNow;
        if (KycClaim.HeldByOther(onboarding, cmd.StaffId, now)) return new(false, "CLAIMED_BY_OTHER");
        KycClaim.Take(onboarding, cmd.StaffId, now);

        // reason string is what the driver app displays
        StepHelper.SetStepStatus(onboarding, cmd.Step, OnboardingStepStatus.Rejected, cmd.Reason);

        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.KycStepReject,
            "DriverOnboarding", cmd.DriverId, cmd.Reason,
            before: new { Step = cmd.Step, Status = before.ToString() },
            after: new { Step = cmd.Step, Status = "Rejected", Reason = cmd.Reason }, ct: ct);
        await db.SaveChangesAsync(ct);

        var userId = driver?.UserId ?? cmd.DriverId;
        await KycNotify.NotifyDriverKycStatusAsync(
            db, realtime, push, userId,
            status: "rejected",
            step: cmd.Step,
            reason: cmd.Reason,
            rejectedSteps: [cmd.Step],
            pushTitle: "Document needs attention",
            pushBody: cmd.Reason,
            ct);
        await KycNotify.InvalidateAdminQueueAsync(db, realtime, userId, ct);

        return new(true, null);
    }
}

// ── POST /admin/kyc/{driver_id}/approve ──────────────────────────────────────
// 422 if any step not approved. Sets kyc_status=approved and lets driver go online.

public record ApproveKycApplicationCommand(string DriverId, string StaffId, string StaffName)
    : IRequest<KycCommandResult>;

public class ApproveKycApplicationHandler(IApplicationDbContext db, IAuditService audit,
    IRealtimeService realtime, IPushService push) : IRequestHandler<ApproveKycApplicationCommand, KycCommandResult>
{
    public async Task<KycCommandResult> Handle(ApproveKycApplicationCommand cmd, CancellationToken ct)
    {
        var driver = await KycDriverLookup.FindDriverAsync(db, cmd.DriverId, ct);
        var ownerIds = KycDriverLookup.OwnerIds(driver, cmd.DriverId);
        var onboarding = await KycDriverLookup.FindOnboardingAsync(db, ownerIds, ct);
        if (onboarding is null) return new(false, "APPLICATION_NOT_FOUND");
        if (KycClaim.HeldByOther(onboarding, cmd.StaffId, DateTime.UtcNow)) return new(false, "CLAIMED_BY_OTHER");

        // 422 if any step is not approved
        if (!StepHelper.AllStepsApproved(onboarding))
        {
            var unapproved = StepHelper.UnapprovedSteps(onboarding);
            return new(false, $"STEPS_NOT_APPROVED:{string.Join(",", unapproved)}");
        }

        if (driver is null) return new(false, "DRIVER_NOT_FOUND");

        var before = new { driver.KycStatus, driver.OnboardingComplete };
        driver.KycStatus          = KycStatus.Approved;
        driver.OnboardingComplete = true;
        onboarding.ReviewedAt     = DateTime.UtcNow;
        onboarding.ApplicationRejectionReason = null;
        KycClaim.Clear(onboarding);

        if (driver.VerticalsAllowed.Count == 0)
            driver.VerticalsAllowed = [Vertical.Ride, Vertical.CoRide, Vertical.Package];

        await DriverPapers.ApproveAsync(db, ownerIds, step: null, cmd.StaffId, ct);

        var vehicles = await db.Vehicles
            .Where(v => ownerIds.Contains(v.DriverId))
            .OrderByDescending(v => v.CreatedAt)
            .ToListAsync(ct);
        foreach (var v in vehicles) v.PendingReview = false;
        if (vehicles.Count > 0 && !vehicles.Any(v => v.IsActive))
            vehicles[0].IsActive = true;

        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.KycApprove,
            "DriverOnboarding", cmd.DriverId, reason: "Full application approved",
            before: before, after: new { KycStatus = "Approved", OnboardingComplete = true }, ct: ct);
        await db.SaveChangesAsync(ct);

        await KycNotify.NotifyDriverKycStatusAsync(
            db, realtime, push, driver.UserId,
            status: "approved",
            step: null,
            reason: null,
            rejectedSteps: null,
            pushTitle: "You're approved",
            pushBody: "Your documents were approved. You can go online and start earning.",
            ct);
        await KycNotify.InvalidateAdminQueueAsync(db, realtime, driver.UserId, ct);

        return new(true, null);
    }
}

// ── POST /admin/kyc/{driver_id}/reject ───────────────────────────────────────

public record RejectKycApplicationCommand(string DriverId, string Reason, bool Blocklist,
    string StaffId, string StaffName) : IRequest<KycCommandResult>;

public class RejectKycApplicationHandler(IApplicationDbContext db, IAuditService audit,
    IRealtimeService realtime, IPushService push) : IRequestHandler<RejectKycApplicationCommand, KycCommandResult>
{
    public async Task<KycCommandResult> Handle(RejectKycApplicationCommand cmd, CancellationToken ct)
    {
        var driver = await KycDriverLookup.FindDriverAsync(db, cmd.DriverId, ct);
        if (driver is null) return new(false, "DRIVER_NOT_FOUND");

        var onboarding = await KycDriverLookup.FindOnboardingAsync(
            db, KycDriverLookup.OwnerIds(driver, cmd.DriverId), ct);
        if (onboarding is not null && KycClaim.HeldByOther(onboarding, cmd.StaffId, DateTime.UtcNow))
            return new(false, "CLAIMED_BY_OTHER");

        var before = new { driver.KycStatus };
        driver.KycStatus = KycStatus.Rejected;

        // Re-open the application so the driver can fix it and resubmit. Their saved steps
        // are kept, so they can resubmit as-is; the reason stays visible in their app.
        if (onboarding is not null)
        {
            onboarding.SubmittedAt                = null;
            onboarding.ApplicationRejectionReason = cmd.Reason;
            KycClaim.Clear(onboarding);
        }

        if (cmd.Blocklist)
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == driver.UserId, ct);
            if (user is not null) user.Status = UserStatus.Blocked; // fraud blocklist
        }

        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.KycReject,
            "DriverOnboarding", cmd.DriverId, cmd.Reason,
            before, new { KycStatus = "Rejected", Blocklisted = cmd.Blocklist }, ct: ct);
        await db.SaveChangesAsync(ct);

        await KycNotify.NotifyDriverKycStatusAsync(
            db, realtime, push, driver.UserId,
            status: "rejected",
            step: null,
            reason: cmd.Reason,
            rejectedSteps: null,
            pushTitle: "Application not approved",
            pushBody: cmd.Reason,
            ct);
        await KycNotify.InvalidateAdminQueueAsync(db, realtime, driver.UserId, ct);

        return new(true, null);
    }
}

// ── POST /admin/kyc/{driver_id}/assign ───────────────────────────────────────
// Claim for review — stops two reviewers working the same file.

public record AssignKycReviewerCommand(string DriverId, string StaffId, string StaffName)
    : IRequest<KycCommandResult>;

public class AssignKycReviewerHandler(IApplicationDbContext db, IRealtimeService realtime)
    : IRequestHandler<AssignKycReviewerCommand, KycCommandResult>
{
    // Claims are not decisions, so they are not written to the audit log; every approve
    // and reject made under the claim is.
    public async Task<KycCommandResult> Handle(AssignKycReviewerCommand cmd, CancellationToken ct)
    {
        var driver = await KycDriverLookup.FindDriverAsync(db, cmd.DriverId, ct);
        var onboarding = await KycDriverLookup.FindOnboardingAsync(
            db, KycDriverLookup.OwnerIds(driver, cmd.DriverId), ct);
        if (onboarding is null) return new(false, "APPLICATION_NOT_FOUND");

        var now = DateTime.UtcNow;
        if (KycClaim.HeldByOther(onboarding, cmd.StaffId, now))
            return new(false, "ALREADY_ASSIGNED");

        KycClaim.Take(onboarding, cmd.StaffId, now);
        await db.SaveChangesAsync(ct);
        await KycNotify.InvalidateAdminQueueAsync(db, realtime, driver?.UserId ?? cmd.DriverId, ct);
        return new(true, null);
    }
}

// ── POST /admin/kyc/{driver_id}/release ──────────────────────────────────────
// Gives up this reviewer's claim, e.g. when they close the application.

public record ReleaseKycReviewerCommand(string DriverId, string StaffId) : IRequest<KycCommandResult>;

public class ReleaseKycReviewerHandler(IApplicationDbContext db, IRealtimeService realtime)
    : IRequestHandler<ReleaseKycReviewerCommand, KycCommandResult>
{
    public async Task<KycCommandResult> Handle(ReleaseKycReviewerCommand cmd, CancellationToken ct)
    {
        var driver = await KycDriverLookup.FindDriverAsync(db, cmd.DriverId, ct);
        var onboarding = await KycDriverLookup.FindOnboardingAsync(
            db, KycDriverLookup.OwnerIds(driver, cmd.DriverId), ct);
        if (onboarding is null) return new(false, "APPLICATION_NOT_FOUND");

        // Only the holder can release; anyone else's request is a no-op.
        if (onboarding.AssignedReviewerStaffId != cmd.StaffId) return new(true, null);

        KycClaim.Clear(onboarding);
        await db.SaveChangesAsync(ct);
        await KycNotify.InvalidateAdminQueueAsync(db, realtime, driver?.UserId ?? cmd.DriverId, ct);
        return new(true, null);
    }
}

// ── POST /admin/documents/{id}/review ────────────────────────────────────────
// Approve a renewal document: decision, reason?, expires_at

public record ReviewDocumentCommand(string DocId, string Decision, string? Reason,
    DateTime? ExpiresAt, string StaffId, string StaffName) : IRequest<KycCommandResult>;

public class ReviewDocumentHandler(IApplicationDbContext db, IAuditService audit, IPushService push)
    : IRequestHandler<ReviewDocumentCommand, KycCommandResult>
{
    public async Task<KycCommandResult> Handle(ReviewDocumentCommand cmd, CancellationToken ct)
    {
        var doc = await db.DriverDocuments.FirstOrDefaultAsync(d => d.Id == cmd.DocId, ct);
        if (doc is null) return new(false, "DOCUMENT_NOT_FOUND");

        var approve = cmd.Decision == "approve";
        if (!approve && cmd.Decision != "reject") return new(false, "INVALID_DECISION");
        // The driver reads the reason in their app.
        if (!approve && string.IsNullOrWhiteSpace(cmd.Reason)) return new(false, "REASON_REQUIRED");
        // A paper that has already run out cannot be approved as it is.
        var expiry = cmd.ExpiresAt ?? doc.ExpiresAt;
        if (approve && expiry <= DateTime.UtcNow) return new(false, "EXPIRY_IN_PAST");

        var before = new { doc.Status, doc.ExpiresAt };

        doc.Status           = approve ? OnboardingStepStatus.Approved : OnboardingStepStatus.Rejected;
        doc.RejectionReason  = approve ? null : cmd.Reason;
        doc.ReviewedByStaffId = cmd.StaffId;
        doc.ReviewedAt       = DateTime.UtcNow;

        if (approve) doc.ExpiresAt = expiry;

        var driver = await KycDriverLookup.FindDriverAsync(db, doc.DriverId, ct);
        await Notices.SendAsync(db, push, driver?.UserId ?? doc.DriverId,
            approve ? "Document approved" : "Document needs attention",
            approve ? "The new document you sent is approved." : cmd.Reason!,
            "kyc.document_reviewed", doc.Id, null, NotificationGroup.System, ct);

        await audit.RecordAsync(cmd.StaffId, cmd.StaffName, AuditAction.DocumentReview,
            "DriverDocument", cmd.DocId, cmd.Reason,
            before, new { Status = doc.Status.ToString(), doc.ExpiresAt }, ct: ct);
        await db.SaveChangesAsync(ct);
        return new(true, null);
    }
}
