using System.Diagnostics;
using Lonnii.Data;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Updates;

/// <summary>
/// The shop's main computer installing a waiting update by itself at night, when nobody left Lonnii
/// open (1.0.30). Until now only the open app did it (see the app's night install), so a shop where
/// everyone closed Lonnii in the evening never updated overnight.
///
/// <para>
/// This server runs all the time as a Windows service and already holds the checked update
/// (<see cref="UpdateDownloader"/>). Every ten minutes it looks: between 01:00 and 05:00, with the app
/// closed on this computer, and no sale in the shop for an hour, it starts the installer as SYSTEM -
/// the same path as "Installer maintenant" (<see cref="UpdateInstallEndpoints.StartAsync"/>). A till
/// left open loses the server for a few minutes and reconnects by itself. One try per night.
/// </para>
/// </summary>
public sealed class NightInstallService(
    IServiceScopeFactory scopes, UpdatePaths paths, IUpdateLauncher launcher, ILogger<NightInstallService> logger)
    : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(10);

    private DateTime? _lastAttempt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TryAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { logger.LogWarning(e, "Installation de nuit : vérification interrompue"); }

            try { await Task.Delay(Tick, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task TryAsync(CancellationToken ct)
    {
        if (UpdateInstallEndpoints.Waiting(paths) is null) return;

        var localNow = DateTime.Now;
        // Cheap checks first: outside the night window there is nothing to read.
        if (localNow.Hour < NightUpdate.FromHour || localNow.Hour >= NightUpdate.ToHour) return;

        DateTime? lastSale;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            lastSale = await db.Ventes.AsNoTracking().MaxAsync(v => (DateTime?)v.DateVente, ct);
        }

        if (!NightUpdate.ServerShouldInstall(localNow, DateTime.UtcNow, AppOpenHere(), lastSale, _lastAttempt))
            return;

        _lastAttempt = localNow;
        var (manifest, _, error) = await UpdateInstallEndpoints.StartAsync(paths, launcher, logger, ct);
        if (error is null)
            logger.LogInformation("Installation de nuit de la version {Version} lancée (application fermée, boutique calme)", manifest!.Version);
        else
            logger.LogWarning("Installation de nuit non lancée : {Error}", error);
    }

    /// <summary>The Lonnii app open on this computer, by anyone: it then installs by itself, knowing
    /// whether someone is at the keyboard, and reopens afterwards.</summary>
    private static bool AppOpenHere()
    {
        var processes = Process.GetProcessesByName("Lonnii.Client");
        foreach (var p in processes) p.Dispose();
        return processes.Length > 0;
    }
}
