using System.Collections.Concurrent;
using Lonnii.Api.Features.Auth;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Images;
using Lonnii.Api.Features.Live;
using Lonnii.Api.Features.Members;
using Lonnii.Data;
using Lonnii.Data.Services;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Remote;

/// <summary>
/// The shop host's side of the command queue: collects what administrators asked for from afar,
/// applies it to the shop's own database, and tells the server what became of each request.
///
/// <para>
/// OCI never pushes to the host. The host asks - with the machine token it already uses for its
/// backups - so a request can only arrive when the host chooses to look, and a shop that is offline
/// simply collects its requests when it is back.
/// </para>
///
/// <para>
/// The rule that keeps this safe: a request is applied only if its sender <em>still</em> holds an
/// administrator role in the shop's own data when the host gets to it. Roles are granted and removed
/// on the host, so an administrator removed after they asked cannot have their queued request carried
/// out, whatever the server says.
/// </para>
/// </summary>
public sealed class RemoteCommandApplier(
    LonniiDbContext db,
    CloudBackupClient client,
    PrivilegeResolver privileges,
    ShopChangeNotifier changes,
    CloudBackupRunner backups,
    ImageStorageService images,
    DatabaseSeeder seeder,
    RemoteRequestReplayer replayer,
    ILogger<RemoteCommandApplier> logger)
{
    /// <summary>Requests already applied whose report has not reached the server yet. A lost reply
    /// must not make the next poll apply the same request twice.</summary>
    private static readonly ConcurrentDictionary<string, RemoteCommandResult> Unreported = new();

    /// <summary>One pass at a time: the print relay may ask for one while the regular pass runs,
    /// and two passes would both fetch, and apply, the same request.</summary>
    private static readonly SemaphoreSlim PassGate = new(1, 1);

    /// <returns>How many requests were applied successfully on this pass.</returns>
    public async Task<int> PollAsync(string groupId, CancellationToken ct)
    {
        await PassGate.WaitAsync(ct);
        try { return await PollCoreAsync(groupId, ct); }
        finally { PassGate.Release(); }
    }

    private async Task<int> PollCoreAsync(string groupId, CancellationToken ct)
    {
        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        var state = await db.CloudBackupStates.AsNoTracking().FirstOrDefaultAsync(s => s.GroupId == groupId, ct);

        if (CloudBackupRunner.WhyNotApplicable(groupe, state) is not null) return 0;

        client.For(groupe!.LicenceServerUrl!, groupId, state!.DeviceId!, state.DeviceToken!, state.Epoch);

        IReadOnlyList<RemoteCommandDto> pending;
        try
        {
            pending = await client.PendingCommandsAsync(ct);
        }
        catch (CloudBackupException)
        {
            return 0; // no internet or the server is busy: try again at the next pass
        }

        var applied = 0;

        foreach (var command in pending)
        {
            if (!Unreported.TryGetValue(command.Id, out var result))
            {
                // Fetched before anything is applied: if the internet drops now, the request waits for
                // the next pass whole rather than being applied without the photo it was sent with.
                byte[]? photo = null;
                if (command.PhotoId is not null)
                {
                    try { photo = await client.DownloadCommandPhotoAsync(command.Id, ct); }
                    catch (CloudBackupException) { continue; }
                }

                try { result = await ApplyAsync(groupId, command, ct, photo); }
                catch (RemoteReplayDeferredException) { break; } // keep the order: the rest waits too
                Unreported[command.Id] = result;
                if (result.Status == RemoteCommandStatuses.Applied) applied++;
            }

            try
            {
                await client.ReportCommandAsync(command.Id, result, ct);
                Unreported.TryRemove(command.Id, out _);
            }
            catch (CloudBackupException e)
            {
                logger.LogWarning("Réponse à une demande à distance non transmise : {Message}", e.Message);
            }
        }

        if (applied > 0)
        {
            changes.Bump(groupId);

            // So the copy a phone reads shows the change soon, not at the next scheduled backup.
            try { await backups.RunAsync(groupId, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Sauvegarde après une demande à distance impossible");
            }
        }

        return applied;
    }

    /// <summary>Applies one request, or says why it was not. Never throws for a refused request.</summary>
    /// <param name="photo">The photo a product request was sent with, already downloaded.</param>
    public async Task<RemoteCommandResult> ApplyAsync(
        string groupId, RemoteCommandDto command, CancellationToken ct, byte[]? photo = null)
    {
        // A copy sent by the Lonnii dashboard is made as the shop's owner - the owner this computer
        // knows, whose id need not match our server's.
        if (command.Type is RemoteCommandTypes.ProductImport or RemoteCommandTypes.EspaceOwner
            && await db.Groupes.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.IdUserAdmin).FirstOrDefaultAsync(ct) is { Length: > 0 } owner)
            command = command with { RequestedBy = owner };

        // A sale made in mode secours: it already happened, so it is taken in whoever sold it - no
        // membership or privilege check can undo goods that left the shop.
        if (command.Type == RemoteCommandTypes.VenteSecours)
        {
            if (command.SecoursSale is null)
                return new RemoteCommandResult(RemoteCommandStatuses.Failed, "Vente secours manquante.");
            var import = await Ventes.SecoursSaleImport.ImportAsync(db, groupId, command.SecoursSale, ct);
            if (import.Error is not null)
            {
                logger.LogWarning("Vente secours {Numero} non reprise : {Error}", command.SecoursSale.NumeroVente, import.Error);
                return new RemoteCommandResult(RemoteCommandStatuses.Failed, import.Error);
            }
            return new RemoteCommandResult(RemoteCommandStatuses.Applied,
                import.AlreadyThere ? "Déjà reprise."
                : import.BelowZero.Count > 0 ? "Sous zéro : " + string.Join(", ", import.BelowZero)
                : null);
        }

        var sender = await privileges.ResolveAsync(command.RequestedBy, groupId, ct);

        // Any member may send sales and product changes (under their own privileges, checked again
        // here); privileges, roles, members and the espace stay with administrators.
        if (!sender.IsAdminGeneral
            && !await db.GroupMembers.AnyAsync(m => m.IdGroupe == groupId && m.IdUser == command.RequestedBy, ct))
        {
            return new RemoteCommandResult(RemoteCommandStatuses.Failed,
                "Cette personne n'est plus membre de la boutique.");
        }

        if (RemoteCommandTypes.NeedsAdmin(command.Type) && !sender.IsAdmin && !sender.IsAdminGeneral)
        {
            return new RemoteCommandResult(RemoteCommandStatuses.Failed,
                "Cette personne n'est plus administrateur de la boutique.");
        }

        PrivilegeChangeResult outcome;

        // Any other screen's change: replayed through this host's own API as the sender.
        if (command.Type == RemoteCommandTypes.Request)
            return await replayer.RunAsync(groupId, command, ct);

        switch (command.Type)
        {
            case RemoteCommandTypes.Privilege when command.PrivilegeName is not null && command.Granted is not null:
                outcome = await PrivilegeChanges.SetPrivilegeAsync(
                    db, groupId, command.RequestedBy,
                    new SetPrivilegeRequest(command.UserId, command.PrivilegeName, command.Granted.Value),
                    isGestion: command.Catalog == "gestion", PrivilegeChanges.RemoteReasonPrefix.Trim(), ct);
                break;

            case RemoteCommandTypes.Role when command.Role is not null:
                outcome = await PrivilegeChanges.SetRoleAsync(
                    db, groupId, command.RequestedBy, sender.IsAdminGeneral,
                    new SetRoleRequest(command.UserId, command.Role),
                    PrivilegeChanges.RemoteReasonPrefix.Trim(), ct);
                break;

            case var type when RemoteCommandTypes.IsProduct(type):
                // Applied as the person who asked, with their privileges in the shop's own data.
                var asSender = new GroupScope { UserId = command.RequestedBy, GroupId = groupId, Privileges = sender };
                string? productId;
                (outcome, productId) = await ProductCommands.RunAsync(
                    type, command.ProductId, command.Product, command.StockAdjustment, asSender, db, ct);

                if (outcome.Ok && productId is not null)
                {
                    var photoMessage = await ApplyPhotoAsync(groupId, productId, command, photo, ct);
                    if (photoMessage is not null) return new RemoteCommandResult(RemoteCommandStatuses.Applied, photoMessage);
                }
                break;

            // A product copied from another shop by the Lonnii dashboard, sent as the shop's owner.
            case RemoteCommandTypes.ProductImport when command.Product is not null:
            {
                var asOwner = new GroupScope { UserId = command.RequestedBy, GroupId = groupId, Privileges = sender };
                var (imported, importedId, why) = await Stock.StockImport.ImportAsync(
                    command.Product, command.ImportCategory, command.ImportSupplier, asOwner, db, ct);
                if (imported == Stock.ImportOutcome.Failed)
                    return new RemoteCommandResult(RemoteCommandStatuses.Failed, why);
                if (imported == Stock.ImportOutcome.AlreadyThere)
                    return new RemoteCommandResult(RemoteCommandStatuses.Applied, "Déjà présent dans la boutique : laissé tel quel.");

                if (await ApplyPhotoAsync(groupId, importedId!, command, photo, ct) is { } photoNote)
                    return new RemoteCommandResult(RemoteCommandStatuses.Applied, photoNote);
                return new RemoteCommandResult(RemoteCommandStatuses.Applied);
            }

            case var type when RemoteCommandTypes.IsMember(type):
                outcome = await MemberCommands.RunAsync(
                    type, command.UserId, command.Member, command.PasswordHash,
                    new GroupScope { UserId = command.RequestedBy, GroupId = groupId, Privileges = sender },
                    db, seeder, changes, ct);
                break;

            case RemoteCommandTypes.EspaceRename:
                outcome = RemoteEndpoints.EspaceRenameCheck(command.Name);
                if (outcome.Ok)
                {
                    var groupe = await db.Groupes.FirstAsync(g => g.Id == groupId, ct);
                    groupe.Nom = command.Name!.Trim();
                    await db.SaveChangesAsync(ct);
                    await backups.PushNameAsync(groupId, ct);
                }
                break;

            case RemoteCommandTypes.EspaceColor:
                outcome = RemoteEndpoints.EspaceColorCheck(command.Name);
                if (outcome.Ok)
                {
                    var groupe = await db.Groupes.FirstAsync(g => g.Id == groupId, ct);
                    groupe.Color = EspaceColors.Normalize(command.Name);
                    await db.SaveChangesAsync(ct);
                    await backups.PushNameAsync(groupId, ct);
                }
                break;

            // Sent only by the Lonnii dashboard (never by the apps), as the shop's owner.
            case RemoteCommandTypes.EspaceOwner:
                outcome = await Members.OwnerTransfer.ToEmailAsync(db, groupId, command.Name, ct);
                break;

            default:
                return new RemoteCommandResult(RemoteCommandStatuses.Failed, "Demande incomplète ou inconnue.");
        }

        return outcome.Ok
            ? new RemoteCommandResult(RemoteCommandStatuses.Applied)
            : new RemoteCommandResult(RemoteCommandStatuses.Failed, outcome.Error);
    }

    /// <summary>
    /// Attaches the photo a product request was sent with, or removes the product's photo, the way
    /// the Stock screen's own photo upload does. The product change itself has already been made, so
    /// a photo that cannot be used does not undo it: the request is reported as applied, with a note.
    /// </summary>
    /// <returns>A note for the person who asked, or null when there was nothing to say.</returns>
    private async Task<string?> ApplyPhotoAsync(
        string groupId, string productId, RemoteCommandDto command, byte[]? photo, CancellationToken ct)
    {
        if (command.PhotoId is null && command.RemovePhoto != true) return null;

        var product = await db.Products.FirstOrDefaultAsync(p => p.Id == productId && p.GroupId == groupId, ct);
        if (product is null) return null;

        if (command.RemovePhoto == true)
        {
            images.DeleteIfOwned(product.ImageUrl);
            product.ImageUrl = null;
        }
        else if (photo is null)
        {
            return "Produit enregistré, mais la photo n'était plus disponible : envoyez-la de nouveau.";
        }
        else
        {
            try
            {
                using var content = new MemoryStream(photo);
                product.ImageUrl = images.Save(ImageStorageService.Folders.Products, product.Id, content, product.ImageUrl);
            }
            catch (InvalidImageException)
            {
                return "Produit enregistré, mais la photo n'est pas une image valide.";
            }
        }

        product.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return null;
    }
}

/// <summary>Looks for requests every few seconds for each shop that backs up to the server.</summary>
public sealed class RemoteCommandService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<RemoteCommandService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Every 3 s by default: a phone signed in online waits on this for a sale or a till closing
        // to reach the shop, and the ask is one small GET that usually comes back empty.
        var seconds = Math.Max(2, configuration.GetValue("Lonnii:RemoteCommands:IntervalSeconds", 3));

        // Let start-up (migrations, the first licence refresh) finish before the first look.
        try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        do
        {
            try { await PollAllAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Passage de lecture des demandes à distance interrompu");
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    // Which shops back up to the server changes rarely, so it is looked up once a minute rather than
    // on every pass, which would put a database query in the log every few seconds.
    private List<string> _groupIds = [];
    private DateTime _groupIdsLoadedAt = DateTime.MinValue;

    private async Task<List<string>> GroupIdsAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _groupIdsLoadedAt < TimeSpan.FromMinutes(1)) return _groupIds;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        _groupIds = await db.CloudBackupStates
            .Where(s => s.DeviceToken != null)
            .Select(s => s.GroupId)
            .ToListAsync(ct);
        _groupIdsLoadedAt = DateTime.UtcNow;
        return _groupIds;
    }

    private async Task PollAllAsync(CancellationToken ct)
    {
        foreach (var groupId in await GroupIdsAsync(ct))
        {
            await using var inner = scopes.CreateAsyncScope();
            await inner.ServiceProvider.GetRequiredService<RemoteCommandApplier>().PollAsync(groupId, ct);
        }
    }
}
