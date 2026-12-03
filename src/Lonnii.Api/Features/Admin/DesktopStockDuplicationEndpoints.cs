using Lonnii.Api.Features.Auth;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Images;
using Lonnii.Api.Features.Remote;
using Lonnii.Api.Features.Stock;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Data.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Admin;

/// <summary>
/// "Dupliquer Stock" for Lonnii Desktop shops: copies one shop's catalogue (products, with their
/// categories, suppliers and photos) into another, so a new shop starts with a ready stock.
///
/// <para>
/// Where each shop's stock lives decides what is possible. A phone-only shop's is here, live: it can
/// be read and written at once. An online shop's lives on its own computer and we hold its latest cloud
/// copy: it can be read from that copy, and written by queueing one <see cref="RemoteCommandTypes.ProductImport"/>
/// per product, which the shop's computer applies through its own Stock rules within seconds of being
/// online. A local shop sends us nothing: neither.
/// </para>
/// <para>Owner and super admins only, with the password re-typed for the copy itself.</para>
/// </summary>
public static class DesktopStockDuplicationEndpoints
{
    public const string ConfirmPurpose = "stock-duplication";

    /// <summary>How many products one copy may carry.</summary>
    private const int MaxProducts = 5000;

    public static void MapDesktopStockDuplication(this RouteGroupBuilder group)
    {
        group.MapGet("/stock-duplication/shops", ShopsAsync).RequireDashboardSuperAdmin();
        group.MapGet("/stock-duplication/shops/{id}/stock", StockAsync).RequireDashboardSuperAdmin();
        group.MapGet("/stock-duplication/shops/{id}/progress", Progress).RequireDashboardSuperAdmin();
        group.MapPost("/stock-duplication/duplicate", DuplicateAsync).RequireDashboardSuperAdmin();
    }

    // --- Which shops ----------------------------------------------------------------------

    private static async Task<IResult> ShopsAsync(LonniiDbContext db, BackupStore backups, CancellationToken ct)
    {
        var groupes = await db.Groupes.AsNoTracking()
            .Where(g => !g.IsDeleted && g.ApprovalStatus == ApprovalStatuses.Approved)
            .Where(g => g.PhoneOnly || g.LastLicenceCheckAt != null || db.Devices.Any(d => d.GroupId == g.Id))
            .OrderBy(g => g.Nom)
            .Select(g => new { g.Id, g.Nom, g.Mode, g.PhoneOnly, g.IsBlocked, g.IdUserAdmin })
            .ToListAsync(ct);

        var liveIds = groupes.Where(g => g.PhoneOnly).Select(g => g.Id).ToList();
        var liveCounts = await db.Products.AsNoTracking()
            .Where(p => liveIds.Contains(p.GroupId) && p.DeletedAt == null && p.IsActive)
            .GroupBy(p => p.GroupId)
            .Select(x => new { x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        var ownerIds = groupes.Select(g => g.IdUserAdmin).Distinct().ToList();
        var owners = await db.Users.AsNoTracking()
            .Where(u => ownerIds.Contains(u.IdUser))
            .Select(u => new { u.IdUser, u.FirstName, u.LastName, u.Email })
            .ToDictionaryAsync(u => u.IdUser, ct);

        return Results.Ok(groupes.Select(g =>
        {
            var where = Where(g.Mode, g.PhoneOnly, backups, g.Id);
            owners.TryGetValue(g.IdUserAdmin, out var o);
            var ownerName = o is null ? null
                : string.Join(' ', new[] { o.FirstName, o.LastName }.Where(n => !string.IsNullOrWhiteSpace(n))) is { Length: > 0 } n ? n : o.Email;
            return new DuplicationShopDto(
                g.Id, g.Nom, g.Mode, g.PhoneOnly, g.IsBlocked, ownerName,
                where.Source, where.SnapshotAt, where.Target, where.Why,
                g.PhoneOnly ? liveCounts.GetValueOrDefault(g.Id) : null);
        }).ToList());
    }

    /// <summary>Where a shop's stock can be read from and written to, or why not.</summary>
    private static (string? Source, DateTime? SnapshotAt, string? Target, string? Why) Where(
        string mode, bool phoneOnly, BackupStore backups, string id)
    {
        if (phoneOnly) return ("live", null, "direct", null);
        if (mode != DeploymentModes.Online)
            return (null, null, null, "Mode local : le stock reste sur l'ordinateur de la boutique.");

        BackupInfoDto info;
        try { info = backups.Info(id); }
        catch (ArgumentException) { return (null, null, null, "Identifiant de boutique invalide."); }

        // A shop that backs up has the machine token its computer also uses to collect requests.
        return info.Exists
            ? ("copy", info.SnapshotAt, "queue", null)
            : (null, null, null, "Aucune sauvegarde cloud reçue : l'ordinateur de la boutique ne s'est pas encore connecté.");
    }

    // --- What a shop has --------------------------------------------------------------------

    private static async Task<IResult> StockAsync(
        string id, LonniiDbContext db, BackupStore backups, ReplicaStore replicas, CancellationToken ct)
    {
        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted, ct);
        if (groupe is null) return Results.NotFound(new ApiError("Boutique introuvable"));

        await using var source = await OpenSourceAsync(groupe, db, replicas, ct);
        if (source.Data is null) return Results.Ok(DuplicationStockDto.None(source.Why!));

        var stock = await ReadStockAsync(source.Data, id, null, ct);
        return Results.Ok(new DuplicationStockDto(
            source.Kind, source.SnapshotAt, null,
            stock.Products.Select(p => new DuplicationProductDto(
                p.Id, p.Name, p.Category?.Name, p.Supplier?.Name, p.Quantity, p.Price, p.CostPrice,
                p.UniteAffichage, p.TypeProduit, PhotoOf(p.ImageUrl) is not null, p.StockIllimite)).ToList(),
            stock.Categories.Select(c => c.Name).ToList(),
            stock.Suppliers.Select(s => s.Name).ToList()));
    }

    /// <summary>A shop's data opened for reading: live here, or its cloud copy.</summary>
    private sealed class SourceData(LonniiDbContext? data, string kind, DateTime? snapshotAt, string? why, bool owned) : IAsyncDisposable
    {
        public LonniiDbContext? Data { get; } = data;
        public string Kind { get; } = kind;
        public DateTime? SnapshotAt { get; } = snapshotAt;
        public string? Why { get; } = why;
        public ValueTask DisposeAsync() => owned && Data is not null ? Data.DisposeAsync() : ValueTask.CompletedTask;
    }

    private static async Task<SourceData> OpenSourceAsync(Groupe groupe, LonniiDbContext db, ReplicaStore replicas, CancellationToken ct)
    {
        if (groupe.PhoneOnly) return new SourceData(db, "live", null, null, owned: false);
        if (groupe.Mode != DeploymentModes.Online)
            return new SourceData(null, "none", null, "Mode local : le stock reste sur l'ordinateur de la boutique.", false);

        ReplicaInfo? replica;
        try { replica = await replicas.EnsureAsync(groupe.Id, ct); }
        catch (ArgumentException) { replica = null; }
        return replica is null
            ? new SourceData(null, "none", null, "Aucune sauvegarde cloud reçue : rien à lire pour le moment.", false)
            : new SourceData(new LonniiDbContext(ReplicaStore.OptionsFor(replica.Path)), "copy", replica.SnapshotAt, null, owned: true);
    }

    private sealed record SourceStock(List<Product> Products, List<Category> Categories, List<Supplier> Suppliers);

    private static async Task<SourceStock> ReadStockAsync(LonniiDbContext data, string groupId, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        var query = data.Products.AsNoTracking()
            .Include(p => p.Category).Include(p => p.Supplier)
            .Where(p => p.GroupId == groupId && p.DeletedAt == null && p.IsActive);
        if (only is { Count: > 0 }) query = query.Where(p => only.Contains(p.Id));
        var products = (await query.Take(MaxProducts).ToListAsync(ct)).OrderBy(p => p.Name).ToList();

        var categories = await data.Categories.AsNoTracking()
            .Where(c => c.GroupId == groupId && c.IsActive).ToListAsync(ct);
        var suppliers = await data.Suppliers.AsNoTracking()
            .Where(s => s.GroupId == groupId && s.IsActive).ToListAsync(ct);
        return new SourceStock(products, categories.OrderBy(c => c.Name).ToList(), suppliers.OrderBy(s => s.Name).ToList());
    }

    /// <summary>The folder and file of a stored photo (<c>/api/images/{folder}/{file}</c>), or null.</summary>
    private static (string Folder, string Name)? PhotoOf(string? imageUrl)
    {
        const string prefix = "/api/images/";
        if (string.IsNullOrWhiteSpace(imageUrl) || !imageUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var parts = imageUrl[prefix.Length..].Split('?')[0].Split('/');
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 ? (parts[0], parts[1]) : null;
    }

    // --- Copying ------------------------------------------------------------------------------

    private static async Task<IResult> DuplicateAsync(
        DuplicateStockRequest request, HttpContext http, LonniiDbContext db, BackupStore backups, ReplicaStore replicas,
        ImageStorageService images, RemoteCommandStore commands, PrivilegeResolver privileges,
        DashboardConfirmation confirmation, ILoggerFactory loggers, CancellationToken ct)
    {
        var adminId = DashboardAdminAuth.AdminId(http.User);
        if (!await confirmation.VerifyAsync(request.ConfirmToken, adminId, ConfirmPurpose))
            return Results.Json(new ApiError("Confirmation du mot de passe requise ou expirée."), statusCode: StatusCodes.Status403Forbidden);

        if (string.IsNullOrWhiteSpace(request.SourceId) || string.IsNullOrWhiteSpace(request.TargetId))
            return Results.BadRequest(new ApiError("Boutique source et destination requises."));
        if (request.SourceId == request.TargetId)
            return Results.BadRequest(new ApiError("La source et la destination doivent être différentes."));

        var source = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == request.SourceId && !g.IsDeleted, ct);
        var target = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == request.TargetId && !g.IsDeleted, ct);
        if (source is null || target is null) return Results.NotFound(new ApiError("Boutique source ou destination introuvable."));

        var targetWhere = Where(target.Mode, target.PhoneOnly, backups, target.Id);
        if (targetWhere.Target is null) return Results.BadRequest(new ApiError($"Impossible d'écrire dans « {target.Nom} » : {targetWhere.Why}"));

        await using var from = await OpenSourceAsync(source, db, replicas, ct);
        if (from.Data is null) return Results.BadRequest(new ApiError($"Impossible de lire « {source.Nom} » : {from.Why}"));

        var stock = await ReadStockAsync(from.Data, source.Id, request.ProductIds, ct);
        if (stock.Products.Count == 0) return Results.BadRequest(new ApiError("Aucun produit à copier."));

        byte[]? PhotoBytes(Product p)
        {
            if (!request.IncludeImages || PhotoOf(p.ImageUrl) is not { } photo) return null;
            using var stream = from.Kind == "live"
                ? images.OpenRead(photo.Folder, photo.Name)
                : backups.OpenImage(source.Id, photo.Folder, photo.Name);
            if (stream is null) return null;
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }

        SaveCategoryRequest? CategoryOf(Product p) => request.IncludeCategories && p.Category is { } c ? StockImport.ToRequest(c) : null;
        SaveSupplierRequest? SupplierOf(Product p) => request.IncludeSuppliers && p.Supplier is { } s ? StockImport.ToRequest(s) : null;

        var log = loggers.CreateLogger("DesktopStockDuplication");
        log.LogInformation("Dupliquer stock : {Count} produit(s) de {Source} vers {Target} par l'admin {Admin}",
            stock.Products.Count, source.Id, target.Id, adminId);

        if (targetWhere.Target == "queue")
        {
            var now = DateTime.UtcNow;
            var queued = new List<RemoteCommandDto>();
            var photos = 0;
            foreach (var (p, i) in stock.Products.Select((p, i) => (p, i)))
            {
                string? photoId = null;
                if (PhotoBytes(p) is { } bytes) { photoId = commands.SavePhoto(target.Id, bytes); photos++; }
                queued.Add(new RemoteCommandDto(
                    Id: Guid.NewGuid().ToString("N"), Type: RemoteCommandTypes.ProductImport, UserId: target.IdUserAdmin,
                    TargetName: p.Name, PrivilegeName: null, Catalog: null, Granted: null, Role: null,
                    RequestedBy: target.IdUserAdmin, RequestedByName: "Lonnii (tableau de bord)",
                    // A tick apart, so the shop applies them in the list's order.
                    RequestedAt: now.AddTicks(i), Status: RemoteCommandStatuses.Pending,
                    Product: StockImport.ToRequest(p, request.ResetQuantities), PhotoId: photoId,
                    ImportCategory: CategoryOf(p), ImportSupplier: SupplierOf(p)));
            }
            commands.EnqueueMany(target.Id, queued);

            return Results.Ok(new DuplicateStockResultDto("queue", 0, 0, 0, queued.Count, photos, [],
                $"{queued.Count} produit(s) envoyé(s) à « {target.Nom} ». L'ordinateur de la boutique les ajoute dès qu'il est en ligne (Lonnii Desktop à jour)."));
        }

        // Phone-only: written here and now, as the shop's owner, through the Stock screen's own rules.
        var owner = new GroupScope
        {
            UserId = target.IdUserAdmin, GroupId = target.Id,
            Privileges = await privileges.ResolveAsync(target.IdUserAdmin, target.Id, ct),
        };
        int created = 0, already = 0, failed = 0, copiedPhotos = 0;
        var errors = new List<string>();
        foreach (var p in stock.Products)
        {
            var (outcome, productId, why) = await StockImport.ImportAsync(
                StockImport.ToRequest(p, request.ResetQuantities), CategoryOf(p), SupplierOf(p), owner, db, ct);
            db.ChangeTracker.Clear();

            switch (outcome)
            {
                case ImportOutcome.AlreadyThere: already++; continue;
                case ImportOutcome.Failed:
                    failed++;
                    if (errors.Count < 50) errors.Add($"{p.Name} : {why}");
                    continue;
            }
            created++;

            if (PhotoBytes(p) is not { } bytes) continue;
            try
            {
                var product = await db.Products.FirstAsync(x => x.Id == productId, ct);
                using var content = new MemoryStream(bytes);
                product.ImageUrl = images.Save(ImageStorageService.Folders.Products, product.Id, content, null);
                product.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                copiedPhotos++;
            }
            catch (InvalidImageException)
            {
                if (errors.Count < 50) errors.Add($"{p.Name} : photo illisible, produit copié sans photo.");
            }
        }

        return Results.Ok(new DuplicateStockResultDto("direct", created, already, failed, 0, copiedPhotos, errors,
            $"{created} produit(s) ajouté(s) à « {target.Nom} »" + (already > 0 ? $", {already} déjà présent(s)" : "") + (failed > 0 ? $", {failed} refusé(s)" : "") + "."));
    }

    /// <summary>Where the copies sent to an online shop stand: waiting for its computer, added, or refused.</summary>
    private static IResult Progress(string id, RemoteCommandStore commands)
    {
        IReadOnlyList<RemoteCommandDto> recent;
        try { recent = commands.Recent(id, 10_000); }
        catch (ArgumentException) { return Results.NotFound(new ApiError("Boutique introuvable")); }

        var imports = recent.Where(c => c.Type == RemoteCommandTypes.ProductImport).ToList();
        return Results.Ok(new DuplicationProgressDto(
            imports.Count(c => c.Status == RemoteCommandStatuses.Pending),
            imports.Count(c => c.Status == RemoteCommandStatuses.Applied),
            imports.Count(c => c.Status is RemoteCommandStatuses.Failed or RemoteCommandStatuses.Expired),
            imports.Where(c => c.Status is RemoteCommandStatuses.Failed or RemoteCommandStatuses.Expired)
                .Take(30).Select(c => $"{c.TargetName} : {c.Message}").ToList(),
            imports.Count > 0 ? imports.Max(c => c.RequestedAt) : null,
            imports.Where(c => c.AppliedAt is not null).Select(c => c.AppliedAt).Max()));
    }
}

/// <param name="Source">"live" (phone-only, read here), "copy" (latest cloud copy) or null.</param>
/// <param name="Target">"direct" (written here at once), "queue" (applied by the shop's computer) or null.</param>
/// <param name="Why">Why a shop can be neither read nor written.</param>
public sealed record DuplicationShopDto(
    string Id, string Name, string Mode, bool PhoneOnly, bool Blocked, string? Owner,
    string? Source, DateTime? SnapshotAt, string? Target, string? Why, int? ProductCount);

public sealed record DuplicationProductDto(
    string Id, string Name, string? Category, string? Supplier, int Quantity, decimal Price, decimal? CostPrice,
    string? Unit, string Type, bool HasPhoto, bool Unlimited);

public sealed record DuplicationStockDto(
    string Source, DateTime? SnapshotAt, string? Message, IReadOnlyList<DuplicationProductDto> Products,
    IReadOnlyList<string> Categories, IReadOnlyList<string> Suppliers)
{
    public static DuplicationStockDto None(string why) => new("none", null, why, [], [], []);
}

/// <param name="ProductIds">The products to copy; null or empty copies them all.</param>
public sealed record DuplicateStockRequest(
    string SourceId, string TargetId, IReadOnlyList<string>? ProductIds, bool IncludeCategories = true,
    bool IncludeSuppliers = true, bool IncludeImages = true, bool ResetQuantities = false, string? ConfirmToken = null);

public sealed record DuplicateStockResultDto(
    string Mode, int Created, int AlreadyThere, int Failed, int Queued, int Photos, IReadOnlyList<string> Errors, string Message);

public sealed record DuplicationProgressDto(
    int Pending, int Applied, int Failed, IReadOnlyList<string> Errors, DateTime? LastSentAt, DateTime? LastAppliedAt);
