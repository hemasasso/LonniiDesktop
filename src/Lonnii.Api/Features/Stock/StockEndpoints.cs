using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Stock;

/// <summary>
/// The Gestion de Stock module: products, categories, suppliers and stock movements.
/// Every endpoint is gated by the same privilege the web app checks.
/// </summary>
public static class StockEndpoints
{
    public static void MapStockEndpoints(this IEndpointRouteBuilder app)
    {
        var stock = app.MapGroup("/api/stock").WithTags("Stock");

        // Any one of these three: the catalogue is also the Ventes till's product list, read
        // by a cashier ringing up a sale (can_create_vente) or browsing stats by category/
        // product (can_view_ventes_analytics), not only by someone managing Stock - a cashier
        // with neither stock privilege must still be able to see what is for sale. Mirrors
        // Lonnii Business's own /gestionStock/stock route, which carries no privilege check
        // at all server-side (client-only gating there); this port keeps real server-side
        // enforcement but widens who satisfies it.
        stock.MapGet("/products", ListProductsAsync)
            .RequireGroupScope().RequireAnyPrivilege(
                Priv.Gestion.ViewStock, Priv.Gestion.CreateVente, Priv.Gestion.ViewVentesAnalytics);
        stock.MapGet("/products/{id}", GetProductAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewStock);
        stock.MapPost("/products", CreateProductAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.AddProducts);
        stock.MapPut("/products/{id}", UpdateProductAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.EditProducts);
        stock.MapDelete("/products/{id}", DeleteProductAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.DeleteProducts);
        stock.MapPost("/products/{id}/adjust", AdjustStockAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.AdjustStock);
        stock.MapGet("/products/{id}/history", ProductHistoryAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewStockHistory);
        stock.MapGet("/movements/stats", MovementStatsAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewStockHistory);
        stock.MapGet("/movements/detail", MovementDetailsAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewStockHistory);

        // Gated on either privilege: attaching a photo while creating a product is part
        // of adding it, and replacing one later is part of editing it. Lonnii Business
        // does not split this any finer either - both its add and edit stock routes
        // accept the same image field.
        stock.MapPost("/products/{id}/image", UploadProductImageAsync)
            .RequireGroupScope().DisableAntiforgery();
        stock.MapDelete("/products/{id}/image", DeleteProductImageAsync)
            .RequireGroupScope().DisableAntiforgery();

        stock.MapGet("/categories", ListCategoriesAsync)
            .RequireGroupScope().RequireAnyPrivilege(
                Priv.Gestion.ViewStock, Priv.Gestion.CreateVente, Priv.Gestion.ViewVentesAnalytics);
        stock.MapPost("/categories", CreateCategoryAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageCategories);
        stock.MapPut("/categories/{id}", UpdateCategoryAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageCategories);
        stock.MapDelete("/categories/{id}", DeleteCategoryAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageCategories);
        stock.MapPost("/categories/{id}/image", UploadCategoryImageAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageCategories).DisableAntiforgery();
        stock.MapDelete("/categories/{id}/image", DeleteCategoryImageAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageCategories).DisableAntiforgery();

        stock.MapGet("/suppliers", ListSuppliersAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewStock);
        stock.MapPost("/suppliers", CreateSupplierAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageSuppliers);
        stock.MapPut("/suppliers/{id}", UpdateSupplierAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageSuppliers);
    }

    /// <summary>
    /// Products in the current group. <paramref name="search"/> matches name, SKU or barcode;
    /// <paramref name="lowStockOnly"/> narrows to items at or below their alert threshold.
    /// </summary>
    private static async Task<IResult> ListProductsAsync(
        GroupScope scope,
        LonniiDbContext db,
        CancellationToken ct,
        string? search = null,
        string? categoryId = null,
        bool lowStockOnly = false,
        bool includeInactive = false)
    {
        // Category/Supplier are never eager-loaded by default, and ToDto's method call
        // below is not something EF Core can decompose into a JOIN on its own - the
        // projection actually runs client-side, against whatever the entity already has
        // attached, so without these two Includes CategoryName/SupplierName come back null
        // on every product regardless of whether a category or supplier is actually set.
        var query = db.Products
            .Include(p => p.Category)
            .Include(p => p.Supplier)
            .Where(p => p.GroupId == scope.GroupId && p.DeletedAt == null);

        if (!includeInactive) query = query.Where(p => p.IsActive);
        if (!string.IsNullOrWhiteSpace(categoryId)) query = query.Where(p => p.CategoryId == categoryId);
        if (lowStockOnly) query = query.Where(p => p.Quantity <= p.MinimumThreshold);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = $"%{search.Trim()}%";
            query = query.Where(p =>
                EF.Functions.Like(p.Name, term) ||
                (p.Sku != null && EF.Functions.Like(p.Sku, term)) ||
                (p.Barcode != null && EF.Functions.Like(p.Barcode, term)));
        }

        var products = await query
            .OrderBy(p => p.Name)
            .Select(p => ToDto(p))
            .ToListAsync(ct);

        return Results.Ok(products);
    }

    private static async Task<IResult> GetProductAsync(
        string id, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var product = await db.Products
            .Include(p => p.Category)
            .Include(p => p.Supplier)
            .Where(p => p.Id == id && p.GroupId == scope.GroupId && p.DeletedAt == null)
            .Select(p => ToDto(p))
            .FirstOrDefaultAsync(ct);

        return product is null ? Results.NotFound(new ApiError("Produit introuvable")) : Results.Ok(product);
    }

    /// <summary>
    /// Creates a product. An opening quantity is written to the stock history as an
    /// <c>ajout</c> movement so the ledger explains every unit on hand.
    /// </summary>
    // internal: the remote request queue checks and applies product changes with these same handlers.
    internal static async Task<IResult> CreateProductAsync(
        SaveProductRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.BadRequest(new ApiError("Le nom du produit est requis"));
        if (request.Price < 0)
            return Results.BadRequest(new ApiError("Le prix ne peut pas être négatif"));
        if (request.Quantity < 0)
            return Results.BadRequest(new ApiError("La quantité ne peut pas être négative"));
        if (VenteMixteError(request) is { } venteMixteError)
            return Results.BadRequest(new ApiError(venteMixteError));
        if (ExtrasError(request) is { } extrasError)
            return Results.BadRequest(new ApiError(extrasError));

        if (await IsDuplicateAsync(db, scope.GroupId, request.Name, request.Sku, request.Barcode, excludeId: null, ct) is { } conflict)
            return Results.Conflict(new ApiError(conflict));

        var product = new Product
        {
            GroupId = scope.GroupId,
            Name = request.Name.Trim(),
            Description = request.Description,
            Sku = Blank(request.Sku),
            Barcode = Blank(request.Barcode),
            CategoryId = Blank(request.CategoryId),
            SupplierId = Blank(request.SupplierId),
            Quantity = request.Quantity,
            MinimumThreshold = request.MinimumThreshold,
            CostPrice = request.CostPrice,
            Price = request.Price,
            MarginPercentage = request.MarginPercentage,
            PrixFixe = request.PrixFixe,
            VenteLibre = request.VenteLibre,
            StockIllimite = request.StockIllimite,
            UniteAffichage = Blank(request.UniteAffichage),
            TypeProduit = NormaliseType(request.TypeProduit),
            StorageLocation = request.StorageLocation,
            ExpiryDate = request.ExpiryDate,
            VenteMixte = request.VenteMixte,
            UniteVente = request.VenteMixte ? Blank(request.UniteVente) : null,
            FacteurConversion = request.VenteMixte ? request.FacteurConversion : null,
            PrixVenteDetail = request.VenteMixte ? request.PrixVenteDetail : null,
            CreatedBy = scope.UserId,
            UpdatedBy = scope.UserId,
        };

        ApplyExtras(product, request);
        if (await EmballageTypeErrorAsync(db, scope.GroupId, product, ct) is { } typeError)
            return Results.BadRequest(new ApiError(typeError));
        db.Products.Add(product);

        if (request.Quantity > 0)
        {
            db.StockHistories.Add(new StockHistory
            {
                GroupId = scope.GroupId,
                ProductId = product.Id,
                MovementType = StockMovementTypes.Ajout,
                PreviousQuantity = 0,
                QuantityChanged = request.Quantity,
                NewQuantity = request.Quantity,
                UnitCost = request.CostPrice,
                TotalCost = request.CostPrice * request.Quantity,
                Reason = "Stock initial",
                UserId = scope.UserId,
            });
        }

        await db.SaveChangesAsync(ct);
        await LogActivityAsync(db, scope, "product.create", product.Id, product.Name, ct);

        // Only CategoryId/SupplierId were set above - the navigations themselves are still
        // unloaded on this freshly-added entity, so ToDto would otherwise report no
        // category/supplier even when one was picked.
        await LoadCategoryAndSupplierAsync(db, product, ct);

        return Results.Created($"/api/stock/products/{product.Id}", ToDto(product));
    }

    /// <summary>
    /// Updates a product's details. Quantity is deliberately not editable here - it moves
    /// only through the adjust endpoint, so every change leaves a stock-history entry.
    /// </summary>
    internal static async Task<IResult> UpdateProductAsync(
        string id, SaveProductRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var product = await db.Products
            .FirstOrDefaultAsync(p => p.Id == id && p.GroupId == scope.GroupId && p.DeletedAt == null, ct);

        if (product is null) return Results.NotFound(new ApiError("Produit introuvable"));

        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.BadRequest(new ApiError("Le nom du produit est requis"));
        if (request.Price < 0)
            return Results.BadRequest(new ApiError("Le prix ne peut pas être négatif"));
        if (VenteMixteError(request) is { } venteMixteError)
            return Results.BadRequest(new ApiError(venteMixteError));
        if (ExtrasError(request) is { } extrasError)
            return Results.BadRequest(new ApiError(extrasError));

        if (await IsDuplicateAsync(db, scope.GroupId, request.Name, request.Sku, request.Barcode, id, ct) is { } conflict)
            return Results.Conflict(new ApiError(conflict));

        product.Name = request.Name.Trim();
        product.Description = request.Description;
        product.Sku = Blank(request.Sku);
        product.Barcode = Blank(request.Barcode);
        product.CategoryId = Blank(request.CategoryId);
        product.SupplierId = Blank(request.SupplierId);
        product.MinimumThreshold = request.MinimumThreshold;
        product.CostPrice = request.CostPrice;
        product.Price = request.Price;
        product.MarginPercentage = request.MarginPercentage;
        product.PrixFixe = request.PrixFixe;
        product.VenteLibre = request.VenteLibre;
        product.StockIllimite = request.StockIllimite;
        product.UniteAffichage = Blank(request.UniteAffichage);
        product.TypeProduit = NormaliseType(request.TypeProduit);
        product.StorageLocation = request.StorageLocation;
        product.ExpiryDate = request.ExpiryDate;
        product.VenteMixte = request.VenteMixte;
        product.UniteVente = request.VenteMixte ? Blank(request.UniteVente) : null;
        product.FacteurConversion = request.VenteMixte ? request.FacteurConversion : null;
        product.PrixVenteDetail = request.VenteMixte ? request.PrixVenteDetail : null;
        ApplyExtras(product, request);
        if (await EmballageTypeErrorAsync(db, scope.GroupId, product, ct) is { } typeError)
            return Results.BadRequest(new ApiError(typeError));
        product.UpdatedBy = scope.UserId;
        product.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        await LogActivityAsync(db, scope, "product.update", product.Id, product.Name, ct);

        // CategoryId/SupplierId may just have changed above, and the navigations were never
        // loaded on the entity fetched at the top of this method - load whichever they now
        // point to before ToDto reads them.
        await LoadCategoryAndSupplierAsync(db, product, ct);

        return Results.Ok(ToDto(product));
    }

    /// <summary>
    /// Soft-deletes a product, matching run_soft_delete_migration.js. Sales history
    /// references products by id, so a hard delete would orphan past receipts.
    /// </summary>
    internal static async Task<IResult> DeleteProductAsync(
        string id, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var product = await db.Products
            .FirstOrDefaultAsync(p => p.Id == id && p.GroupId == scope.GroupId && p.DeletedAt == null, ct);

        if (product is null) return Results.NotFound(new ApiError("Produit introuvable"));

        product.DeletedAt = DateTime.UtcNow;
        product.DeletedBy = scope.UserId;
        product.IsActive = false;

        await db.SaveChangesAsync(ct);
        await LogActivityAsync(db, scope, "product.delete", product.Id, product.Name, ct);

        return Results.NoContent();
    }

    /// <summary>Moves stock by a signed amount and records the movement.</summary>
    internal static async Task<IResult> AdjustStockAsync(
        string id, AdjustStockRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        // One stock-moving write at a time for this shop (see ShopWriteLock).
        using var turn = await ShopWriteLock.AcquireAsync(scope.GroupId, ct);

        if (request.QuantityChanged == 0)
            return Results.BadRequest(new ApiError("La quantité doit être différente de zéro"));

        var product = await db.Products
            .Include(p => p.Category)
            .Include(p => p.Supplier)
            .FirstOrDefaultAsync(p => p.Id == id && p.GroupId == scope.GroupId && p.DeletedAt == null, ct);

        if (product is null) return Results.NotFound(new ApiError("Produit introuvable"));

        if (product.VenteLibre || product.StockIllimite)
            return Results.BadRequest(new ApiError("Ce produit n'a pas de suivi de stock"));

        var newQuantity = product.Quantity + request.QuantityChanged;
        if (newQuantity < 0)
            return Results.BadRequest(new ApiError(
                $"Stock insuffisant: {product.Quantity} en stock, {-request.QuantityChanged} demandés"));

        // A delivery of returnable crates names its supplier: the crates are also owed back to them.
        Supplier? deliveredBy = null;
        if (!string.IsNullOrWhiteSpace(request.SupplierId) && request.QuantityChanged > 0
            && request.MovementType == StockMovementTypes.Ajout && product.EmballageRecuperable)
        {
            deliveredBy = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == request.SupplierId && s.GroupId == scope.GroupId, ct);
            if (deliveredBy is null) return Results.BadRequest(new ApiError("Fournisseur introuvable"));
        }

        var previous = product.Quantity;
        product.Quantity = newQuantity;
        product.UpdatedBy = scope.UserId;
        product.UpdatedAt = DateTime.UtcNow;

        db.StockHistories.Add(new StockHistory
        {
            GroupId = scope.GroupId,
            ProductId = product.Id,
            MovementType = request.MovementType,
            PreviousQuantity = previous,
            QuantityChanged = request.QuantityChanged,
            NewQuantity = newQuantity,
            UnitCost = product.CostPrice,
            TotalCost = product.CostPrice * Math.Abs(request.QuantityChanged),
            Reason = request.Reason,
            ReferenceType = "adjustment",
            UserId = scope.UserId,
        });

        if (deliveredBy is not null)
        {
            // Counted like Stock > Emballages counts it: under the shared type when the product has
            // one, and in crates (a Vente Mixte product's stock is in units).
            var typeNom = product.EmballageTypeId is { } typeId
                ? await db.EmballageTypes.Where(t => t.Id == typeId && t.GroupId == scope.GroupId).Select(t => t.Nom).FirstOrDefaultAsync(ct)
                : null;
            var crates = product.VenteMixte && (product.FacteurConversion ?? 1) > 1
                ? Math.Floor(request.QuantityChanged * 4m / product.FacteurConversion!.Value) / 4m
                : request.QuantityChanged;
            if (crates > 0)
                db.EmballagesMouvements.Add(new EmballageMouvement
                {
                    GroupId = scope.GroupId,
                    ProductId = typeNom is null ? product.Id : product.EmballageTypeId!,
                    NomProduit = typeNom ?? product.Name,
                    Type = EmballageMouvementTypes.RecuFournisseur,
                    Quantite = crates,
                    SupplierId = deliveredBy.Id,
                    SupplierName = deliveredBy.Name,
                    Note = "Entrée en stock",
                    CreatedBy = scope.UserId,
                });
        }

        await db.SaveChangesAsync(ct);
        await LogActivityAsync(db, scope, "stock.adjust", product.Id,
            $"{product.Name}: {previous} -> {newQuantity}", ct);

        return Results.Ok(ToDto(product));
    }

    /// <summary>Movement history for one product, newest first.</summary>
    private static async Task<IResult> ProductHistoryAsync(
        string id, GroupScope scope, LonniiDbContext db, CancellationToken ct, int limit = 200)
    {
        var history = await db.StockHistories
            .Where(h => h.ProductId == id && h.GroupId == scope.GroupId)
            .OrderByDescending(h => h.CreatedAt)
            .Take(Math.Clamp(limit, 1, 1000))
            .Select(h => new StockHistoryDto(
                h.Id,
                h.ProductId,
                h.Product!.Name,
                h.MovementType,
                h.PreviousQuantity,
                h.QuantityChanged,
                h.NewQuantity,
                h.Reason,
                db.Users.Where(u => u.IdUser == h.UserId)
                    .Select(u => u.Username ?? u.Email).FirstOrDefault(),
                h.CreatedAt))
            .ToListAsync(ct);

        return Results.Ok(history);
    }

    /// <summary>
    /// "Mouvements de stock" on the Analyse tab: every movement in the group grouped by type,
    /// with how many movements, how much quantity, and how much cost each type accounts for -
    /// the breakdown <see cref="ProductHistoryAsync"/> cannot give since it is scoped to one
    /// product. <paramref name="categoryId"/> matches Analyse's own category filter, so the
    /// two stay in sync when narrowed to one category.
    /// </summary>
    private static async Task<IResult> MovementStatsAsync(
        DateOnly? dateDebut, DateOnly? dateFin, string? categoryId, string? supplierId, int? tzOffsetMinutes,
        GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var query = db.StockHistories.AsNoTracking().Where(h => h.GroupId == scope.GroupId);

        var (start, end) = Lonnii.Api.Features.Ventes.VentesEndpoints.LocalRangeToUtc(dateDebut, dateFin, tzOffsetMinutes);
        if (start is { } s) query = query.Where(h => h.CreatedAt >= s);
        if (end is { } e) query = query.Where(h => h.CreatedAt < e);
        if (!string.IsNullOrWhiteSpace(categoryId))
            query = query.Where(h => h.Product!.CategoryId == categoryId);
        if (!string.IsNullOrWhiteSpace(supplierId))
            query = query.Where(h => h.Product!.SupplierId == supplierId);

        var movements = await query
            .GroupBy(h => h.MovementType)
            .Select(g => new StockMovementStatDto(
                g.Key,
                g.Count(),
                g.Sum(h => Math.Abs(h.QuantityChanged)),
                g.Sum(h => h.TotalCost ?? 0)))
            .ToListAsync(ct);

        return Results.Ok(new StockMovementStatsResponse(movements));
    }

    /// <summary>
    /// The individual movements <see cref="MovementStatsAsync"/> only totals up - same filters,
    /// newest first, each one naming its product and that product's category, for the "Détail
    /// des Mouvements" table right below the per-type summary.
    /// </summary>
    private static async Task<IResult> MovementDetailsAsync(
        DateOnly? dateDebut, DateOnly? dateFin, string? categoryId, string? supplierId, int? tzOffsetMinutes,
        GroupScope scope, LonniiDbContext db, CancellationToken ct, int limit = 100)
    {
        var query = db.StockHistories.AsNoTracking()
            .Where(h => h.GroupId == scope.GroupId);

        var (start, end) = Lonnii.Api.Features.Ventes.VentesEndpoints.LocalRangeToUtc(dateDebut, dateFin, tzOffsetMinutes);
        if (start is { } s) query = query.Where(h => h.CreatedAt >= s);
        if (end is { } e) query = query.Where(h => h.CreatedAt < e);
        if (!string.IsNullOrWhiteSpace(categoryId))
            query = query.Where(h => h.Product!.CategoryId == categoryId);
        if (!string.IsNullOrWhiteSpace(supplierId))
            query = query.Where(h => h.Product!.SupplierId == supplierId);

        var movements = await query
            .OrderByDescending(h => h.CreatedAt)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(h => new StockMovementDetailDto(
                h.Id, h.ProductId, h.Product!.Name, h.Product.Category != null ? h.Product.Category.Name : null,
                h.Product.Supplier != null ? h.Product.Supplier.Name : null,
                h.MovementType, h.QuantityChanged, h.TotalCost, h.Reason, h.CreatedAt))
            .ToListAsync(ct);

        return Results.Ok(new StockMovementDetailsResponse(movements));
    }

    /// <summary>
    /// Sets or replaces a product's photo. Requires can_add_products or can_edit_products -
    /// see the route registration for why both are accepted.
    /// </summary>
    private static async Task<IResult> UploadProductImageAsync(
        string id, IFormFile file, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        if (!scope.Privileges.HasGestion(Priv.Gestion.AddProducts) &&
            !scope.Privileges.HasGestion(Priv.Gestion.EditProducts))
        {
            return Results.Json(new ApiError("Privilège insuffisant", Priv.Gestion.EditProducts),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var product = await db.Products
            .FirstOrDefaultAsync(p => p.Id == id && p.GroupId == scope.GroupId && p.DeletedAt == null, ct);
        if (product is null) return Results.NotFound(new ApiError("Produit introuvable"));

        var validation = ValidateUpload(file);
        if (validation is not null) return validation;

        string url;
        await using (var stream = file.OpenReadStream())
        {
            try
            {
                url = images.Save(ImageStorageService.Folders.Products, product.Id, stream, product.ImageUrl);
            }
            catch (InvalidImageException)
            {
                return Results.BadRequest(new ApiError("Le fichier n'est pas une image valide"));
            }
        }

        product.ImageUrl = url;
        product.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new ImageUploadResponse(url));
    }

    /// <summary>Removes a product's photo, leaving it with none.</summary>
    private static async Task<IResult> DeleteProductImageAsync(
        string id, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        if (!scope.Privileges.HasGestion(Priv.Gestion.AddProducts) &&
            !scope.Privileges.HasGestion(Priv.Gestion.EditProducts))
        {
            return Results.Json(new ApiError("Privilège insuffisant", Priv.Gestion.EditProducts),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var product = await db.Products
            .FirstOrDefaultAsync(p => p.Id == id && p.GroupId == scope.GroupId && p.DeletedAt == null, ct);
        if (product is null) return Results.NotFound(new ApiError("Produit introuvable"));

        images.DeleteIfOwned(product.ImageUrl);
        product.ImageUrl = null;
        product.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.NoContent();
    }

    /// <summary>
    /// Every category, active or not. The management dialog needs the inactive ones too,
    /// so a deactivated category can be reactivated; the product-filter dropdown filters
    /// them back out on the client side rather than here, since it also needs the ones
    /// with zero products still shown.
    /// </summary>
    private static async Task<IResult> ListCategoriesAsync(
        GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var categories = await db.Categories
            .Where(c => c.GroupId == scope.GroupId)
            .OrderBy(c => c.Name)
            .Select(c => new CategoryDto(
                c.Id, c.Name, c.Description, c.Color, c.Icon, c.ImageUrl, c.IsActive,
                db.Products.Count(p => p.CategoryId == c.Id && p.DeletedAt == null)))
            .ToListAsync(ct);

        return Results.Ok(categories);
    }

    internal static async Task<IResult> CreateCategoryAsync(
        SaveCategoryRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.BadRequest(new ApiError("Le nom de la catégorie est requis"));

        var name = request.Name.Trim();
        if (await db.Categories.AnyAsync(c => c.GroupId == scope.GroupId && c.Name == name, ct))
            return Results.Conflict(new ApiError("Cette catégorie existe déjà"));

        var category = new Category
        {
            GroupId = scope.GroupId,
            Name = name,
            Description = Blank(request.Description),
            Color = Blank(request.Color),
            Icon = Blank(request.Icon),
            IsActive = request.IsActive,
        };

        db.Categories.Add(category);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/api/stock/categories/{category.Id}", ToDto(category, productCount: 0));
    }

    /// <summary>Renames or restyles a category, and can reactivate one that was deactivated.</summary>
    private static async Task<IResult> UpdateCategoryAsync(
        string id, SaveCategoryRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var category = await db.Categories
            .FirstOrDefaultAsync(c => c.Id == id && c.GroupId == scope.GroupId, ct);
        if (category is null) return Results.NotFound(new ApiError("Catégorie introuvable"));

        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.BadRequest(new ApiError("Le nom de la catégorie est requis"));

        var name = request.Name.Trim();
        if (await db.Categories.AnyAsync(c => c.GroupId == scope.GroupId && c.Name == name && c.Id != id, ct))
            return Results.Conflict(new ApiError("Cette catégorie existe déjà"));

        category.Name = name;
        category.Description = Blank(request.Description);
        category.Color = Blank(request.Color);
        category.Icon = Blank(request.Icon);
        category.IsActive = request.IsActive;
        category.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        var productCount = await db.Products.CountAsync(p => p.CategoryId == id && p.DeletedAt == null, ct);
        return Results.Ok(ToDto(category, productCount));
    }

    /// <summary>
    /// Removes a category a shop does not want (e.g. "Électronique" in a pharmacy). Refused
    /// while any product still in stock (not soft-deleted) uses it; soft-deleted products
    /// that pointed at it simply lose their category.
    /// </summary>
    private static async Task<IResult> DeleteCategoryAsync(
        string id, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        var category = await db.Categories
            .FirstOrDefaultAsync(c => c.Id == id && c.GroupId == scope.GroupId, ct);
        if (category is null) return Results.NotFound(new ApiError("Catégorie introuvable"));

        var inUse = await db.Products.CountAsync(
            p => p.CategoryId == id && p.GroupId == scope.GroupId && p.DeletedAt == null, ct);
        if (inUse > 0)
            return Results.Conflict(new ApiError(
                $"Impossible de supprimer : {inUse} produit(s) utilisent encore cette catégorie. Changez-les de catégorie ou désactivez-la."));

        await db.Products.Where(p => p.CategoryId == id && p.GroupId == scope.GroupId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CategoryId, (string?)null), ct);

        images.DeleteIfOwned(category.ImageUrl);
        db.Categories.Remove(category);
        await db.SaveChangesAsync(ct);

        return Results.NoContent();
    }

    /// <summary>
    /// Sets or replaces a category's photo. There is no can_add_categories in the
    /// privilege catalogue (Lonnii Business gates all of category creation, editing and
    /// deletion on the single can_manage_categories privilege), so the image follows suit.
    /// </summary>
    private static async Task<IResult> UploadCategoryImageAsync(
        string id, IFormFile file, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        var category = await db.Categories
            .FirstOrDefaultAsync(c => c.Id == id && c.GroupId == scope.GroupId, ct);
        if (category is null) return Results.NotFound(new ApiError("Catégorie introuvable"));

        var validation = ValidateUpload(file);
        if (validation is not null) return validation;

        string url;
        await using (var stream = file.OpenReadStream())
        {
            try
            {
                url = images.Save(ImageStorageService.Folders.Categories, category.Id, stream, category.ImageUrl);
            }
            catch (InvalidImageException)
            {
                return Results.BadRequest(new ApiError("Le fichier n'est pas une image valide"));
            }
        }

        category.ImageUrl = url;
        category.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new ImageUploadResponse(url));
    }

    /// <summary>Removes a category's photo, leaving it with none.</summary>
    private static async Task<IResult> DeleteCategoryImageAsync(
        string id, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        var category = await db.Categories
            .FirstOrDefaultAsync(c => c.Id == id && c.GroupId == scope.GroupId, ct);
        if (category is null) return Results.NotFound(new ApiError("Catégorie introuvable"));

        images.DeleteIfOwned(category.ImageUrl);
        category.ImageUrl = null;
        category.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.NoContent();
    }

    private static async Task<IResult> ListSuppliersAsync(
        GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        await Bilan.ComptesAuxiliaires.EnsureSuppliersAsync(db, scope.GroupId, ct);
        var suppliers = await db.Suppliers
            .Where(s => s.GroupId == scope.GroupId)
            .OrderBy(s => s.Name)
            .Select(s => new SupplierDto(
                s.Id, s.Name, s.ContactPerson, s.Email, s.Phone, s.Address, s.City, s.Country,
                s.PaymentTerms, s.Notes, s.Rating, s.IsActive, s.MontantDu, null, s.CompteNumero))
            .ToListAsync(ct);

        // Emballages still to give back to each supplier (reçus - rendus), for the Fournisseurs window.
        var emballages = await db.EmballagesMouvements.AsNoTracking()
            .Where(m => m.GroupId == scope.GroupId && m.SupplierId != null
                && (m.Type == EmballageMouvementTypes.RecuFournisseur || m.Type == EmballageMouvementTypes.RetourFournisseur))
            .GroupBy(m => m.SupplierId!)
            .Select(g => new { SupplierId = g.Key, Solde = g.Sum(m => m.Quantite) })
            .ToDictionaryAsync(x => x.SupplierId, x => x.Solde, ct);
        if (emballages.Count > 0)
            suppliers = suppliers.Select(s => emballages.TryGetValue(s.Id, out var solde) ? s with { EmballagesARendre = solde } : s).ToList();

        return Results.Ok(suppliers);
    }

    internal static async Task<IResult> CreateSupplierAsync(
        SaveSupplierRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var validationError = ValidateSupplier(request);
        if (validationError is not null) return Results.BadRequest(new ApiError(validationError));

        var name = request.Name.Trim();
        if (await db.Suppliers.AnyAsync(s => s.GroupId == scope.GroupId && s.Name == name, ct))
            return Results.Conflict(new ApiError("Ce fournisseur existe déjà"));

        var supplier = new Supplier { GroupId = scope.GroupId };
        ApplySupplier(supplier, request);

        db.Suppliers.Add(supplier);
        await db.SaveChangesAsync(ct);
        await Bilan.ComptesAuxiliaires.EnsureSuppliersAsync(db, scope.GroupId, ct);

        return Results.Created($"/api/stock/suppliers/{supplier.Id}", ToDto(supplier));
    }

    private static async Task<IResult> UpdateSupplierAsync(
        string id, SaveSupplierRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var validationError = ValidateSupplier(request);
        if (validationError is not null) return Results.BadRequest(new ApiError(validationError));

        var supplier = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == id && s.GroupId == scope.GroupId, ct);
        if (supplier is null) return Results.NotFound(new ApiError("Fournisseur introuvable"));

        var name = request.Name.Trim();
        if (await db.Suppliers.AnyAsync(s => s.GroupId == scope.GroupId && s.Name == name && s.Id != id, ct))
            return Results.Conflict(new ApiError("Ce fournisseur existe déjà"));

        ApplySupplier(supplier, request);
        supplier.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(ToDto(supplier));
    }

    private static string? ValidateSupplier(SaveSupplierRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return "Le nom du fournisseur est requis";

        if (request.Rating is { } rating && rating is < 1 or > 5)
            return "La note doit être comprise entre 1 et 5";

        if (request.MontantDu < 0)
            return "Le montant dû ne peut pas être négatif";

        return null;
    }

    private static void ApplySupplier(Supplier supplier, SaveSupplierRequest request)
    {
        supplier.Name = request.Name.Trim();
        supplier.ContactPerson = Blank(request.ContactPerson);
        supplier.Email = Blank(request.Email);
        supplier.Phone = Blank(request.Phone);
        supplier.Address = Blank(request.Address);
        supplier.City = Blank(request.City);
        supplier.Country = Blank(request.Country);
        supplier.PaymentTerms = Blank(request.PaymentTerms);
        supplier.Notes = Blank(request.Notes);
        supplier.Rating = request.Rating;
        supplier.IsActive = request.IsActive;
        supplier.MontantDu = request.MontantDu;
    }

    private static SupplierDto ToDto(Supplier s) => new(
        s.Id, s.Name, s.ContactPerson, s.Email, s.Phone, s.Address, s.City, s.Country,
        s.PaymentTerms, s.Notes, s.Rating, s.IsActive, s.MontantDu, null, s.CompteNumero);

    /// <summary>
    /// Checks SKU and barcode uniqueness within the group before the database does, so the
    /// client gets a readable message instead of a constraint violation.
    /// </summary>
    private static async Task<string?> IsDuplicateAsync(
        LonniiDbContext db, string groupId, string name, string? sku, string? barcode, string? excludeId, CancellationToken ct)
    {
        // An inactive product is hidden from the shop's lists, so its name is free to reuse.
        // SKU and barcode below stay strict: a scanner must never match two products.
        var normalizedName = name.Trim().ToLowerInvariant();
        if (await db.Products.AnyAsync(
                p => p.GroupId == groupId && p.Id != excludeId && p.DeletedAt == null && p.IsActive &&
                     p.Name.ToLower() == normalizedName, ct))
            return $"Un produit nommé \"{name.Trim()}\" existe déjà";

        sku = Blank(sku);
        barcode = Blank(barcode);

        if (sku is not null && await db.Products.AnyAsync(
                p => p.GroupId == groupId && p.Sku == sku && p.Id != excludeId && p.DeletedAt == null, ct))
            return $"Le SKU \"{sku}\" est déjà utilisé par un autre produit";

        if (barcode is not null && await db.Products.AnyAsync(
                p => p.GroupId == groupId && p.Barcode == barcode && p.Id != excludeId && p.DeletedAt == null, ct))
            return $"Le code-barres \"{barcode}\" est déjà utilisé par un autre produit";

        return null;
    }

    /// <summary>Records an entry in the Stock activity feed the Audit screen reads.</summary>
    private static async Task LogActivityAsync(
        LonniiDbContext db, GroupScope scope, string action, string targetId, string details, CancellationToken ct)
    {
        db.StockUserActivities.Add(new StockUserActivity
        {
            GroupId = scope.GroupId,
            UserId = scope.UserId,
            Action = action,
            TargetId = targetId,
            Details = details,
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Treats an empty or whitespace string as absent, so blanks do not collide on unique indexes.</summary>
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Checks an uploaded file before it reaches <see cref="ImageStorageService"/>: present,
    /// not empty, not absurdly large, and declaring an image content type. The service
    /// itself still verifies the bytes actually decode as an image - a renamed .exe with
    /// an image/jpeg header would sail through this check but fail that one.
    /// </summary>
    private static IResult? ValidateUpload(IFormFile file)
    {
        if (file.Length == 0)
            return Results.BadRequest(new ApiError("Aucun fichier reçu"));

        if (file.Length > ImageStorageService.MaxUploadBytes)
        {
            var maxMb = ImageStorageService.MaxUploadBytes / (1024 * 1024);
            return Results.BadRequest(new ApiError($"L'image dépasse la taille maximale de {maxMb} Mo"));
        }

        if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new ApiError("Le fichier doit être une image"));

        return null;
    }

    /// <summary>
    /// Loads a tracked product's Category/Supplier navigations if they are not already
    /// loaded - EF Core does not populate these on an entity that was just added or fetched
    /// without an explicit Include, and <see cref="ToDto(Product)"/> needs them to name
    /// either one.
    /// </summary>
    private static async Task LoadCategoryAndSupplierAsync(LonniiDbContext db, Product product, CancellationToken ct)
    {
        var entry = db.Entry(product);
        if (product.CategoryId is not null && !entry.Reference(p => p.Category).IsLoaded)
            await entry.Reference(p => p.Category).LoadAsync(ct);
        if (product.SupplierId is not null && !entry.Reference(p => p.Supplier).IsLoaded)
            await entry.Reference(p => p.Supplier).LoadAsync(ct);
    }

    private static CategoryDto ToDto(Category c, int productCount) => new(
        c.Id, c.Name, c.Description, c.Color, c.Icon, c.ImageUrl, c.IsActive, productCount);

    private static ProductDto ToDto(Product p) => new(
        p.Id, p.Name, p.Description, p.Sku, p.Barcode,
        p.CategoryId, p.Category != null ? p.Category.Name : null,
        p.SupplierId, p.Supplier != null ? p.Supplier.Name : null,
        p.Quantity, p.MinimumThreshold, p.CostPrice, p.Price, p.PrixFixe,
        p.VenteLibre, p.StockIllimite, p.UniteAffichage,
        p.IsActive, p.StorageLocation, p.ExpiryDate, p.ImageUrl ?? p.LegacyImagePath, p.UpdatedAt,
        NormaliseType(p.TypeProduit), p.MarginPercentage,
        p.VenteMixte, p.UniteVente, p.FacteurConversion, p.PrixVenteDetail,
        p.EffortGuerre, p.EmballageRecuperable, p.ConsigneMontant,
        p.PrixQuart, p.PrixDemi, p.PrixTroisQuarts, p.FractionOuverte, p.EmballageContenance, p.EmballageTypeId,
        p.VenteMixte ? VenteMixteModes.Normalize(p.VenteMixteMode) : null);

    /// <summary>Effort de guerre, consigne and fraction prices. A null field is one the client
    /// did not send (the phone, an older desktop): it keeps the stored value. 0 clears it.</summary>
    private static void ApplyExtras(Product product, SaveProductRequest request)
    {
        static decimal? Amount(decimal? sent, decimal? stored) =>
            sent is null ? stored : sent > 0 ? sent : null;

        product.EffortGuerre = Amount(request.EffortGuerre, product.EffortGuerre);
        product.EmballageRecuperable = request.EmballageRecuperable ?? product.EmballageRecuperable;
        product.ConsigneMontant = Amount(request.ConsigneMontant, product.ConsigneMontant);
        if (request.EmballageContenance is { } contenance)
            product.EmballageContenance = contenance > 0 ? contenance : null;
        if (request.EmballageTypeId is { } typeId)
            product.EmballageTypeId = string.IsNullOrWhiteSpace(typeId) ? null : typeId.Trim();
        if (!product.EmballageRecuperable) { product.ConsigneMontant = null; product.EmballageContenance = null; product.EmballageTypeId = null; }

        // Fractions sell a part of the base unit; a Vente Mixte product already has its own
        // second unit, so it never takes them.
        product.PrixQuart = product.VenteMixte ? null : Amount(request.PrixQuart, product.PrixQuart);
        product.PrixDemi = product.VenteMixte ? null : Amount(request.PrixDemi, product.PrixDemi);
        product.PrixTroisQuarts = product.VenteMixte ? null : Amount(request.PrixTroisQuarts, product.PrixTroisQuarts);

        // Caisse or bouteille at the till: null keeps it (a client that does not know the field).
        if (request.VenteMixteMode is { } mode) product.VenteMixteMode = VenteMixteModes.Normalize(mode);
        if (!product.VenteMixte) product.VenteMixteMode = null;
    }

    /// <summary>A crate in an interchangeable-emballage group: the group must exist in this
    /// shop, and the crate must keep the group's contenance (a crate of 12 is not one of 16).</summary>
    private static async Task<string?> EmballageTypeErrorAsync(LonniiDbContext db, string groupId, Product product, CancellationToken ct)
    {
        if (product.EmballageTypeId is not { } typeId) return null;
        var typeNom = await db.EmballageTypes.Where(t => t.Id == typeId && t.GroupId == groupId).Select(t => t.Nom).FirstOrDefaultAsync(ct);
        if (typeNom is null) return "Ce groupe d'emballages interchangeables n'existe plus. Choisissez-en un autre.";
        var others = await db.Products
            .Where(p => p.GroupId == groupId && p.DeletedAt == null && p.EmballageRecuperable
                && p.EmballageTypeId == typeId && p.Id != product.Id)
            .ToListAsync(ct);
        if (others.Count == 0 || EmballagesEndpoints.ContenanceError([.. others, product]) is null) return null;
        var size = others[0].EmballageContenance is { } c ? $"caisses de {c}" : "contenance non indiquée";
        return $"{product.Name} ne peut pas être interchangeable avec « {typeNom} » ({size}) : seules des caisses de même contenance "
            + "sont interchangeables. Gardez la même contenance, ou choisissez un autre groupe.";
    }

    private static string? ExtrasError(SaveProductRequest r)
    {
        if (r.EffortGuerre is < 0) return "L'effort de guerre ne peut pas être négatif";
        if (r.ConsigneMontant is < 0) return "La consigne ne peut pas être négative";
        if (r.EmballageContenance is < 0 or > 10000) return "Contenance de l'emballage invalide";
        if (r.PrixQuart is < 0 || r.PrixDemi is < 0 || r.PrixTroisQuarts is < 0)
            return "Le prix d'une fraction ne peut pas être négatif";
        return null;
    }

    /// <summary>An unknown or missing type is stored and reported as produit fini - the only
    /// value that keeps a product sellable, which is what it was before the column existed.</summary>
    private static string NormaliseType(string? type) =>
        type is not null && ProductTypes.All.Contains(type) ? type : ProductTypes.Marchandise;

    /// <summary>A Vente Mixte product needs the bulk unit's name, a conversion factor of at
    /// least 2 (otherwise it is just the base unit again), and its own price - mirrors the
    /// fields the source app marks <c>required</c> once vente_mixte is checked.</summary>
    private static string? VenteMixteError(SaveProductRequest request)
    {
        if (!request.VenteMixte) return null;
        if (string.IsNullOrWhiteSpace(request.UniteVente))
            return "L'unité de vente en gros est requise pour la vente mixte";
        if (request.FacteurConversion is not { } factor || factor < 2)
            return "Le facteur de conversion doit être d'au moins 2 pour la vente mixte";
        if (request.PrixVenteDetail is not { } detail || detail < 0)
            return "Le prix de vente au détail doit être précisé pour la vente mixte";
        return null;
    }
}
