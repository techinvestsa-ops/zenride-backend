using System.Text.RegularExpressions;
using Izigo.Application.Common.Interfaces;
using Izigo.Domain.Entities;
using Izigo.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Izigo.Application.Common.Helpers;

/// <summary>
/// Tells one person something: keeps it on their notifications page and pushes it
/// to their phone, in the language that phone uses. Callers write the English.
/// </summary>
public static class Notices
{
    public static async Task SendAsync(
        IApplicationDbContext db, IPushService push, string userId,
        string title, string body, string type, string entityId, string? deepLink,
        NotificationGroup group, CancellationToken ct, bool highPriority = false)
    {
        var (note, token) = await KeepAsync(db, userId, title, body, type, deepLink, group, ct);
        await db.SaveChangesAsync(ct);

        if (token != null)
            await push.SendAsync(token, note.Title, note.Body, type, entityId, deepLink, highPriority: highPriority, ct: ct);
    }

    /// <summary>Adds the message without saving, so it lands in the same save as what it reports (money, mostly).</summary>
    public static async Task<(Notification Note, string? FcmToken)> KeepAsync(
        IApplicationDbContext db, string userId, string title, string body, string type, string? deepLink,
        NotificationGroup group, CancellationToken ct)
    {
        var device = await db.UserDevices
            .Where(d => d.UserId == userId)
            .OrderByDescending(d => d.FcmToken != null).ThenByDescending(d => d.UpdatedAt)
            .Select(d => new { d.FcmToken, d.Locale })
            .FirstOrDefaultAsync(ct);
        var language = device?.Locale
            ?? await db.Users.Where(u => u.Id == userId).Select(u => u.Language).FirstOrDefaultAsync(ct);

        if (language?.StartsWith("fr", StringComparison.OrdinalIgnoreCase) == true)
            (title, body) = (NoticesFr.Say(title), NoticesFr.Say(body));

        var note = new Notification
        {
            UserId = userId, Type = type, Title = title, Body = body, DeepLink = deepLink, Group = group,
        };
        db.Notifications.Add(note);
        return (note, device?.FcmToken);
    }

    /// <summary>Keeps an announcement on the page of everyone it was sent to, phone alerts on or off.</summary>
    public static async Task KeepBroadcastAsync(IApplicationDbContext db, Broadcast broadcast, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var drivers = db.DriverProfiles.Where(d => d.KycStatus == KycStatus.Approved);
        var riders  = db.Users.Where(u => u.Role == UserRole.Rider && u.Status == UserStatus.Active);
        var ids = broadcast.Audience switch
        {
            "all_riders"      => riders.Select(u => u.Id),
            "inactive_riders" => riders.Where(u => !db.Trips.Any(t => t.RiderId == u.Id && t.CreatedAt >= cutoff)).Select(u => u.Id),
            "all_drivers"     => drivers.Select(d => d.UserId),
            "online_drivers"  => drivers.Where(d => d.IsOnline).Select(d => d.UserId),
            _                 => null,
        };
        if (ids is null) return;

        foreach (var id in await ids.Distinct().ToListAsync(ct))
            db.Notifications.Add(new Notification
            {
                UserId = id, Type = "broadcast", Title = broadcast.Title, Body = broadcast.Body,
                DeepLink = broadcast.DeepLink, Group = NotificationGroup.Promo,
            });
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>French for the messages in <see cref="Notices"/>. Anything unknown (a reason typed by staff) is left alone.</summary>
internal static class NoticesFr
{
    public static string Say(string text)
    {
        if (Exact.TryGetValue(text, out var fr)) return fr;
        foreach (var (pattern, replacement) in Patterns)
            if (pattern.IsMatch(text)) return pattern.Replace(text, replacement);
        return text;
    }

    private static readonly Dictionary<string, string> Exact = new()
    {
        ["Are you OK?"] = "Tout va bien ?",
        ["The car has been stopped for a while. Tap to answer."] = "La voiture est arrêtée depuis un moment. Touchez pour répondre.",
        ["The car has left the planned route. Tap to answer."] = "La voiture a quitté l'itinéraire prévu. Touchez pour répondre.",
        ["Trip sharing stopped"] = "Partage du trajet arrêté",
        ["Our team stopped it for you. If you did not ask for this, contact support."] = "Notre équipe l'a arrêté pour vous. Si vous ne l'avez pas demandé, contactez l'assistance.",
        ["Someone following your trip"] = "Quelqu'un suit votre trajet",
        ["I see you"] = "Je te vois",
        ["Call me"] = "Appelle-moi",
        ["Have a safe trip"] = "Bonne route",
        ["Courier assigned"] = "Coursier trouvé",
        ["A courier is on the way to pick up your package"] = "Un coursier vient récupérer votre colis",
        ["Driver assigned"] = "Chauffeur trouvé",
        ["Your courier has arrived"] = "Votre coursier est arrivé",
        ["Give the courier your 4-digit pickup code with the package"] = "Donnez au coursier le colis et votre code de retrait à 4 chiffres",
        ["Driver has arrived"] = "Votre chauffeur est arrivé",
        ["Your driver is waiting — show your 4-digit code"] = "Il vous attend. Montrez votre code à 4 chiffres.",
        ["Trip started"] = "Course commencée",
        ["You've arrived"] = "Vous êtes arrivé",
        ["Trip completed"] = "Course terminée",
        ["Thank you for riding with ZenRide"] = "Merci d'avoir voyagé avec ZenRide",
        ["Delivery cancelled"] = "Livraison annulée",
        ["The courier cancelled — please try again"] = "Le coursier a annulé. Veuillez réessayer.",
        ["Trip cancelled"] = "Course annulée",
        ["Your driver ended the trip. Contact support if you need help."] = "Votre chauffeur a mis fin à la course. Contactez l'assistance si besoin.",
        ["Your driver cancelled"] = "Votre chauffeur a annulé",
        ["We're finding you another driver now"] = "Nous vous cherchons un autre chauffeur",
        ["Driver is on the way"] = "Votre chauffeur est en route",
        ["Your driver is heading to your pickup point"] = "Il se dirige vers votre point de départ",
        ["Rider cancelled"] = "Le passager a annulé",
        ["The rider has cancelled the trip."] = "Le passager a annulé la course.",
        ["The sender has cancelled this delivery."] = "L'expéditeur a annulé cette livraison.",
        ["No courier available"] = "Aucun coursier disponible",
        ["Your co-ride is departing soon"] = "Votre covoiturage part bientôt",
        ["Co-ride started"] = "Covoiturage commencé",
        ["You are now on your shared ride"] = "Vous êtes à bord",
        ["Co-ride completed"] = "Covoiturage terminé",
        ["Thanks for riding with ZenRide"] = "Merci d'avoir voyagé avec ZenRide",
        ["Co-ride cancelled"] = "Covoiturage annulé",
        ["This trip was cancelled"] = "Ce trajet a été annulé",
        ["Co-ride booked"] = "Place réservée",
        ["Co-ride match found"] = "Covoiturage trouvé",
        ["New co-ride booking"] = "Nouvelle réservation",
        ["Co-ride booking cancelled"] = "Réservation annulée",
        ["Document needs attention"] = "Document à revoir",
        ["Document approved"] = "Document validé",
        ["The new document you sent is approved."] = "Le nouveau document que vous avez envoyé est validé.",
        ["You're approved"] = "Votre compte est validé",
        ["Your documents were approved. You can go online and start earning."] = "Vos documents sont validés. Vous pouvez passer en ligne.",
        ["Application not approved"] = "Dossier non validé",
        ["Referral reward"] = "Récompense de parrainage",
        ["Bonus earned"] = "Bonus gagné",
        ["Money received"] = "Argent reçu",
        ["Money added"] = "Portefeuille rechargé",
        ["Withdrawal paid"] = "Retrait versé",
        ["Withdrawal not sent"] = "Retrait non versé",
    };

    private static readonly (Regex, string)[] Patterns =
    [
        (new(@"^(.+) is on the way$"), "$1 est en route"),
        (new(@"^Enjoy your ride to (.+)\. A waiting charge of (.+) was added after the free wait\.$"),
            "Bon trajet vers $1. Des frais d'attente de $2 ont été ajoutés."),
        (new(@"^Enjoy your ride to (.+)\.$"), "Bon trajet vers $1."),
        (new(@"^Please pay (.+) in cash to your driver\.$"), "Veuillez payer $1 en espèces à votre chauffeur."),
        (new(@"^(.+) will be paid with Wallet\.$"), "$1 seront payés avec votre portefeuille."),
        (new(@"^(.+) will be paid with (.+)\.$"), "$1 seront payés avec $2."),
        (new(@"^We couldn't find a courier for (.+)\. Open the app to try again\.$"),
            "Aucun coursier trouvé pour $1. Ouvrez l'application pour réessayer."),
        (new(@"^(\d+) seat\(s\) booked · (.+) at ([\d:]+)$"), "$1 place(s) réservée(s) · $2 à $3"),
        (new(@"^(\d+) seat\(s\) released · (.+) at ([\d:]+)$"), "$1 place(s) libérée(s) · $2 à $3"),
        (new(@"^(.+) is heading to (.+)$"), "$1 va vers $2"),
        (new(@"^Leaving at ([\d:]+)$"), "Départ à $1"),
        (new(@"^(.+) sent you (.+)$"), "$1 vous a envoyé $2"),
        (new(@"^(.+) is now in your wallet$"), "$1 sont dans votre portefeuille"),
        (new(@"^(.+) was sent to your account$"), "$1 ont été versés sur votre compte"),
        (new(@"^(.+) is back in your balance\. (.*)$"), "$1 sont de retour dans votre solde. $2"),
    ];
}
