namespace Lonnii.Data.Entities;

/// <summary>
/// Values stored in <see cref="Vente.StatutPaiement"/>.
///
/// <para>
/// Two vocabularies are in play. The desktop writes the French ones below. The live
/// PostgreSQL <c>ventes.payment_status</c> holds English - <c>paid</c>, <c>partial</c>,
/// <c>pending</c> - alongside a French <c>annule</c>, and its column DEFAULT is
/// <c>completed</c>, a value that appears in no row and that Lonnii Business's own
/// converter does not translate either. Anything reading that table must go through
/// <see cref="Normalise"/> rather than comparing strings directly.
/// </para>
/// </summary>
public static class StatutPaiement
{
    public const string EnAttente = "en_attente";
    public const string Partiel = "partiel";
    public const string Paye = "paye";
    public const string Annule = "annule";

    /// <summary>Spellings found in the live database, mapped onto the values above.</summary>
    private static readonly Dictionary<string, string> Legacy = new(StringComparer.OrdinalIgnoreCase)
    {
        ["paid"] = Paye,
        // The live column's DEFAULT. Nothing writes it deliberately, and no row currently
        // holds it, but a row inserted without an explicit status would - and a sale that
        // silently read as unpaid would be worse than one read as paid.
        ["completed"] = Paye,
        ["partial"] = Partiel,
        ["pending"] = EnAttente,
        ["cancelled"] = Annule,
        ["canceled"] = Annule,
    };

    /// <summary>
    /// Turns whatever is stored into one of the four values above. Unknown input is
    /// returned unchanged rather than guessed at, so it surfaces instead of becoming "paid".
    /// </summary>
    public static string Normalise(string? statut) =>
        statut is null ? EnAttente
        : Legacy.TryGetValue(statut, out var known) ? known
        : statut;
}

/// <summary>Values stored in <see cref="Vente.ModePaiement"/> and payment records.</summary>
public static class ModePaiement
{
    public const string Cash = "cash";
    public const string MobileMoney = "mobile_money";
    public const string Carte = "carte";
    public const string Virement = "virement";
    public const string Cheque = "cheque";

    /// <summary>Set on <see cref="Vente.ModePaiement"/> only, when the sale was paid with more
    /// than one method at checkout. Never on a payment row: each part keeps its real method.</summary>
    public const string Mixte = "mixte";

    // Reserved for the wallet providers (Features/Payments); nothing records them yet.
    public const string GooglePay = "google_pay";
    public const string ApplePay = "apple_pay";
    public const string PayPal = "paypal";
}

/// <summary>
/// A sale. Ported from the current <c>ventes</c> table in setup_ventes_tables.sql - the
/// multi-item version with its own line items and payment records, not the older
/// single-product <c>ventes</c> defined in gestion_stock_schema.sql.
/// </summary>
public class Vente
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;

    /// <summary>Human-readable reference, e.g. <c>V2026-00042</c>. Unique within a group.</summary>
    public string NumeroVente { get; set; } = string.Empty;

    public DateTime DateVente { get; set; } = DateTime.UtcNow;

    public string? ClientNom { get; set; }
    public string? ClientTelephone { get; set; }
    public string? ClientEmail { get; set; }

    /// <summary>The serveur who served this sale, when the shop uses the field. Desktop-only
    /// column (db/postgres/029_serveurs.sql).</summary>
    public string? ServeurId { get; set; }

    /// <summary>The serveur's name as it was at the time of the sale, so renaming or removing a
    /// serveur later does not rewrite old receipts or move their sales in the stats.</summary>
    public string? ServeurNom { get; set; }

    /// <summary>What the customer owes, TVA included when the till added it.</summary>
    public decimal MontantTotal { get; set; }

    /// <summary>
    /// The TVA the till added on top of HT prices, and the rate it used - both null when the
    /// workspace's prices already include TVA. Stored with the sale rather than read from
    /// the settings at print time, so changing the rate later cannot rewrite an old receipt.
    /// Desktop-only columns (db/postgres/010_tva_ajoutee.sql).
    /// </summary>
    public decimal? TvaRate { get; set; }

    public decimal? TvaAmount { get; set; }

    /// <summary>Prélèvement: a percentage of the HT amount added on top, printed after the TVA.
    /// Rate and amount stored with the sale, like the TVA. Desktop-only (030_invoice_extras.sql).</summary>
    public decimal? PrelevementRate { get; set; }

    public decimal? PrelevementAmount { get; set; }

    /// <summary>Sum of the products' effort de guerre for this sale, added on top.</summary>
    public decimal? EffortGuerreAmount { get; set; }

    /// <summary>Deposit charged for returnable packaging (consigne), added on top.</summary>
    public decimal? ConsigneAmount { get; set; }

    /// <summary>Delivery fee for the whole sale, added on top.</summary>
    public decimal? LivraisonAmount { get; set; }

    /// <summary>Returnable packaging taken with this sale (whole units of emballage products),
    /// when the shop tracks emballages. Null = not tracked.</summary>
    public decimal? EmballagesPris { get; set; }

    /// <summary>Empty packaging the client brought back at this sale.</summary>
    public decimal? EmballagesRendus { get; set; }

    /// <summary>Emballages taken on this sale that the client's credit covered.</summary>
    public decimal? EmballagesCredit { get; set; }

    /// <summary>The client's emballage credit left after this sale, for the receipt.</summary>
    public decimal? EmballagesCreditRestant { get; set; }

    /// <summary>Empties the client already owed before this sale (net of any credit), so the reçu and
    /// facture can print the client's total still to bring back, old ones included - also on a reprint.</summary>
    public decimal? EmballagesDusAvant { get; set; }

    /// <summary>Consigne given back for those empties, taken off this sale's total.</summary>
    public decimal? ConsigneRendue { get; set; }

    /// <summary>
    /// What has been paid so far, summed from <see cref="Paiements"/> rather than stored.
    ///
    /// <para>
    /// The live database has no such column - Lonnii Business computes it as
    /// SUM(paiements_ventes.montant) on every read. Storing a copy here would give the same
    /// number two sources of truth, and while the web app and the desktop both write to
    /// that database a sale recorded by one would read back wrong in the other.
    /// </para>
    /// <para>
    /// Not translatable to SQL: a query that needs this must either include
    /// <see cref="Paiements"/> or project <c>v.Paiements.Sum(p =&gt; p.Montant)</c> itself.
    /// </para>
    /// </summary>
    public decimal MontantPaye => Paiements.Sum(p => p.Montant);

    /// <summary>What is still owed. Derived, for the same reason as <see cref="MontantPaye"/>.</summary>
    public decimal MontantRestant => MontantTotal - MontantPaye;

    /// <summary>One of <see cref="Entities.StatutPaiement"/>.</summary>
    public string StatutPaiement { get; set; } = Entities.StatutPaiement.EnAttente;

    /// <summary>One of <see cref="Entities.ModePaiement"/>.</summary>
    public string? ModePaiement { get; set; }

    public string? Notes { get; set; }

    /// <summary>
    /// True when the customer overpaid and is owed a credit note. Mirrors the avoir
    /// columns added in add_avoir_solded_columns.sql.
    /// </summary>
    public bool IsAvoirSolded { get; set; }

    public DateTime? AvoirSoldedAt { get; set; }

    /// <summary>Id of the user who settled the avoir, if any. Mirrors the live <c>avoir_solded_by</c> column.</summary>
    public string? AvoirSoldedBy { get; set; }

    /// <summary>
    /// Credit owed to the client after an overpayment - set when a payment (or the sale
    /// itself) exceeds <see cref="MontantTotal"/>. Mirrors the live <c>avoir_amount</c>
    /// column, which has no CREATE TABLE in the repo (see lonnii-live-schema-drift memory);
    /// its shape is inferred from backend/routes/ventes.js.
    /// </summary>
    public decimal AvoirAmount { get; set; }

    /// <summary>True whenever <see cref="AvoirAmount"/> is positive. Stored separately,
    /// same as the live column, rather than derived - Lonnii Business writes both together.</summary>
    public bool IsAvoir { get; set; }

    /// <summary>Reason given when the sale was cancelled through <c>PUT /annuler</c>.</summary>
    public string? CancellationReason { get; set; }

    public DateTime? CancelledAt { get; set; }

    /// <summary>
    /// Id of the user who cancelled the sale. Lonnii Business has no equivalent column -
    /// its own <c>PUT /:id/annuler</c> never records who clicked cancel, only the motif -
    /// so this is desktop-only, added by <c>db/postgres/002_desktop_columns.sql</c> for the
    /// live database the same way <see cref="AvoirSoldedBy"/> already is.
    /// </summary>
    public string? CancelledBy { get; set; }

    /// <summary>
    /// Client-supplied key that makes retrying a sale safe. Mirrors
    /// add_ventes_idempotency_key.sql; important here because a flaky local network
    /// makes a till retry more likely than on the web.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>The caisse session this sale was rung up in, when one was open.</summary>
    public int? CaisseId { get; set; }

    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<VenteItem> Items { get; set; } = [];
    public ICollection<PaiementVente> Paiements { get; set; } = [];
}

/// <summary>A sale line item. Ported from <c>ventes_items</c>.</summary>
public class VenteItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string VenteId { get; set; } = string.Empty;

    /// <summary>Null when the product was later deleted; <see cref="NomProduit"/> preserves the name.</summary>
    public string? ProductId { get; set; }

    /// <summary>Product name captured at sale time, so history survives product edits.</summary>
    public string NomProduit { get; set; } = string.Empty;

    public int Quantite { get; set; }
    public decimal PrixUnitaire { get; set; }
    public decimal PrixTotal { get; set; }

    public decimal Discount { get; set; }

    /// <summary>Either <c>percentage</c> or <c>amount</c>. Source: add_discount_type_to_ventes_items.sql.</summary>
    public string DiscountType { get; set; } = "percentage";

    /// <summary>The unit this line was sold in - only set for a Vente Mixte product's bulk or
    /// base unit (e.g. "Carton", "unité"). Null for every ordinary product.</summary>
    public string? Unite { get; set; }

    /// <summary>A fraction of one unit sold on top of <see cref="Quantite"/>, in quarters (1 = ¼,
    /// 2 = ½, 3 = ¾): 1 caisse and a half is Quantite 1, Quarts 2. Null for a whole-unit line.</summary>
    public int? Quarts { get; set; }

    /// <summary>The price charged for <see cref="Quarts"/>, already inside <see cref="PrixTotal"/>.</summary>
    public decimal? PrixFraction { get; set; }

    /// <summary>Consigne charged on this line (all its units), so a later refund follows
    /// what this product's deposit actually was.</summary>
    public decimal? Consigne { get; set; }

    /// <summary>Returnable packaging handed over with this line (whole units).</summary>
    public decimal? EmballagesPris { get; set; }

    /// <summary>Of <see cref="EmballagesPris"/>, how many the client's emballage credit covered
    /// (empties already left at the shop): no consigne is charged on those.</summary>
    public decimal? EmballagesCredit { get; set; }

    /// <summary>The product's emballage size at the time of the sale ("de 12"), kept with the line.</summary>
    public int? EmballageContenance { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Vente? Vente { get; set; }
}

/// <summary>A payment against a sale. Ported from <c>paiements_ventes</c>.</summary>
public class PaiementVente
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string VenteId { get; set; } = string.Empty;
    public decimal Montant { get; set; }

    /// <summary>One of <see cref="Entities.ModePaiement"/>.</summary>
    public string ModePaiement { get; set; } = Entities.ModePaiement.Cash;

    public DateTime DatePaiement { get; set; } = DateTime.UtcNow;
    public string? Reference { get; set; }
    public string? Notes { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Vente? Vente { get; set; }
}

/// <summary>
/// One "Paiement Groupé": several unpaid factures settled together, with the single receipt
/// that covers them. Ported from <c>groupe_payments</c> (add_groupe_payments_table.sql,
/// add_avoir_to_groupe_payments.sql, add_partial_change_to_groupe_payments.sql); the three
/// avoir-settling columns have no CREATE in the repo - inferred from <c>POST /solder-avoir</c>.
///
/// <para>
/// The individual payments are ordinary <see cref="PaiementVente"/> rows, so every sale's own
/// history stays correct; this row only exists so the combined receipt can be reprinted and
/// so an avoir created by overpaying the group has somewhere to live (it belongs to the
/// group, not to any one of its factures).
/// </para>
/// <para>
/// Lonnii Business's <c>created_by</c> is an INTEGER and is filled with <c>parseInt</c> of a
/// GUID user id, which is garbage for most users. It is left unmapped here (it stays NULL):
/// <see cref="CaissierName"/> is what the receipt shows and each underlying payment already
/// records its own author.
/// </para>
/// </summary>
public class GroupePayment
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;
    public string? ClientName { get; set; }
    public string? CaissierName { get; set; }

    /// <summary>The factures settled, as the live <c>uuid[]</c>. SQLite has no arrays, so it
    /// stores them as a comma-separated string (see <c>LonniiDbContext.ApplyArrayConverter</c>).</summary>
    public Guid[] FactureIds { get; set; } = [];

    /// <summary>JSON array of <c>{facture_id, numero_vente, montant}</c> - the lines of the receipt.</summary>
    public string FacturesData { get; set; } = "[]";

    /// <summary>What the factures still owed when they were settled.</summary>
    public decimal TotalAmount { get; set; }

    /// <summary>What the client really paid: <see cref="TotalAmount"/> plus any avoir kept.</summary>
    public decimal MontantPaye { get; set; }

    /// <summary>Credit owed to the client when they could not be given their full change.</summary>
    public decimal AvoirAmount { get; set; }

    /// <summary>Part of the change handed back immediately when an avoir was kept for the rest.</summary>
    public decimal PartialChangeGiven { get; set; }

    public string ModePaiement { get; set; } = Entities.ModePaiement.Cash;
    public bool IsAvoirSolded { get; set; }
    public DateTime? AvoirSoldedAt { get; set; }
    public string? AvoirSoldedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Cash register session status.</summary>
public static class CaisseStatus
{
    public const string Open = "open";
    public const string Closed = "closed";
}

/// <summary>
/// A cash register session. Ported from <c>caisses</c>. A group allows only one open
/// session per user, enforced by a filtered unique index in the source schema and
/// reproduced in <c>LonniiDbContext</c>.
/// </summary>
public class Caisse : ISyncable
{
    public int Id { get; set; }
    public string SyncId { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;

    /// <summary>User name captured at opening time, so closed sessions read correctly later.</summary>
    public string UserName { get; set; } = string.Empty;

    public DateTime DateOuverture { get; set; } = DateTime.UtcNow;

    /// <summary>Sum of <see cref="MontantInitialCash"/> and <see cref="MontantInitialMobile"/>,
    /// kept as its own column (rather than computed) because the live database already
    /// stores it that way - backend/routes/ventes.js's own <c>INSERT INTO caisses</c> writes
    /// all three columns itself instead of deriving one from the other two.</summary>
    public decimal MontantInitial { get; set; }

    /// <summary>The float's cash portion, counted into the physical drawer - the only part
    /// that matters for <see cref="Ecart"/>, since a mobile-money float is not something
    /// anyone can miscount at closing time.</summary>
    public decimal MontantInitialCash { get; set; }

    /// <summary>The float's mobile-money portion, if the till also opens with a mobile-money
    /// balance to work from (e.g. giving change on a mobile payment).</summary>
    public decimal MontantInitialMobile { get; set; }

    /// <summary>The float's card-account portion, if the till also opens with a running card
    /// balance to reconcile - same idea as <see cref="MontantInitialMobile"/>, just for the
    /// card terminal's account rather than a mobile-money one.</summary>
    public decimal MontantInitialCarte { get; set; }

    public DateTime? DateFermeture { get; set; }

    /// <summary>Cash counted at closing.</summary>
    public decimal? MontantFinal { get; set; }

    /// <summary>
    /// Mobile-money balance found at closing. New to the desktop: Lonnii Business counts cash
    /// only. Null for any session closed without it, whose <see cref="Ecart"/> is then cash only;
    /// otherwise the écart covers both - see CaisseEndpoints.FermerAsync.
    /// </summary>
    public decimal? MontantFinalMobile { get; set; }

    /// <summary>Card-account balance found at closing, same treatment as
    /// <see cref="MontantFinalMobile"/> but for <see cref="MontantInitialCarte"/>.</summary>
    public decimal? MontantFinalCarte { get; set; }

    public int TotalVentes { get; set; }
    public decimal TotalChiffreAffaires { get; set; }
    public decimal TotalEncaisse { get; set; }
    public decimal TotalAvoir { get; set; }
    public decimal TotalRestant { get; set; }

    public decimal PaiementCash { get; set; }
    public decimal PaiementMobile { get; set; }
    public decimal PaiementCarte { get; set; }
    public decimal PaiementAutres { get; set; }

    /// <summary>Counted minus expected: cash, plus mobile money when <see cref="MontantFinalMobile"/>
    /// was counted. Resolving a non-zero écart needs can_resolve_caisse_ecart.</summary>
    public decimal Ecart { get; set; }

    public bool EcartResolved { get; set; }
    public string? EcartResolvedBy { get; set; }
    public DateTime? EcartResolvedAt { get; set; }
    public string? EcartResolutionNote { get; set; }

    /// <summary>One of <see cref="CaisseStatus"/>.</summary>
    public string Status { get; set; } = CaisseStatus.Open;

    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Cash movements that are not ordinary sale payments. Ported from <c>caisse_transactions</c>:
/// <c>entree</c> is money in (settling an older invoice), <c>sortie</c> is money out
/// (refunding an avoir).
/// </summary>
public class CaisseTransaction : ISyncable
{
    public int Id { get; set; }
    public string SyncId { get; set; } = Guid.NewGuid().ToString();
    public int CaisseId { get; set; }
    public string GroupId { get; set; } = string.Empty;

    /// <summary>Either <c>entree</c> or <c>sortie</c>.</summary>
    public string Type { get; set; } = "entree";

    public decimal Montant { get; set; }
    public string? Description { get; set; }

    /// <summary>E.g. <c>facture_anterieure</c>, <c>avoir_solde</c>, <c>adjustment</c>.</summary>
    public string? Category { get; set; }

    public string? ModePaiement { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Caisse? Caisse { get; set; }
}

/// <summary>
/// Receipt and invoice configuration for one group - what "Paramètre Reçu et Facture"
/// edits, and what <c>VenteReceiptDialog</c> prints.
///
/// <para>
/// Every property below is a column that exists in Lonnii Business's own
/// <c>ventes_parametres</c>: <c>create_ventes_parametres_table.sql</c> for the first five,
/// then <c>add_facture_text_columns.sql</c>, <c>add_receipt_footer_text.sql</c>,
/// <c>add_avoir_notice_columns.sql</c> and <c>add_font_config_columns.sql</c>. Nothing is
/// invented: the web app and the desktop write the same row, so a shop that configures its
/// receipt in one sees it in the other.
/// </para>
/// <para>
/// All the text columns are nullable with a database DEFAULT rather than NOT NULL, so a row
/// written by an older client is still readable. Callers should not fall back on their own
/// wording - <see cref="Lonnii.Shared.Contracts.ReceiptSettingsDefaults"/> holds the single
/// set of defaults both sides use.
/// </para>
/// <para>
/// Keyed on <see cref="GroupeId"/> even though the live table also carries a
/// <c>SERIAL</c> <c>id</c>: <c>groupe_id</c> is UNIQUE there and is the only key anything
/// looks a row up by. Leaving <c>id</c> off the model means an INSERT omits it and the
/// sequence default fills it in.
/// </para>
/// </summary>
public class VentesParametres
{
    public string GroupeId { get; set; } = string.Empty;

    /// <summary>Business name printed at the top, above the document title. Falls back to
    /// the workspace name when unset, which is what the desktop showed before this existed.</summary>
    public string? CompanyName { get; set; }

    /// <summary>Caption under the QR code, e.g. "Scannez pour payer".</summary>
    public string? NoteUnderQr { get; set; }

    /// <summary>API-relative URL of the stored logo, e.g. <c>/api/images/receipt-logos/&lt;file&gt;</c>.
    /// Named <c>logo_path</c> live, where Lonnii Business stores a static <c>/uploads/...</c>
    /// path instead; both are a URL the same client resolves, so the column is shared.</summary>
    public string? LogoPath { get; set; }

    /// <summary>API-relative URL of the stored payment QR code. See <see cref="LogoPath"/>.</summary>
    public string? QrCodePath { get; set; }

    // --- Facture (an unpaid sale, settled at the till later) ----------------------
    public string? FactureTitle { get; set; }

    /// <summary>Bold heading of the boxed notice, e.g. "À RÉGLER À LA CAISSE".</summary>
    public string? FactureNoticeTitle { get; set; }

    public string? FactureNoticeText { get; set; }
    public string? FactureFooterText { get; set; }
    public int? FactureTitleFontSize { get; set; }

    // --- Reçu (a settled sale) ----------------------------------------------------
    public string? ReceiptTitle { get; set; }
    public string? ReceiptFooterText { get; set; }
    public int? ReceiptTitleFontSize { get; set; }

    /// <summary>Label printed before the seller's name. Configurable because the person who
    /// rang the sale up is called something different per trade - "Vendeur", "Caissier",
    /// "Préparateur" (see the lonnii-preparer-cashier-flow memory).</summary>
    public string? SellerLabel { get; set; }

    // --- Avoir notice (receipt only, when the client overpaid) --------------------
    public string? AvoirNoticeTitle { get; set; }
    public string? AvoirNoticeText { get; set; }

    // --- Typeface, shared by both documents ---------------------------------------
    public string? ReceiptFontFamily { get; set; }
    public int? ReceiptFontSize { get; set; }

    // --- Desktop-only from here: Lonnii Business has no layouts or section switches ---
    // (db/postgres/009_receipt_templates.sql). All nullable, so a row the web app wrote
    // still reads back as the 80 mm ticket it always printed.

    /// <summary>One of <see cref="Lonnii.Shared.Contracts.ReceiptTemplates"/>.</summary>
    public string? ReceiptTemplate { get; set; }

    public string? FactureTemplate { get; set; }

    /// <summary>Comma-separated <see cref="Lonnii.Shared.Contracts.ReceiptSections"/> keys the
    /// reçu leaves out. Null means never configured; an empty string means nothing hidden.</summary>
    public string? ReceiptHiddenSections { get; set; }

    public string? FactureHiddenSections { get; set; }

    public string? CompanyAddress { get; set; }
    public string? CompanyPhone { get; set; }
    public string? CompanyEmail { get; set; }

    /// <summary>Free text, one identifier per line - RCCM, NIU, capital… Free rather than one
    /// field per identifier because which ones a business must print differs by country.</summary>
    public string? CompanyLegalInfo { get; set; }

    /// <summary>Small print at the bottom of an A4 document, e.g. a reservation-of-title clause.</summary>
    public string? LegalFooterText { get; set; }

    /// <summary>Percentage, e.g. 19.25. Null means the shop does not print a tax breakdown.</summary>
    public decimal? TvaRate { get; set; }

    /// <summary>One of <see cref="Lonnii.Shared.Contracts.TvaModes"/>. Null reads as
    /// <c>incluse</c>, the only behaviour before this column existed.</summary>
    public string? TvaMode { get; set; }

    /// <summary>Null reads as true: the till always opened the document after a sale.</summary>
    public bool? ReceiptPrintAfterSale { get; set; }

    public bool? FacturePrintAfterSale { get; set; }

    /// <summary>A4 reçu: the total also written in words under the figures. Null reads as off.</summary>
    public bool? ReceiptAmountInWords { get; set; }

    /// <summary>A4 facture: the total also written in words under the figures. Null reads as off.</summary>
    public bool? FactureAmountInWords { get; set; }

    /// <summary>"Activer remise" in Configuration: the till shows the per-line and global
    /// remise fields only when on. Null reads as off.</summary>
    public bool? RemiseEnabled { get; set; }

    /// <summary>Configuration: show the stock quantity ("Qté") on Nouvelle Vente product tiles,
    /// desktop and phone. Null reads as on.</summary>
    public bool? TileShowQuantity { get; set; }

    /// <summary>Configuration: show the price on Nouvelle Vente product tiles. Null reads as on.</summary>
    public bool? TileShowPrice { get; set; }

    /// <summary>Paramètres Reçu et Facture: the till offers a serveur picker on each sale
    /// (maquis, restaurant…). Null reads as off.</summary>
    public bool? ServeurEnabled { get; set; }

    /// <summary>The shop's own name for the field ("Serveur", "Vendeur", "Agent"…). Null reads as "Serveur".</summary>
    public string? ServeurLabel { get; set; }

    /// <summary>Plural of <see cref="ServeurLabel"/>, for the list and the stats. Null reads as "Serveurs".</summary>
    public string? ServeurLabelPlural { get; set; }

    /// <summary>Prélèvement rate (%) added on the HT amount of every sale. Null = off.</summary>
    public decimal? PrelevementRate { get; set; }

    /// <summary>The till asks for a delivery fee on each sale. Null reads as off.</summary>
    public bool? LivraisonEnabled { get; set; }

    /// <summary>Products can be sold by ¼, ½, ¾ of a unit. Null reads as off.</summary>
    public bool? FractionsEnabled { get; set; }

    /// <summary>Track returnable packaging per client (taken vs brought back). Null reads as off.</summary>
    public bool? EmballagesSuivi { get; set; }

    /// <summary>Word for one emballage ("Caisse"). Null reads as "emballage".</summary>
    public string? EmballagesUnite { get; set; }

    /// <summary>A4 / A5 pages printed "portrait" or "paysage". Null reads as portrait.</summary>
    public string? PageOrientation { get; set; }

    /// <summary>Prélèvement on the TTC amount (after TVA) instead of HT. Null reads as HT.</summary>
    public bool? PrelevementApresTva { get; set; }

    /// <summary>The shop's name for the prélèvement ("Autres taxes"…). Null reads as "Prélèvement".</summary>
    public string? PrelevementLabel { get; set; }

    /// <summary>The shop's name for the effort de guerre. Null reads as "Effort de guerre".</summary>
    public string? EffortGuerreLabel { get; set; }

    /// <summary>The fixed tax per unit is in use. Null (shops from before the switch) reads as off in
    /// the forms, but products that already carry an amount keep being charged until it is set to false.</summary>
    public bool? EffortGuerreEnabled { get; set; }

    /// <summary>Emballages brought back in advance are kept as a client credit. Null reads as off.</summary>
    public bool? EmballagesCreditAccepte { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A serveur the till can put on a sale. Desktop-only table (db/postgres/029_serveurs.sql):
/// a name list like the clients, not an account - serveurs never sign in.
/// </summary>
public class Serveur
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;
    public string Nom { get; set; } = string.Empty;
    public string? Telephone { get; set; }

    /// <summary>Off hides the serveur from the till's picker; past sales and stats keep them.</summary>
    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Empty packaging a client brought back outside a sale. Matched to the client
/// the way sales are (phone, then email, then name), so it lowers what they owe.</summary>
public class EmballageRetour
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;
    public string? ClientNom { get; set; }
    public string? ClientTelephone { get; set; }
    public string? ClientEmail { get; set; }
    public decimal Quantite { get; set; }

    /// <summary>Which product's packaging; null on returns recorded before per-product counts.</summary>
    public string? ProductId { get; set; }
    public string? NomProduit { get; set; }

    /// <summary>Consigne refunded for these empties (0 when none was paid).</summary>
    public decimal? Montant { get; set; }

    /// <summary>How the refund was paid out (outside a sale): espèces, mobile money, carte.</summary>
    public string? ModePaiement { get; set; }

    /// <summary>The sale the empties were brought back at - its total was lowered instead of
    /// paying cash out. Null for a return without a sale.</summary>
    public string? VenteId { get; set; }

    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A change to the shop's own stock of empty packaging (emballages vides) that is not a client
/// bringing empties back: a count (inventaire, stored as the difference it made), empties sent
/// back to the supplier, or broken/lost ones. Quantite is signed: + adds empties, - removes.
/// </summary>
public class EmballageMouvement
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;

    /// <summary>The product's id, or an <see cref="EmballageType"/>'s id when the empties are a
    /// shared type (one count for all its products).</summary>
    public string ProductId { get; set; } = string.Empty;
    public string? NomProduit { get; set; }

    /// <summary>One of <c>EmballageMouvementTypes</c>: inventaire, retour_fournisseur, casse.</summary>
    public string Type { get; set; } = string.Empty;
    public decimal Quantite { get; set; }

    /// <summary>Consigne the supplier paid back for empties returned (into the caisse); null when none.</summary>
    public decimal? Montant { get; set; }
    public string? ModePaiement { get; set; }
    public string? SupplierId { get; set; }
    public string? SupplierName { get; set; }
    public string? Note { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Interchangeable packaging: products whose crates are the same (all SODIBO crates, Brafaso and
/// Brafort...) share one type, so the Emballages tab counts their empties and what clients owe as
/// one - a client who took a Brafaso crate can bring back a Brafort one. Products point at it
/// through <see cref="Product.EmballageTypeId"/>; a product without one is its own type.
/// </summary>
public class EmballageType
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;
    public string Nom { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A sales customer. Ported from <c>clients</c>.</summary>
public class Client
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;
    public string Nom { get; set; } = string.Empty;
    public string? Telephone { get; set; }
    public string? Email { get; set; }
    public string? Adresse { get; set; }
    public string? Ville { get; set; }
    public string? Notes { get; set; }

    /// <summary>The client's own account under 41 Clients: 41101, 41102… Given once, in creation
    /// order, and never changed (ComptesAuxiliaires).</summary>
    public string? CompteNumero { get; set; }

    /// <summary>Ticked in Clients: this client gets the automatic WhatsApp payment reminders while they owe
    /// (when the shop has them switched on in Configuration).</summary>
    public bool RappelAuto { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Ventes module activity feed. Ported from <c>ventes_user_activity</c>.</summary>
public class VentesUserActivity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GroupId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string? Action { get; set; }
    public string? TargetId { get; set; }
    public string? Details { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
