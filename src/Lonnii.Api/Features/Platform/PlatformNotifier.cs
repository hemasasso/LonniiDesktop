using System.Net;
using Lonnii.Api.Features.Registration;
using Lonnii.Api.Features.Remote;
using Lonnii.Data;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Platform;

/// <summary>
/// On our server: emails Lonnii's team (Paramètres > Notifications) when a new shop waits for approval and when
/// a shop starts selling in mode secours. Sent in the background: a mail server that is slow or down never
/// holds up a registration or a sale, it is only logged.
/// </summary>
public sealed class PlatformNotifier(
    PlatformSettingsStore settings,
    SecoursMode secours,
    IEmailSender email,
    IServiceScopeFactory scopes,
    ILogger<PlatformNotifier> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        secours.EpisodeStarted += OnSecoursStarted;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        secours.EpisodeStarted -= OnSecoursStarted;
        return Task.CompletedTask;
    }

    public void NewRegistration(string shopName, string ownerEmail, bool phoneOnly)
    {
        var n = settings.Current.Notifications!;
        if (!n.NewRegistration || n.Email is null) return;
        Send(n.Email, $"Nouvelle boutique à approuver : {shopName}",
            Card("Nouvelle boutique en attente", "#2563EB",
                $"<b>{Enc(shopName)}</b> vient de s'inscrire{(phoneOnly ? " depuis un téléphone (sans ordinateur)" : "")}.",
                $"Propriétaire : {Enc(ownerEmail)}",
                "À approuver dans le tableau de bord, Inscriptions."));
    }

    private void OnSecoursStarted(string groupId, DateTime at)
    {
        var n = settings.Current.Notifications!;
        if (!n.SecoursStarted || n.Email is null) return;
        _ = Task.Run(async () =>
        {
            string name = groupId;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
                name = await db.Groupes.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.Nom).FirstOrDefaultAsync() ?? groupId;
            }
            catch (Exception e) { logger.LogWarning(e, "Nom de la boutique introuvable pour l'alerte mode secours"); }

            Send(n.Email, $"Mode secours : {name}",
                Card("Mode secours en cours", "#2563EB",
                    $"<b>{Enc(name)}</b> vend par Internet : le serveur de la boutique ne répond plus.",
                    $"Première vente à {at:HH:mm} (GMT), le {at:dd/MM/yyyy}.",
                    "Suivi dans le tableau de bord, Desktop > Temps réel."));
        });
    }

    private static string Enc(string value) => WebUtility.HtmlEncode(value);

    private static string Card(string title, string color, params string[] lines) =>
        $"""
        <div style="font-family:Segoe UI,Arial,sans-serif;max-width:520px;margin:auto;border:1px solid #e5e7eb;border-radius:10px;overflow:hidden">
          <div style="background:{color};color:#fff;padding:14px 18px;font-size:17px;font-weight:600">{title}</div>
          <div style="padding:16px 18px;color:#111827;font-size:14px;line-height:1.6">{string.Join("<br>", lines)}</div>
        </div>
        """;

    private void Send(string to, string subject, string html)
    {
        if (!email.IsConfigured) return;
        _ = Task.Run(async () =>
        {
            try { await email.SendAsync(to, subject, html, CancellationToken.None); }
            catch (Exception e) { logger.LogWarning(e, "Email à l'équipe non envoyé : {Subject}", subject); }
        });
    }
}
