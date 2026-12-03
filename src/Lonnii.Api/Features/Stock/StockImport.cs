using Lonnii.Api.Features.Auth;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Stock;

/// <summary>What became of one product copied into a shop.</summary>
public enum ImportOutcome { Created, AlreadyThere, Failed }

/// <summary>
/// Copies a product from one shop into another ("Dupliquer Stock" in the dashboard). Run on our
/// server for a phone-only shop and on the shop's own computer for any other (as a
/// <see cref="RemoteCommandTypes.ProductImport"/> request), through the Stock screen's own handlers:
/// same checks, same stock history. Category and supplier travel by name, since their ids are the
/// source shop's: one with that name in the shop is used, otherwise it is created.
/// </summary>
internal static class StockImport
{
    public static async Task<(ImportOutcome Outcome, string? ProductId, string? Message)> ImportAsync(
        SaveProductRequest product, SaveCategoryRequest? category, SaveSupplierRequest? supplier,
        GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var name = product.Name?.Trim();
        if (string.IsNullOrEmpty(name)) return (ImportOutcome.Failed, null, "Produit sans nom.");

        // Copying twice (a second click, a retry) must not double the stock: a product of that name
        // already in the shop is left as it is.
        var lower = name.ToLowerInvariant();
        var existing = await db.Products.AsNoTracking()
            .Where(p => p.GroupId == scope.GroupId && p.DeletedAt == null && p.Name.ToLower() == lower)
            .Select(p => p.Id)
            .FirstOrDefaultAsync(ct);
        if (existing is not null) return (ImportOutcome.AlreadyThere, existing, null);

        var categoryId = category is null ? null : await CategoryIdAsync(category, scope, db, ct);
        var supplierId = supplier is null ? null : await SupplierIdAsync(supplier, scope, db, ct);

        // The source shop's barcodes and SKUs may clash with this shop's own; the name is what matters.
        var result = await StockEndpoints.CreateProductAsync(
            product with { Name = name, CategoryId = categoryId, SupplierId = supplierId, EmballageTypeId = null },
            scope, db, ct);

        if ((result as IValueHttpResult)?.Value is ProductDto created) return (ImportOutcome.Created, created.Id, null);

        // A barcode or SKU already used here: try once more without them.
        if ((result as IStatusCodeHttpResult)?.StatusCode == StatusCodes.Status409Conflict
            && (product.Barcode is not null || product.Sku is not null))
        {
            result = await StockEndpoints.CreateProductAsync(
                product with { Name = name, CategoryId = categoryId, SupplierId = supplierId, EmballageTypeId = null, Barcode = null, Sku = null },
                scope, db, ct);
            if ((result as IValueHttpResult)?.Value is ProductDto retried) return (ImportOutcome.Created, retried.Id, null);
        }

        return (ImportOutcome.Failed, null, ((result as IValueHttpResult)?.Value as ApiError)?.Error ?? "Produit refusé.");
    }

    private static async Task<string?> CategoryIdAsync(SaveCategoryRequest category, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var name = category.Name?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        var lower = name.ToLowerInvariant();
        var found = await db.Categories.AsNoTracking()
            .Where(c => c.GroupId == scope.GroupId && c.Name.ToLower() == lower)
            .Select(c => c.Id).FirstOrDefaultAsync(ct);
        if (found is not null) return found;

        var created = await StockEndpoints.CreateCategoryAsync(category with { Name = name, IsActive = true }, scope, db, ct);
        return ((created as IValueHttpResult)?.Value as CategoryDto)?.Id;
    }

    private static async Task<string?> SupplierIdAsync(SaveSupplierRequest supplier, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var name = supplier.Name?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        var lower = name.ToLowerInvariant();
        var found = await db.Suppliers.AsNoTracking()
            .Where(s => s.GroupId == scope.GroupId && s.Name.ToLower() == lower)
            .Select(s => s.Id).FirstOrDefaultAsync(ct);
        if (found is not null) return found;

        // What the source shop owed this supplier is not this shop's debt.
        var created = await StockEndpoints.CreateSupplierAsync(supplier with { Name = name, IsActive = true, MontantDu = 0 }, scope, db, ct);
        return ((created as IValueHttpResult)?.Value as SupplierDto)?.Id;
    }

    // --- Reading the source shop -------------------------------------------------------------

    /// <summary>The product as a Stock-screen request, ready to be created in another shop.</summary>
    public static SaveProductRequest ToRequest(Product p, bool resetQuantity) => new(
        Name: p.Name,
        Price: p.Price,
        Description: p.Description,
        Sku: p.Sku,
        Barcode: p.Barcode,
        Quantity: resetQuantity || p.StockIllimite ? 0 : Math.Max(0, p.Quantity),
        MinimumThreshold: p.MinimumThreshold,
        CostPrice: p.CostPrice,
        PrixFixe: p.PrixFixe,
        VenteLibre: p.VenteLibre,
        StockIllimite: p.StockIllimite,
        UniteAffichage: p.UniteAffichage,
        StorageLocation: p.StorageLocation,
        ExpiryDate: p.ExpiryDate,
        TypeProduit: p.TypeProduit,
        MarginPercentage: p.MarginPercentage,
        VenteMixte: p.VenteMixte,
        UniteVente: p.UniteVente,
        FacteurConversion: p.FacteurConversion,
        PrixVenteDetail: p.PrixVenteDetail,
        EffortGuerre: p.EffortGuerre,
        EmballageRecuperable: p.EmballageRecuperable,
        ConsigneMontant: p.ConsigneMontant,
        PrixQuart: p.PrixQuart,
        PrixDemi: p.PrixDemi,
        PrixTroisQuarts: p.PrixTroisQuarts,
        EmballageContenance: p.EmballageContenance,
        VenteMixteMode: p.VenteMixteMode);

    public static SaveCategoryRequest ToRequest(Category c) => new(c.Name, c.Description, c.Color, c.Icon);

    public static SaveSupplierRequest ToRequest(Supplier s) => new(
        s.Name, s.ContactPerson, s.Email, s.Phone, s.Address, s.City, s.Country, s.PaymentTerms, s.Notes, s.Rating);
}
