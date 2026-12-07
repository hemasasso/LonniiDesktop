using Lonnii.Shared.Comptabilite;

namespace Lonnii.Shared.Contracts;

// --- Authentication ---

/// <summary>Sign-in request. <paramref name="Identifier"/> accepts an email or a username.</summary>
public sealed record LoginRequest(string Identifier, string Password, string? DeviceName = null);

/// <summary>Issued on a successful sign-in.</summary>
public sealed record LoginResponse(string AccessToken, DateTime ExpiresAt, UserDto User);

/// <summary>Account creation request.</summary>
public sealed record RegisterRequest(
    string Email,
    string Password,
    string? Username = null,
    string? FirstName = null,
    string? LastName = null,
    string? Phone = null);

/// <summary>
/// Changes your own password. The current one is required, so someone who walks up to an
/// unlocked till cannot lock the owner out of their own account.
/// </summary>
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>Confirms the deletion of a whole espace with the creator's own password. Typing the
/// espace's name guards against a stray click; the password guards against a signed-in screen left
/// open and against a stolen sign-in token.</summary>
public sealed record DeleteGroupeRequest(string Password);

/// <summary>
/// Resets another member's password. Only an administrator may do this, and the current
/// password is not required - the point is that nobody knows it any more.
/// </summary>
public sealed record ResetMemberPasswordRequest(string NewPassword);

/// <summary>
/// Whether this host has been set up yet. Lets the sign-in window offer to create the
/// first administrator account on a brand-new installation, instead of showing a
/// sign-in form that nobody can possibly satisfy.
/// </summary>
/// <param name="ManualSetupAllowed">
/// False on a shipped host: the first account can only come from registering with Lonnii (or the
/// credentials file), so the sign-in window does not offer to create one by hand.
/// </param>
/// <param name="HostMachineId">The shop computer, stable across reinstalls of Lonnii (see HostMachineIdentity) - what tills pin. HostId is kept for tills pinned before it existed.</param>
public sealed record SetupStateResponse(bool HasAnyAccount, bool ManualSetupAllowed = true, string? HostId = null, string? HostMachineId = null);

/// <summary>A user, as returned to the client. Never carries a password hash.</summary>
public sealed record UserDto(
    string IdUser,
    string Email,
    string? Username,
    string? FirstName,
    string? LastName,
    string? Phone,
    string? Poste,
    bool IsVerified,
    DateTime? LastLogin);

/// <summary>What a user may change about themselves. Empty fields are cleared; the email is not here,
/// since it is how the account is known to Lonnii.</summary>
public sealed record UpdateProfileRequest(string? FirstName, string? LastName, string? Username, string? Phone);

// --- Groups and sessions ---

/// <summary>A group the signed-in user belongs to.</summary>
public sealed record GroupeDto(
    string Id,
    string Nom,
    bool IsAdminGeneral,
    string Role,
    bool GestionAccess,
    bool PrestationsEnabled,
    string? PrestationsLocation,
    int MemberCount,
    DateTime CreatedAt,
    string CurrencyLabel,
    bool CurrencyBefore = false,
    string? PhotoUrl = null,
    string? Color = null,
    string ActivityType = ActivityTypes.Commerce,
    bool ServicesStock = false,
    bool ActivityTypeChosen = true)
{
    /// <summary>A new espace whose admin has not picked its activity yet: the app asks once.</summary>
    public bool MustChooseActivity => !ActivityTypeChosen && IsAdminGeneral;

    /// <summary>Services mode without its "Gérer aussi un stock" switch: the stock screens are hidden.</summary>
    public bool HidesStock => ActivityTypes.HidesStock(ActivityType, ServicesStock);
}

/// <summary>
/// What kind of business an espace runs, chosen by the shop itself (first sign-in, then Configuration).
/// It shapes what the apps show and suggest (menus, Nouvelle Vente, new-product defaults) - never what
/// a user is allowed to do: privileges stay the only rule, and stock logic stays per product
/// (<c>vente_libre</c>, <c>vente_mixte</c>). A supermarket with a pharmacy counter therefore still works.
/// </summary>
public static class ActivityTypes
{
    /// <summary>Ventes régulières (boutique, supermarché...): the app as it always was, and the default.</summary>
    public const string Commerce = "commerce";

    /// <summary>Services (salon, garage, pressing, atelier...): no Gestion de Stock unless its
    /// "Gérer aussi un stock" switch is on.</summary>
    public const string Services = "services";

    /// <summary>Cave (dépôt de boissons): bought by the caisse and resold by the caisse and its
    /// fractions - ¼, ½, ¾ (the fractions feature) - with Emballages and consigne put forward.</summary>
    public const string Cave = "cave";

    /// <summary>Débit de boisson (maquis, bar): bought by the caisse (12, 16, 24...), sold by the
    /// bottle (vente mixte), with Serveurs, Emballages and consigne put forward.</summary>
    public const string DebitBoisson = "debit_boisson";

    /// <summary>Pharmacie: preparer → cashier (Créer Facture first) by default; stock always on.</summary>
    public const string Pharmacie = "pharmacie";

    public static readonly IReadOnlyList<string> All = [Commerce, Services, Cave, DebitBoisson, Pharmacie];

    /// <summary>A missing or unknown value is a commerce, which is what every espace was before.</summary>
    public static string Normalize(string? type)
    {
        var t = type?.Trim().ToLowerInvariant();
        return t is not null && All.Contains(t) ? t : Commerce;
    }

    public static bool IsKnown(string? type) => type is not null && All.Contains(type.Trim().ToLowerInvariant());

    public static string DisplayName(string? type) => Normalize(type) switch
    {
        Services => "Services",
        Cave => "Cave (vente en caisses)",
        DebitBoisson => "Débit de boisson (vente à la bouteille)",
        Pharmacie => "Pharmacie",
        _ => "Ventes régulières (boutique)",
    };

    /// <summary>What a services shop calls the person on each sale (the "Serveur" field).</summary>
    public const string PrestataireLabel = "Prestataire";

    public const string PrestataireLabelPlural = "Prestataires";

    /// <summary>Only a services espace can do without stock, and only while its switch is off.</summary>
    public static bool HidesStock(string? type, bool servicesStock) =>
        Normalize(type) == Services && !servicesStock;
}

/// <param name="ServicesStock">"Gérer aussi un stock" - only read for <see cref="ActivityTypes.Services"/>.</param>
/// <param name="Password">The admin's own password: required to change a type already chosen (not for the
/// first choice, made right after signing in).</param>
public sealed record UpdateActivityTypeRequest(string? ActivityType, bool ServicesStock = false, string? Password = null);

/// <summary>Sets the espace's colour (<c>#RRGGBB</c>); null or empty goes back to the Lonnii blue.</summary>
public sealed record UpdateGroupeColorRequest(string? Color);

/// <summary>
/// The colours an espace can wear. One list for the server (validation), the desktop picker and
/// the phone, so a colour chosen on one shows the same on the other.
/// </summary>
public static class EspaceColors
{
    /// <summary>The Lonnii blue every espace wears until someone picks another.</summary>
    public const string Default = "#4361EE";

    /// <summary>The choices offered in Administration. Any valid <c>#RRGGBB</c> is accepted.</summary>
    public static readonly IReadOnlyList<string> Palette =
    [
        "#4361EE", "#2563EB", "#0891B2", "#0D9488", "#16A34A", "#65A30D",
        "#CA8A04", "#EA580C", "#DC2626", "#DB2777", "#9333EA", "#475569",
    ];

    /// <summary>The colour in canonical <c>#RRGGBB</c> form, or null when it is not one.</summary>
    public static string? Normalize(string? color)
    {
        var c = color?.Trim();
        if (c is null || c.Length != 7 || c[0] != '#') return null;
        for (var i = 1; i < 7; i++)
            if (!Uri.IsHexDigit(c[i])) return null;
        return c.ToUpperInvariant();
    }

    /// <summary>What to paint: the espace's colour, or the Lonnii blue when it has none.</summary>
    public static string Effective(string? color) => Normalize(color) ?? Default;
}

/// <summary>Request to create a group. The caller becomes its Admin Général.</summary>
/// <param name="Password">
/// The caller's own password. A new espace is registered with Lonnii first, and Lonnii knows the
/// caller only by email and password - the host holds just a hash, which proves nothing to it.
/// </param>
public sealed record CreateGroupeRequest(string Nom, bool GestionAccess = true, string? Password = null);

/// <summary>Changes the currency label shown with every amount in this workspace, and
/// whether it goes before the amount (<c>$ 1 000</c>) or after it (<c>1 000 FCFA</c>).</summary>
public sealed record RenameGroupeRequest(string Nom);

/// <summary>An online shop telling the Lonnii server its current name.</summary>
/// <param name="Color">The espace colour. Null = left as it is (older hosts never send it);
/// empty = back to the Lonnii blue.</param>
/// <param name="ActivityType">Null: an older host, or not chosen yet - left as it is.</param>
/// <param name="ServicesStock">Null with <paramref name="ActivityType"/>: left as it is.</param>
public sealed record BackupNameRequest(string Nom, string? Color = null, string? ActivityType = null, bool? ServicesStock = null);

public sealed record UpdateCurrencyRequest(string CurrencyLabel, bool CurrencyBefore = false);

/// <summary>
/// A scoped session for one group. The client sends <paramref name="SessionToken"/>
/// in the <c>x-group-session</c> header, matching the web app's convention.
/// </summary>
public sealed record GroupSessionResponse(string SessionToken, DateTime ExpiresAt, GroupeDto Groupe);

/// <summary>
/// A remote session: the token to send as <c>x-group-session</c>, when it expires, and when the
/// shop's copy that it reads was taken - how old everything the session shows is.
/// </summary>
public sealed record RemoteSessionResponse(
    string SessionToken, DateTime ExpiresAt, DateTime SnapshotAt, GroupeDto Groupe)
{
    /// <summary>The shop's server is down and sales are rung up on our server (see ModeSecours). Kept
    /// up to date afterwards by the <see cref="ModeSecours.Header"/> header of every remote answer.</summary>
    public bool ModeSecours { get; init; }
}

/// <summary>What a remote command asks for.</summary>
public static class RemoteCommandTypes
{
    /// <summary>Grant or revoke one privilege of a member.</summary>
    public const string Privilege = "privilege";

    /// <summary>Any other change made from afar, kept exactly as the app sent it
    /// (<c>Method</c>, <c>Path</c>, <c>Body</c>) and replayed by the shop's host as the sender.</summary>
    public const string Request = "request";

    /// <summary>Change a member's group role.</summary>
    public const string Role = "role";

    /// <summary>Add a product (<c>Product</c> carries it).</summary>
    public const string ProductCreate = "product.create";

    /// <summary>Change a product's details or prices (<c>ProductId</c> + <c>Product</c>).</summary>
    public const string ProductUpdate = "product.update";

    /// <summary>Move a product's stock by a signed amount (<c>ProductId</c> + <c>StockAdjustment</c>).</summary>
    public const string ProductAdjust = "product.adjust";

    /// <summary>Take a product off sale, keeping its history (<c>ProductId</c>).</summary>
    public const string ProductDeactivate = "product.deactivate";

    public static bool IsProduct(string type) =>
        type is ProductCreate or ProductUpdate or ProductAdjust or ProductDeactivate;

    /// <summary>Add a product copied from another shop by the Lonnii dashboard ("Dupliquer Stock"):
    /// <c>Product</c> without category or supplier ids, <c>ImportCategory</c> / <c>ImportSupplier</c>
    /// found by name in the shop or created, <c>PhotoId</c> optional. Never sent by the apps; applied
    /// as the shop's owner. Hosts older than this type answer "inconnue" and change nothing.</summary>
    public const string ProductImport = "product.import";

    /// <summary>Add a member, creating their account when it does not exist (<c>Member</c> carries it).</summary>
    public const string MemberAdd = "member.add";

    /// <summary>Remove a member from the shop (<c>UserId</c>).</summary>
    public const string MemberRemove = "member.remove";

    public static bool IsMember(string type) => type is MemberAdd or MemberRemove;

    /// <summary>True for changes only an administrator may ask for from afar. Sales, payments and
    /// product changes (<see cref="Request"/>, product types) run under the sender's own privileges.</summary>
    public static bool NeedsAdmin(string type) => type != Request && !IsProduct(type);

    /// <summary>Rename the espace (<c>Name</c>). <c>UserId</c> is the sender.</summary>
    public const string EspaceRename = "espace.rename";

    /// <summary>Change the espace colour: <c>Name</c> carries <c>#RRGGBB</c>, or empty for the
    /// Lonnii blue. <c>UserId</c> is the sender.</summary>
    public const string EspaceColor = "espace.color";

    /// <summary>Hand the espace's "Admin général" to another member (<c>Name</c> carries their e-mail):
    /// sent only by the Lonnii dashboard, applied as the shop's owner. The previous owner stays an
    /// administrator. Hosts older than this type answer "inconnue" and change nothing.</summary>
    public const string EspaceOwner = "espace.owner";

    /// <summary>A sale made on our server while the shop's server was down (mode secours), handed to
    /// the shop's host to take in as it is (<c>SecoursSale</c>). Applied whoever sold it, even someone
    /// removed since: the customer already left with the goods and the receipt. Hosts older than this
    /// type answer "inconnue" - our server must not start mode secours for them.</summary>
    public const string VenteSecours = "vente.secours";
}

/// <summary>
/// Mode secours: when a shop's server is down, its cashiers keep selling through our server ("i" mode),
/// and the shop's server takes those sales in when it is back.
/// </summary>
public static class ModeSecours
{
    /// <summary>The letter in a mode secours sale's number, where the shop's counter puts its first digit:
    /// <c>VNT-202612-S0000001</c>. The two series can never meet, so the number printed on the customer's
    /// receipt is the sale's number for good.</summary>
    public const char Letter = 'S';

    /// <summary>The account mode secours payments are taken by and its caisse session belongs to - not a
    /// person: the money is in no cashier's usual drawer, it is counted in the "Mode secours" session.</summary>
    public const string AccountId = "mode-secours";

    public const string CaisseName = "Mode secours";

    /// <summary>On every answer to a remote session: "1" while mode secours is on for its shop, "0" otherwise.</summary>
    public const string Header = "X-Mode-Secours";

    /// <summary>Sent ("1") by a till or phone signed in from afar that has just failed to reach its shop's server
    /// on the shop's own network: proof that the computer itself is down, not only the internet, so mode
    /// secours starts after the shorter at-shop delay (5 min by default) instead of the usual 15.</summary>
    public const string AtShopHeader = "X-Lonnii-At-Shop";

    /// <summary><c>VNT-yyyyMM-S</c> + 7 digits.</summary>
    public static bool IsSecoursNumber(string? numero) =>
        numero is { Length: 19 } && numero.StartsWith("VNT-", StringComparison.Ordinal)
        && numero[4..10].All(char.IsAsciiDigit) && numero[10] == '-' && numero[11] == Letter
        && numero[12..].All(char.IsAsciiDigit);
}

/// <summary>
/// A sale made in mode secours, exactly as our server computed it and printed it: the shop's host takes
/// it in with the same id, number and amounts, and only moves its stock (below zero if need be).
/// <paramref name="CashierUserId"/> is the shop's own account of the cashier (signed in with their
/// shop login).
/// </summary>
public sealed record SecoursSaleDto(
    string Id,
    string NumeroVente,
    DateTime DateVente,
    string CashierUserId,
    string? CashierName,
    string? ClientNom,
    string? ClientTelephone,
    string? ClientEmail,
    string? ServeurId,
    string? ServeurNom,
    string? ModePaiement,
    string StatutPaiement,
    decimal MontantTotal,
    decimal? TvaRate,
    decimal? TvaAmount,
    decimal? PrelevementRate,
    decimal? PrelevementAmount,
    decimal? EffortGuerreAmount,
    decimal? ConsigneAmount,
    decimal? LivraisonAmount,
    decimal AvoirAmount,
    string? Notes,
    IReadOnlyList<SecoursSaleItemDto> Items,
    IReadOnlyList<SecoursPaymentDto> Paiements)
{
    /// <summary>Emballages taken, covered by the client's credit, credit left and owed before - as printed.
    /// Empties handed back are not taken in mode secours.</summary>
    public decimal? EmballagesPris { get; init; }
    public decimal? EmballagesCredit { get; init; }
    public decimal? EmballagesCreditRestant { get; init; }
    public decimal? EmballagesDusAvant { get; init; }
}

/// <param name="StockQuantite">Whole base units taken from stock (a carton of 12 sold "en gros" is 12).</param>
/// <param name="StockQuarts">Quarters of one unit taken on top (0-3).</param>
public sealed record SecoursSaleItemDto(
    string Id,
    string? ProductId,
    string NomProduit,
    int Quantite,
    int? Quarts,
    decimal PrixUnitaire,
    decimal PrixTotal,
    decimal Discount,
    string DiscountType,
    string? Unite,
    decimal? PrixFraction,
    decimal? Consigne,
    decimal? EmballagesPris,
    int? EmballageContenance,
    int StockQuantite,
    int StockQuarts)
{
    public decimal? EmballagesCredit { get; init; }
}

public sealed record SecoursPaymentDto(string Id, decimal Montant, string ModePaiement, string? Reference, DateTime DatePaiement);

/// <summary>What the shop's host did with one mode secours sale.</summary>
/// <param name="BelowZero">Products this sale left below zero, for the owner's notification.</param>
public sealed record SecoursImportResult(bool Imported, bool AlreadyThere, string? Error, IReadOnlyList<string> BelowZero);

/// <summary>Where a remote command is: waiting for the shop, done, refused, or given up on.</summary>
public static class RemoteCommandStatuses
{
    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Failed = "failed";
    public const string Expired = "expired";
}

/// <summary>
/// A change an administrator asks for from afar. <paramref name="Catalog"/> is <c>gestion</c> or
/// <c>option</c> for a privilege; <paramref name="Role"/> is the new role for a role change.
/// A product added or changed may carry a photo uploaded first (<paramref name="PhotoId"/>), or ask
/// for its photo to be removed (<paramref name="RemovePhoto"/>). A member added carries their
/// details in <paramref name="Member"/>, with the password when their account is to be created.
/// </summary>
public sealed record RemoteCommandRequest(
    string Type,
    string UserId,
    string? PrivilegeName = null,
    string? Catalog = null,
    bool? Granted = null,
    string? Role = null,
    string? ProductId = null,
    SaveProductRequest? Product = null,
    AdjustStockRequest? StockAdjustment = null,
    string? PhotoId = null,
    bool? RemovePhoto = null,
    AddMemberRequest? Member = null,
    string? Name = null);

/// <summary>A photo uploaded from afar, waiting to travel to the shop with a product request
/// (<see cref="RemoteCommandRequest.PhotoId"/>).</summary>
public sealed record RemotePhotoResponse(string PhotoId);

/// <summary>A queued command and what became of it. <paramref name="Message"/> is the shop's
/// answer when it was refused. A member added never carries their password: the server keeps
/// only its BCrypt <paramref name="PasswordHash"/>, handed to the shop and dropped once it has
/// answered.</summary>
public sealed record RemoteCommandDto(
    string Id,
    string Type,
    string UserId,
    string? TargetName,
    string? PrivilegeName,
    string? Catalog,
    bool? Granted,
    string? Role,
    string RequestedBy,
    string? RequestedByName,
    DateTime RequestedAt,
    string Status,
    string? Message = null,
    DateTime? AppliedAt = null,
    string? ProductId = null,
    SaveProductRequest? Product = null,
    AdjustStockRequest? StockAdjustment = null,
    string? PhotoId = null,
    bool? RemovePhoto = null,
    AddMemberRequest? Member = null,
    string? PasswordHash = null,
    string? Name = null,
    string? Method = null,
    string? Path = null,
    string? Body = null,
    SaveCategoryRequest? ImportCategory = null,
    SaveSupplierRequest? ImportSupplier = null,
    SecoursSaleDto? SecoursSale = null);

/// <summary>Answer (202) to a change made from afar on any screen: kept for the shop's host,
/// which replays it when it next connects.</summary>
public sealed record RemoteQueuedResponse(string Id, string Message);

/// <summary>What the shop's host reports back for a command it collected.</summary>
public sealed record RemoteCommandResult(string Status, string? Message = null);

public sealed record RemoteCommandsResponse(IReadOnlyList<RemoteCommandDto> Commands);

/// <summary>Response of <c>GET /api/remote/info</c>. <paramref name="IsCopy"/> is false for an
/// ordinary session, which reads the live data.</summary>
public sealed record RemoteInfoResponse(bool IsCopy, DateTime? SnapshotAt);

/// <summary>
/// Adds someone to the current group.
///
/// When an account already matches <paramref name="Identifier"/> it is simply added and
/// the other fields are ignored. When none does, supplying <paramref name="Password"/>
/// creates the account and adds it in one step - which is how a shop onboards a till
/// operator who has never used Lonnii before.
/// </summary>
public sealed record AddMemberRequest(
    string Identifier,
    string? Password = null,
    string? Username = null,
    string? FirstName = null,
    string? LastName = null,
    string? Phone = null);

/// <summary>A member of a group, with their resolved role.</summary>
public sealed record GroupMemberDto(
    string IdUser,
    string Email,
    string? Username,
    string? FirstName,
    string? LastName,
    string Role,
    bool IsAdminGeneral,
    DateTime JoinedAt,
    DateTime? LastSeen);

// --- Privileges ---

/// <summary>
/// The signed-in user's effective privileges in the current group. Mirrors the shape
/// returned by the web app's <c>GET /gestion/:sessionToken/my-privileges</c>.
/// </summary>
public sealed record MyPrivilegesResponse(
    string Role,
    bool IsAdmin,
    bool IsAdminGeneral,
    IReadOnlyDictionary<string, bool> Option,
    IReadOnlyDictionary<string, bool> Gestion);

/// <summary>A privilege definition, for the privilege-management screens.</summary>
public sealed record PrivilegeDto(
    int Id,
    string Name,
    string DisplayName,
    string? Description,
    string Module,
    bool IsAdminOnly,
    bool IsGranted);

/// <summary>
/// One member's privileges across both catalogues, with <c>IsGranted</c> resolved.
/// Backs the privilege-management dialog.
/// </summary>
public sealed record MemberPrivilegesResponse(
    string Role,
    bool IsAdminGeneral,
    IReadOnlyList<PrivilegeDto> Gestion,
    IReadOnlyList<PrivilegeDto> Option);

/// <summary>Grants or revokes one privilege for one member.</summary>
public sealed record SetPrivilegeRequest(string UserId, string PrivilegeName, bool Granted, string? Reason = null);

/// <summary>Changes a member's group role.</summary>
public sealed record SetRoleRequest(string UserId, string Role, string? Reason = null);

// --- Menu ---

/// <summary>A menu entry the signed-in user is allowed to see.</summary>
public sealed record MenuEntryDto(string Key, string Label, string Description, string Accent);

/// <summary>A titled group of menu entries.</summary>
public sealed record MenuSectionDto(string Id, string Label, string Description, string Accent, IReadOnlyList<MenuEntryDto> Entries);

/// <summary>The menu as resolved for the signed-in user in the current group.</summary>
public sealed record MenuResponse(
    IReadOnlyList<MenuEntryDto> Espace,
    IReadOnlyList<MenuEntryDto> Gestion,
    IReadOnlyList<MenuSectionDto> GestionSections);

// --- Stock ---

/// <summary>
/// Values of <see cref="ProductDto.TypeProduit"/>. Only a <see cref="ProduitFini"/> appears in
/// the Ventes catalogue; the other two are stocked, adjusted and valued like any product but
/// never offered for sale - flour at a bakery, packaging, cleaning supplies.
/// </summary>
public static class ProductTypes
{
    /// <summary>Bought to be resold as is - Lonnii Business's default, and the Bilan's account 37.</summary>
    public const string Marchandise = "marchandise";

    /// <summary>Made by the business itself - account 33.</summary>
    public const string ProduitFini = "produit_fini";

    /// <summary>Used to make something else, never sold as is - account 31.</summary>
    public const string MatierePremiere = "matiere_premiere";

    /// <summary>Desktop-only: stocked for the shop's own use, never sold.</summary>
    public const string Autre = "autre";

    public static readonly IReadOnlyList<string> All = [Marchandise, ProduitFini, MatierePremiere, Autre];

    public static string DisplayName(string? type) => type switch
    {
        ProduitFini => "Produit fini (fabriqué)",
        MatierePremiere => "Matière première",
        Autre => "Autre (usage interne)",
        _ => "Marchandise (achat-revente)",
    };

    /// <summary>A missing or unknown value counts as a marchandise, which is what Lonnii
    /// Business stores by default and what every older product is.</summary>
    public static bool IsSellable(string? type) => type is not (MatierePremiere or Autre);
}

/// <summary>A product row, as shown in the Gestion de Stock grid.</summary>
public sealed record ProductDto(
    string Id,
    string Name,
    string? Description,
    string? Sku,
    string? Barcode,
    string? CategoryId,
    string? CategoryName,
    string? SupplierId,
    string? SupplierName,
    int Quantity,
    int MinimumThreshold,
    decimal? CostPrice,
    decimal Price,
    bool PrixFixe,
    bool VenteLibre,
    bool StockIllimite,
    string? UniteAffichage,
    bool IsActive,
    string? StorageLocation,
    DateTime? ExpiryDate,
    string? ImageUrl,
    DateTime UpdatedAt,
    string TypeProduit = ProductTypes.ProduitFini,
    decimal? MarginPercentage = null,
    bool VenteMixte = false,
    string? UniteVente = null,
    int? FacteurConversion = null,
    decimal? PrixVenteDetail = null,
    decimal? EffortGuerre = null,
    bool EmballageRecuperable = false,
    decimal? ConsigneMontant = null,
    decimal? PrixQuart = null,
    decimal? PrixDemi = null,
    decimal? PrixTroisQuarts = null,
    int FractionOuverte = 0,
    int? EmballageContenance = null,
    string? EmballageTypeId = null,
    string? VenteMixteMode = null)
{
    public string TypeProduitDisplay => ProductTypes.DisplayName(TypeProduit);

    /// <summary>True when at least one fraction (¼, ½, ¾) has a price.</summary>
    public bool SellsFractions => !VenteMixte && (PrixQuart is not null || PrixDemi is not null || PrixTroisQuarts is not null);

    /// <summary>The price of that many quarters, or null when the product does not sell it.</summary>
    public decimal? FractionPrice(int quarts) => SaleCharges.FractionPrice(PrixQuart, PrixDemi, PrixTroisQuarts, quarts);

    /// <summary>Stock in quarters: whole units plus what is left of an opened one.</summary>
    public int QuartsInStock => Quantity * 4 + FractionOuverte;

    /// <summary>True when stock has fallen to or below the alert threshold. A product sold
    /// without stock tracking or with unlimited stock is never low.</summary>
    public bool IsLowStock => !VenteLibre && !StockIllimite && Quantity <= MinimumThreshold;

    /// <summary>"∞" for a product with no quantity concept at all, otherwise the quantity with
    /// its display unit (e.g. "12 page") when one is set. A Vente Libre product without Stock
    /// indéfini still carries a real reference quantity - only Stock indéfini itself (which
    /// can only be set alongside Vente Libre) means there is no number to show.
    ///
    /// A Vente Mixte product instead reads its base-unit quantity broken down into whole bulk
    /// units and a remainder, e.g. 192 base units at a factor of 10 reads "19 paquets &amp; 2
    /// unité" - what is actually sellable as a bulk unit, rather than a raw base-unit count
    /// nobody can picture as cartons on a shelf.</summary>
    public string QuantityDisplay
    {
        get
        {
            if (StockIllimite) return "∞";

            if (VenteMixte && FacteurConversion is { } factor and > 1)
            {
                var detailUnit = string.IsNullOrEmpty(UniteAffichage) ? "unité" : UniteAffichage;
                var gros = Quantity / factor;
                var reste = Quantity % factor;
                var grosPart = $"{gros} {UniteVente}";
                var restePart = $"{reste} {detailUnit}";
                return gros == 0 ? restePart : reste == 0 ? grosPart : $"{grosPart} & {restePart}";
            }

            var count = SaleCharges.QuantityLabel(Quantity, FractionOuverte);
            return string.IsNullOrEmpty(UniteAffichage) ? count : $"{count} {UniteAffichage}";
        }
    }
}

/// <summary>Creates or updates a product.</summary>
public sealed record SaveProductRequest(
    string Name,
    decimal Price,
    string? Description = null,
    string? Sku = null,
    string? Barcode = null,
    string? CategoryId = null,
    string? SupplierId = null,
    int Quantity = 0,
    int MinimumThreshold = 5,
    decimal? CostPrice = null,
    bool PrixFixe = false,
    bool VenteLibre = false,
    bool StockIllimite = false,
    string? UniteAffichage = null,
    string? StorageLocation = null,
    DateTime? ExpiryDate = null,
    string TypeProduit = ProductTypes.Marchandise,
    decimal? MarginPercentage = null,
    bool VenteMixte = false,
    string? UniteVente = null,
    int? FacteurConversion = null,
    decimal? PrixVenteDetail = null,
    // Effort de guerre, consigne and fraction prices. Null on an update leaves them as they
    // were, so a client that does not know these fields (the phone, an older desktop) cannot
    // wipe them. Send 0 / false to clear one.
    decimal? EffortGuerre = null,
    bool? EmballageRecuperable = null,
    decimal? ConsigneMontant = null,
    decimal? PrixQuart = null,
    decimal? PrixDemi = null,
    decimal? PrixTroisQuarts = null,
    // "Emballage de N": null leaves it, 0 clears it.
    int? EmballageContenance = null,
    // The interchangeable-emballage group (Stock > Emballages) the crate belongs to:
    // null leaves it, "" takes it out, an id puts it in.
    string? EmballageTypeId = null,
    // Vente mixte at the till: null leaves it, "" = ask each time, "detail" / "gros" (VenteMixteModes).
    string? VenteMixteMode = null);

/// <summary>How the till sells a vente mixte product (bought by the caisse, sold by the bottle)
/// when it is clicked. Not set = ask "caisse ou bouteille" each time, as before.</summary>
public static class VenteMixteModes
{
    public const string Detail = "detail";
    public const string Gros = "gros";

    /// <summary>"detail" or "gros"; anything else (blank, unknown) means ask.</summary>
    public static string? Normalize(string? mode) => mode is Detail or Gros ? mode : null;
}

/// <summary>Adjusts stock by a signed amount, recording why.
/// <paramref name="SupplierId"/>: on a stock entry ("ajout") of a product with a returnable emballage,
/// the supplier who delivered it - also recorded as full crates received from them (Stock > Emballages).</summary>
public sealed record AdjustStockRequest(int QuantityChanged, string MovementType, string? Reason = null, string? SupplierId = null);

/// <summary>One stock movement, as shown in the product history.</summary>
public sealed record StockHistoryDto(
    string Id,
    string ProductId,
    string ProductName,
    string MovementType,
    int PreviousQuantity,
    int QuantityChanged,
    int NewQuantity,
    string? Reason,
    string? UserName,
    DateTime CreatedAt);

/// <summary>
/// One movement type's totals for the Stock module's Analyse tab - "how many transfers, how
/// much did they cost" rather than the per-product list <see cref="StockHistoryDto"/> gives.
/// <paramref name="MovementType"/> is one of the constants in
/// <c>Lonnii.Data.Entities.StockMovementTypes</c> (ajout, vente, retour, adjustment, transfer,
/// damaged, expired); the client owns the French label the same way it already does for
/// <see cref="AdjustStockRequest.MovementType"/> in StockAdjustDialog.
/// </summary>
public sealed record StockMovementStatDto(string MovementType, int Count, int TotalQuantity, decimal TotalCost);

/// <summary>Response of <c>GET /api/stock/movements/stats</c>.</summary>
public sealed record StockMovementStatsResponse(IReadOnlyList<StockMovementStatDto> Movements);

/// <summary>
/// One stock movement, newest first, for the Analyse tab's movement log - unlike
/// <see cref="StockMovementStatDto"/>'s per-type totals, this says which product (and its
/// category) each movement actually happened to.
/// </summary>
public sealed record StockMovementDetailDto(
    string Id, string ProductId, string ProductName, string? CategoryName, string? SupplierName,
    string MovementType, int QuantityChanged, decimal? TotalCost, string? Reason, DateTime CreatedAt);

/// <summary>Response of <c>GET /api/stock/movements/detail</c>.</summary>
public sealed record StockMovementDetailsResponse(IReadOnlyList<StockMovementDetailDto> Movements);

/// <summary>A product category.</summary>
public sealed record CategoryDto(
    string Id,
    string Name,
    string? Description,
    string? Color,
    string? Icon,
    string? ImageUrl,
    bool IsActive,
    int ProductCount);

/// <summary>Creates or updates a category.</summary>
public sealed record SaveCategoryRequest(
    string Name,
    string? Description = null,
    string? Color = null,
    string? Icon = null,
    bool IsActive = true);

/// <summary>A supplier.</summary>
public sealed record SupplierDto(
    string Id,
    string Name,
    string? ContactPerson,
    string? Email,
    string? Phone,
    string? Address,
    string? City,
    string? Country,
    string? PaymentTerms,
    string? Notes,
    int? Rating,
    bool IsActive,
    decimal MontantDu = 0,
    // Emballages owed to this supplier: full crates received minus empties sent back (Stock > Emballages).
    // Null when none were ever recorded with them.
    decimal? EmballagesARendre = null,
    // The supplier's account under 40 Fournisseurs (40101…), for the grand livre.
    string? CompteNumero = null);

/// <summary>Creates or updates a supplier.</summary>
public sealed record SaveSupplierRequest(
    string Name,
    string? ContactPerson = null,
    string? Email = null,
    string? Phone = null,
    string? Address = null,
    string? City = null,
    string? Country = null,
    string? PaymentTerms = null,
    string? Notes = null,
    int? Rating = null,
    bool IsActive = true,
    decimal MontantDu = 0);

// --- Ventes ---

/// <summary>Values for a discount's <c>DiscountType</c>, on a cart line or the global
/// remise: a percentage of the amount, or a flat sum taken off it.</summary>
public static class DiscountTypes
{
    public const string Percentage = "percentage";
    public const string Amount = "amount";
}

/// <summary>One line of a sale being created. <paramref name="UnitPrice"/> is required
/// when the product is not <c>PrixFixe</c> — its price is decided at sale time.
/// <paramref name="VenteEnGros"/> only matters for a Vente Mixte product: true sells it by
/// its bulk unit (<c>UniteVente</c>, at <c>Price</c>) and decrements stock by the conversion
/// factor per unit sold; false (the default) sells it by the base unit, at
/// <c>PrixVenteDetail</c>.</summary>
public sealed record CartItemRequest(
    string ProductId,
    int Quantity,
    decimal? UnitPrice = null,
    decimal Discount = 0,
    string DiscountType = DiscountTypes.Amount,
    bool VenteEnGros = false,
    int Quarts = 0);

/// <summary>Creates a sale from a cart. <paramref name="MontantPaye"/> may be less than the
/// computed total (partial payment) or zero (unpaid). <paramref name="RemiseGlobale"/> is a
/// flat amount taken off the sum of the lines, e.g. a negotiated rebate on the whole sale.
/// With <paramref name="MonnaieEnAvoir"/>, a <paramref name="MontantPaye"/> above the total is
/// kept in full and the excess becomes an avoir on the sale; otherwise it is capped at the total.
/// <para>
/// <paramref name="Paiements"/> is the "Paiement mixte" form: one part per method (e.g. the
/// cash the customer handed over, then mobile money for the rest). When it has any entries it
/// replaces <paramref name="ModePaiement"/>/<paramref name="MontantPaye"/>, which are then
/// ignored; each part is recorded as its own payment so the caisse counts each method exactly.
/// A split cannot overpay (no change, no avoir) - older clients simply never send it.
/// </para></summary>
public sealed record CreateVenteRequest(
    IReadOnlyList<CartItemRequest> Items,
    string ModePaiement,
    decimal MontantPaye,
    decimal RemiseGlobale = 0,
    string? ClientNom = null,
    string? ClientTelephone = null,
    string? ClientEmail = null,
    string? Notes = null,
    string? IdempotencyKey = null,
    bool MonnaieEnAvoir = false,
    IReadOnlyList<PaiementPartRequest>? Paiements = null,
    string? ServeurId = null,
    bool AvecConsigne = false,
    decimal Livraison = 0,
    decimal EmballagesRendus = 0,
    IReadOnlyList<EmballageRetourLigne>? Retours = null);

/// <summary>One part of a split payment at checkout. <paramref name="Reference"/> is the
/// operator's transaction id for a mobile money part, kept for reconciling statements.</summary>
public sealed record PaiementPartRequest(string ModePaiement, decimal Montant, string? Reference = null);

/// <summary>One line of a completed sale. <paramref name="Unite"/> is the unit sold in - only
/// set for a Vente Mixte product (its bulk unit, e.g. "Carton", or its base unit) - and null
/// for every ordinary product, exactly as before this field existed.</summary>
public sealed record VenteItemDto(
    string Id,
    string? ProductId,
    string NomProduit,
    int Quantite,
    decimal PrixUnitaire,
    decimal PrixTotal,
    decimal Discount,
    string DiscountType,
    string? Unite = null,
    int? Quarts = null,
    decimal? PrixFraction = null,
    decimal? EmballagesPris = null,
    int? EmballageContenance = null,
    decimal? EmballagesCredit = null)
{
    /// <summary>"3", "1 + 1/2" or "1/2".</summary>
    public string QuantiteDisplay => SaleCharges.QuantityLabel(Quantite, Quarts ?? 0);
}

/// <summary>One payment recorded against a sale - the detail view's payment history
/// (Lonnii Business's <c>payment_tranches</c>), distinct from the receipt's single summed
/// "Total Payé" line.</summary>
public sealed record PaiementDto(
    string Id,
    decimal Montant,
    string ModePaiement,
    DateTime DatePaiement,
    string? CreatedByName,
    string? Reference = null);

/// <summary>A completed sale, as shown on a receipt or in the sales detail view.</summary>
public sealed record VenteDto(
    string Id,
    string NumeroVente,
    DateTime DateVente,
    string? ClientNom,
    string? ClientTelephone,
    string? ClientEmail,
    decimal MontantTotal,
    decimal MontantPaye,
    decimal MontantRestant,
    string StatutPaiement,
    string? ModePaiement,
    string? Notes,
    string? VendeurNom,
    IReadOnlyList<VenteItemDto> Items,
    decimal AvoirAmount = 0,
    bool IsAvoirSolded = false,
    string? AvoirSoldedByName = null,
    DateTime? AvoirSoldedAt = null,
    string? CancellationReason = null,
    string? CancelledByName = null,
    DateTime? CancelledAt = null,
    IReadOnlyList<PaiementDto>? Paiements = null,
    decimal? TvaRate = null,
    decimal? TvaAmount = null,
    string? AvoirCreatedByName = null,
    string? ServeurNom = null,
    string? ServeurId = null,
    decimal? PrelevementRate = null,
    decimal? PrelevementAmount = null,
    decimal? EffortGuerreAmount = null,
    decimal? ConsigneAmount = null,
    decimal? LivraisonAmount = null,
    decimal? EmballagesPris = null,
    decimal? EmballagesRendus = null,
    decimal? ConsigneRendue = null,
    IReadOnlyList<EmballageRenduDto>? Rendus = null,
    decimal? EmballagesCredit = null,
    decimal? EmballagesCreditRestant = null,
    decimal? EmballagesDusAvant = null);

/// <summary>Empties of one product handed back during a sale, for the receipt's detail.</summary>
public sealed record EmballageRenduDto(string? ProductId, string NomProduit, decimal Quantite, int? Contenance);

/// <summary>
/// Prélèvement, effort de guerre, consigne, fractions: the arithmetic the till (to show the
/// total) and the server (to charge it) must agree on. Every amount is in whole currency
/// units, like <see cref="TvaModes.Added"/>.
/// </summary>
public static class SaleCharges
{
    /// <summary>The product's unit for a printed line ("Caisse"), or null when none was set -
    /// a generic "unité(s)" adds nothing, so "2" is printed rather than "2 unités".</summary>
    public static string? RealUnit(string? unite)
    {
        var u = unite?.Trim();
        if (string.IsNullOrEmpty(u)) return null;
        var key = u.ToLowerInvariant();
        return key is "unité" or "unités" or "unite" or "unites" or "u" or "pcs" or "pièce" or "pièces" ? null : u;
    }

    /// <summary>The one display unit these products share ("caisse"), or null when they differ or none
    /// is set - so a total over Brakina and Castel, both "caisse", reads "2 caisses", and a mix reads
    /// "emballages".</summary>
    public static string? SharedUnit(IEnumerable<string?> units)
    {
        var distinct = units.Select(RealUnit).Where(u => u is not null)
            .Select(u => u!.ToLowerInvariant()).Distinct().ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }

    private static decimal Whole(decimal v) => Math.Round(v, 0, MidpointRounding.AwayFromZero);

    /// <summary>The HT amount of a net total: the total itself when TVA is added on top or
    /// there is none, otherwise the total with its included TVA taken out.</summary>
    public static decimal Ht(decimal net, decimal? tvaRate, string? tvaMode) =>
        TvaModes.Normalise(tvaMode) == TvaModes.Incluse && tvaRate is > 0
            ? net / (1 + tvaRate.Value / 100m)
            : net;

    /// <summary>Prélèvement: <paramref name="rate"/> % of the HT amount (before TVA), or of the
    /// TTC amount when <paramref name="afterTva"/> (Paramètres "Le prélèvement est calculé").</summary>
    public static decimal Prelevement(decimal net, decimal rate, decimal? tvaRate, string? tvaMode, bool afterTva = false) =>
        rate > 0 ? Whole((afterTva ? Ttc(net, tvaRate, tvaMode) : Ht(net, tvaRate, tvaMode)) * rate / 100m) : 0;

    /// <summary>The TTC amount of a net total: the total itself when TVA is included or there is
    /// none, otherwise the total plus the TVA added on top.</summary>
    public static decimal Ttc(decimal net, decimal? tvaRate, string? tvaMode) =>
        TvaModes.Normalise(tvaMode) == TvaModes.Ajoutee && tvaRate is > 0
            ? net + TvaModes.Added(net, tvaRate.Value)
            : net;

    /// <summary>An amount per unit (effort de guerre, consigne) for a whole quantity plus quarters.</summary>
    public static decimal PerUnit(decimal? perUnit, int quantity, int quarts) =>
        perUnit is > 0 ? Whole(perUnit.Value * (quantity + quarts / 4m)) : 0;

    public static decimal? FractionPrice(decimal? quart, decimal? demi, decimal? troisQuarts, int quarts) => quarts switch
    {
        1 => quart,
        2 => demi,
        3 => troisQuarts,
        _ => null,
    };

    public static string FractionLabel(int quarts) => quarts switch
    {
        1 => "1/4",
        2 => "1/2",
        3 => "3/4",
        _ => "",
    };

    /// <summary>"3", "1 + 1/2", "1/2".</summary>
    /// <summary>A count in quarters as printed: 1.5 -> "1 + 1/2", 0.25 -> "1/4", 3 -> "3".</summary>
    public static string CountLabel(decimal count)
    {
        var whole = (int)Math.Floor(count);
        return QuantityLabel(whole, (int)Math.Round((count - whole) * 4, MidpointRounding.AwayFromZero) % 4);
    }

    /// <summary>Reads a typed count of emballages: "2", "1,5", "1.5", "1 + 1/2", "1 1/2", "3/4".
    /// Quarters only (0.25 steps); false for anything else or a negative number.</summary>
    public static bool TryParseCount(string? text, out decimal count)
    {
        count = 0;
        var t = (text ?? string.Empty).Trim().Replace('+', ' ');
        if (t.Length == 0) return false;
        var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part.Split('/') is [var n, var d] && int.TryParse(n, out var num) && int.TryParse(d, out var den) && den > 0)
                count += (decimal)num / den;
            else if (decimal.TryParse(part.Replace(',', '.'), System.Globalization.NumberStyles.Number,
                         System.Globalization.CultureInfo.InvariantCulture, out var v))
                count += v;
            else return false;
        }
        return count >= 0 && IsQuarterStep(count);
    }

    /// <summary>True for a count in steps of a quarter (1, 1.25, 1.5…).</summary>
    public static bool IsQuarterStep(decimal count) => count * 4 == Math.Floor(count * 4);

    public static string QuantityLabel(int quantity, int quarts) =>
        quarts is < 1 or > 3 ? quantity.ToString()
        : quantity == 0 ? FractionLabel(quarts)
        : $"{quantity} + {FractionLabel(quarts)}";

    /// <summary>
    /// Reads what a cashier typed: "2", "1.5", "1,5", "1 1/2", "1+1/2", "3/4", "0.25". Only
    /// quarters are accepted. False for anything else, or for nothing at all.
    /// </summary>
    public static bool TryParseQuantity(string? text, out int quantity, out int quarts)
    {
        quantity = 0;
        quarts = 0;
        var t = (text ?? "").Trim().Replace(' ', ' ').Replace(' ', ' ');
        // "1 1/2": the space before a fraction means "plus"; any other space is grouping ("1 000").
        t = System.Text.RegularExpressions.Regex.Replace(t, @"^(\d+)\s+(\d+\s*/)", "$1+$2");
        t = t.Replace(" ", "").Replace(',', '.');
        if (t.Length == 0) return false;

        decimal value;
        var slash = t.IndexOf('/');
        if (slash > 0)
        {
            var plus = t.IndexOf('+');
            var wholePart = plus > 0 ? t[..plus] : "0";
            var fraction = plus > 0 ? t[(plus + 1)..] : t;
            var parts = fraction.Split('/');
            if (parts.Length != 2
                || !int.TryParse(wholePart, out var w) || w < 0
                || !int.TryParse(parts[0], out var num) || !int.TryParse(parts[1], out var den)
                || den <= 0 || num < 0)
                return false;
            value = w + (decimal)num / den;
        }
        else if (!decimal.TryParse(t, System.Globalization.NumberStyles.Number,
                     System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        if (value <= 0) return false;
        var totalQuarts = value * 4;
        if (totalQuarts != Math.Floor(totalQuarts) || totalQuarts > int.MaxValue) return false;
        quantity = (int)(totalQuarts / 4);
        quarts = (int)(totalQuarts % 4);
        return true;
    }
}

/// <summary>
/// A customer and what they have bought. Sales carry the customer's name and phone as text,
/// not a link to a client row, so the figures come from matching sales by phone, then by
/// name. A customer who appears on sales but was never saved as a client is listed too,
/// with a null <paramref name="Id"/>, so the ranking covers everyone who bought.
/// </summary>
/// <param name="ResteDu">What is still owed across their unpaid and part-paid sales.</param>
public sealed record ClientDto(
    string? Id,
    string Nom,
    string? Telephone,
    string? Email,
    string? Adresse,
    string? Ville,
    string? Notes,
    bool IsActive,
    int NombreAchats,
    decimal TotalAchats,
    decimal ResteDu,
    int FacturesImpayees,
    DateTime? DernierAchat,
    decimal EmballagesDus = 0,
    // Consigne the client paid on emballages and has not had back yet.
    decimal ConsigneVersee = 0,
    // The client's account under 41 Clients (41101…), for the grand livre; null for a name
    // only found on sales (never registered).
    string? CompteNumero = null,
    // Ticked for the automatic WhatsApp reminders (saved clients only).
    bool RappelAuto = false,
    // Date of the oldest sale still not fully paid: when the first automatic reminder becomes due.
    DateTime? PlusAncienImpaye = null)
{
    public bool IsRegistered => Id is not null;

    /// <summary>The 41100 Clients divers line: sales with no name or a filler such as "N/A" - not a person
    /// that can be registered or looked up.</summary>
    public bool IsDivers => Id is null && CompteNumero == Lonnii.Shared.Comptabilite.ClientsDivers.Numero;
}

/// <summary>Empty packaging a client brings back without buying anything. With
/// <paramref name="Lignes"/> the count is per product and the consigne paid on them is
/// refunded in <paramref name="ModePaiement"/> out of the caller's open caisse.</summary>
public sealed record EmballageRetourRequest(
    string? ClientNom, string? ClientTelephone, string? ClientEmail, decimal Quantite,
    IReadOnlyList<EmballageRetourLigne>? Lignes = null,
    string? ModePaiement = null,
    // ModePaiement "mixte": this part in mobile money, the rest in espèces.
    decimal? MontantMobile = null);

/// <summary>Empties of one product brought back.</summary>
public sealed record EmballageRetourLigne(string ProductId, decimal Quantite);

/// <summary>What a client still holds of one product's packaging, and the consigne they paid
/// on it that can still be refunded. <paramref name="ParUnite"/> is the refund for one empty.</summary>
public sealed record ConsigneSoldeDto(
    string ProductId, string NomProduit, string? Unite, decimal Dus, decimal ConsigneRestante, decimal ParUnite,
    int? Contenance = null,
    // Interchangeable crates: ProductId is then the shared type's id, NomProduit its name, ProductIds
    // every product it groups (any of their crates comes back on this line) and Produits their names.
    IReadOnlyList<string>? ProductIds = null,
    string? Produits = null)
{
    /// <summary>True when <paramref name="productId"/>'s crates are counted on this line.</summary>
    public bool Covers(string productId) => ProductId == productId || (ProductIds?.Contains(productId) ?? false);

    /// <summary>Refund for <paramref name="quantite"/> empties: only those owed, never more than paid.</summary>
    public decimal Remboursement(decimal quantite) =>
        Math.Min(ConsigneRestante, Math.Round(Math.Min(Math.Max(quantite, 0), Dus) * ParUnite, 0, MidpointRounding.AwayFromZero));
}

/// <summary>Creates or updates a saved client.</summary>
public sealed record SaveClientRequest(
    string Nom,
    string? Telephone = null,
    string? Email = null,
    string? Adresse = null,
    string? Ville = null,
    string? Notes = null,
    bool IsActive = true);

/// <summary>
/// A serveur (waiter, agent…) the till can put on a sale - a name list like the clients, not
/// a Lonnii account: serveurs do not sign in and do not count as members or devices.
/// </summary>
public sealed record ServeurDto(
    string Id,
    string Nom,
    string? Telephone,
    bool IsActive,
    DateTime CreatedAt);

/// <summary>Creates or updates a serveur.</summary>
public sealed record SaveServeurRequest(
    string Nom,
    string? Telephone = null,
    bool IsActive = true);

/// <summary>One row of the "Liste des Ventes" table - lighter than <see cref="VenteDto"/>,
/// since a list of up to a thousand sales does not need every line item loaded.</summary>
public sealed record VenteListItemDto(
    string Id,
    string NumeroVente,
    DateTime DateVente,
    string? ClientNom,
    string? VendeurNom,
    decimal MontantTotal,
    decimal MontantPaye,
    decimal MontantRestant,
    decimal AvoirAmount,
    bool IsAvoirSolded,
    string StatutPaiement,
    string? CancellationReason,
    string? ModePaiement,
    string? ClientTelephone = null,
    string? ClientEmail = null,
    string? ServeurId = null,
    string? ServeurNom = null);

/// <summary>Response of <c>GET /api/ventes</c>.</summary>
public sealed record VentesListResponse(IReadOnlyList<VenteListItemDto> Ventes);

/// <summary>Adds a payment against an existing sale, e.g. settling a facture at the till.</summary>
public sealed record AddPaiementRequest(
    decimal Montant, string ModePaiement, string? Reference = null, string? Notes = null);

/// <summary>
/// "Paiement Groupé": settles the whole remaining balance of each listed facture in one
/// go. The server works out what is owed, so the client sends only what the customer
/// handed over.
/// </summary>
/// <param name="MontantRecu">Cash handed over, when the customer paid more than owed and
/// change is involved. Null or 0 means exactly the amount due.</param>
/// <param name="MontantRemis">Change already given back, when <paramref name="MonnaieEnAvoir"/> is set.</param>
/// <param name="MonnaieEnAvoir">The till could not give all the change: whatever of it was
/// not <paramref name="MontantRemis"/> is kept as an avoir for the customer.</param>
public sealed record GroupePaiementRequest(
    IReadOnlyList<string> FactureIds,
    string ModePaiement,
    string? ClientName = null,
    decimal? MontantRecu = null,
    decimal MontantRemis = 0,
    bool MonnaieEnAvoir = false);

/// <summary>One facture of a group payment: what was settled, and the sale's full total.</summary>
public sealed record GroupePaiementFactureDto(
    string FactureId, string NumeroVente, decimal Montant, decimal MontantOriginal);

/// <summary>A group payment and its combined receipt - returned when it is made and by the
/// history list.</summary>
public sealed record GroupePaiementDto(
    string Id,
    string? ClientName,
    string? CaissierName,
    DateTime Date,
    string ModePaiement,
    IReadOnlyList<GroupePaiementFactureDto> Factures,
    decimal Total,
    decimal MontantPaye,
    decimal AvoirAmount,
    decimal PartialChangeGiven,
    bool IsAvoirSolded,
    DateTime? AvoirSoldedAt = null,
    string? AvoirSoldedByName = null);

/// <summary>Response of <c>GET /api/ventes/groupe-payments</c>: one page, newest first.</summary>
public sealed record GroupePaiementsResponse(IReadOnlyList<GroupePaiementDto> Payments, int Total);

/// <summary>Cancels a sale; <paramref name="Motif"/> is mandatory, same as Lonnii Business.</summary>
public sealed record CancelVenteRequest(string Motif);

/// <summary>Which till pool pays an avoir back: cash, mobile_money or carte (null = cash).</summary>
public sealed record SolderAvoirRequest(string? ModePaiement);

/// <summary>Edits a sale's client details - name, date, phone and email are all sometimes
/// forgotten or wrong at creation time, which otherwise skews analytics and stale contact
/// info. At least one field must be supplied; each null one is simply left untouched.</summary>
/// <param name="ServeurId">Null leaves the serveur as it is; an empty string removes it;
/// an id sets that serveur (this shop's) and copies its current name onto the sale.</param>
public sealed record EditVenteRequest(
    string? ClientNom, DateTime? DateVente, string? ClientTelephone = null, string? ClientEmail = null,
    string? ServeurId = null);

// --- Ventes: Statistiques ---

/// <summary>One point of the revenue-over-time chart - one calendar day, or one calendar
/// month when the filtered range spans more than <c>StatsEndpoints.DailyBucketMaxDays</c>.</summary>
public sealed record VenteStatsPointDto(DateOnly Date, int NombreVentes, decimal MontantTotal);

/// <summary>One slice of the category breakdown pie chart.</summary>
public sealed record CategorySalesDto(string? CategoryId, string Categorie, decimal MontantTotal, int Quantite);

/// <summary>
/// One row of the "Par serveur" ranking. Sales with no serveur are left out. Grouped by the
/// serveur row, so a rename keeps one line; <paramref name="Nom"/> is the current name, or
/// the name stored on the sales when the serveur no longer exists.
/// </summary>
public sealed record ServeurSalesDto(
    string? ServeurId,
    string Nom,
    int NombreVentes,
    decimal MontantTotal,
    decimal MontantEncaisse,
    decimal MontantRestant)
{
    public decimal VenteMoyenne => NombreVentes > 0 ? MontantTotal / NombreVentes : 0;
}

/// <summary>One bar of the top-products chart.</summary>
public sealed record TopProductDto(string? ProductId, string Nom, int Quantite, decimal MontantTotal);

/// <summary>
/// Response of <c>GET /api/ventes/stats</c> - the "Statistiques" tab's KPI tiles, its
/// payment/category/top-product/time-series charts, and the period-over-period comparison.
///
/// <para>
/// When <c>categoryId</c> or <c>productId</c> narrows the request, every amount here is
/// computed from the matching sale <em>lines</em> rather than whole sales (a sale mixing
/// several categories should not credit all of its total to one), and montant-encaissé /
/// montant-restant / payment-method amounts are that line share prorated by how much of the
/// whole sale has actually been paid.
/// </para>
/// </summary>
public sealed record VentesStatsResponse(
    int TotalVentes,
    decimal ChiffreAffaires,
    decimal MontantEncaisse,
    decimal MontantRestant,
    decimal TotalAvoir,
    decimal VenteMoyenne,
    decimal VenteMax,
    int VentesPayees,
    int VentesPartielles,
    int VentesEnAttente,
    int VentesAnnulees,
    int ClientsUniques,
    decimal PaiementCash,
    decimal PaiementMobile,
    decimal PaiementCarte,
    decimal PaiementAutres,
    decimal MoyenneQuotidienne,
    decimal Croissance,
    IReadOnlyList<CategorySalesDto> CategorySales,
    IReadOnlyList<TopProductDto> TopProducts,
    IReadOnlyList<VenteStatsPointDto> Serie,
    IReadOnlyList<ServeurSalesDto>? ServeurSales = null,
    IReadOnlyList<StatsPersonDto>? Vendeurs = null,
    IReadOnlyList<StatsPersonDto>? Caissiers = null,
    decimal ConsigneEncaissee = 0,
    decimal ConsigneRemboursee = 0,
    IReadOnlyList<ConsigneClientStatsDto>? ConsigneClients = null);

/// <summary>
/// One client's consigne in the period: charged on their sales, given back (at the till or from
/// Clients), and the difference the shop still holds for them from that period. Consigne is a deposit,
/// not revenue, so it is kept out of the chiffre d'affaires and shown apart.
/// </summary>
public sealed record ConsigneClientStatsDto(string Client, decimal Encaissee, decimal Remboursee, decimal Nette);

/// <summary>A choice for the Statistiques Vendeur / Caissier filters: someone who rang up a sale
/// or recorded a payment in the period.</summary>
public sealed record StatsPersonDto(string UserId, string Nom);

// --- Caisse ---

/// <summary>
/// A cash register session, open or closed. Totals are live-computed for an open session
/// (see <c>CaisseEndpoints.ComputeLiveStatsAsync</c>) and stored as-of closing time for a
/// closed one, same as Lonnii Business's own <c>GET /caisse/status</c> and
/// <c>GET /caisse/historique</c>.
/// </summary>
public sealed record CaisseDto(
    int Id,
    string UserId,
    string UserName,
    DateTime DateOuverture,
    decimal MontantInitial,
    decimal MontantInitialCash,
    decimal MontantInitialMobile,
    DateTime? DateFermeture,
    decimal? MontantFinal,
    int TotalVentes,
    decimal TotalChiffreAffaires,
    decimal TotalEncaisse,
    decimal TotalAvoir,
    decimal PaiementCash,
    decimal PaiementMobile,
    decimal PaiementCarte,
    decimal PaiementAutres,
    decimal Ecart,
    bool EcartResolved,
    string? EcartResolutionNote,
    string Status,
    string? Notes,
    IReadOnlyList<CaisseRetraitDto>? Retraits = null,
    decimal? MontantFinalMobile = null,
    decimal MontantInitialCarte = 0,
    decimal? MontantFinalCarte = null,
    CaisseOrigineDto? Origine = null,
    decimal AvoirsSoldes = 0,
    decimal ConsigneEncaissee = 0,
    decimal ConsigneRemboursee = 0,
    decimal ResteAPayer = 0,
    IReadOnlyList<ServeurSalesDto>? ServeurSales = null)
{
    // ResteAPayer: what customers still owe, today, on the sales rung up in this session
    // (paiements partiels and factures not settled yet) - it shrinks as they come back and pay.

    public decimal TotalRetraits => Retraits?.Sum(r => r.Montant) ?? 0;

    /// <summary>The cash share of <see cref="TotalRetraits"/> - everything not explicitly
    /// tagged mobile money, so a withdrawal recorded before the split existed still counts here.</summary>
    public decimal TotalRetraitsCash => Retraits?.Where(r => r.ModePaiement != "mobile_money").Sum(r => r.Montant) ?? 0;

    public decimal TotalRetraitsMobile => Retraits?.Where(r => r.ModePaiement == "mobile_money").Sum(r => r.Montant) ?? 0;

    /// <summary>Cash the drawer should hold: cash float + cash taken − cash withdrawals.</summary>
    public decimal ExpectedCash => MontantInitialCash + PaiementCash - TotalRetraitsCash;

    /// <summary>Mobile money the till's account should hold: mobile float + mobile payments
    /// − mobile withdrawals.</summary>
    public decimal ExpectedMobile => MontantInitialMobile + PaiementMobile - TotalRetraitsMobile;

    /// <summary>Card-account balance the till should hold: card float + card payments taken.
    /// No withdrawal pool of its own - a card settlement is never pulled back out as cash.</summary>
    public decimal ExpectedCarte => MontantInitialCarte + PaiementCarte;

    /// <summary>False for a session closed with a cash count alone - every session closed
    /// before the mobile count existed, or by Lonnii Business. Its écart is cash only.</summary>
    public bool MobileCounted => MontantFinalMobile is not null;

    /// <summary>False for a session closed before the card count existed.</summary>
    public bool CarteCounted => MontantFinalCarte is not null;

    /// <summary>The mobile share of <see cref="Ecart"/>; the rest is cash (and card, if counted).</summary>
    public decimal EcartMobile => MontantFinalMobile is { } mobile ? mobile - ExpectedMobile : 0;

    /// <summary>The card share of <see cref="Ecart"/>; the rest is cash (and mobile, if counted).</summary>
    public decimal EcartCarte => MontantFinalCarte is { } carte ? carte - ExpectedCarte : 0;

    public decimal EcartCash => Ecart - EcartMobile - EcartCarte;

    /// <summary>What the till should hold in all, measured the same way <see cref="Ecart"/>
    /// was: a session closed on cash alone is expected to hold its cash alone.</summary>
    public decimal ExpectedTotal => ExpectedCash
        + (Status == "closed" && !MobileCounted ? 0 : ExpectedMobile)
        + (Status == "closed" && !CarteCounted ? 0 : ExpectedCarte);

    /// <summary>What was counted in all at closing; null while open.</summary>
    public decimal? CountedTotal => MontantFinal is { } cash ? cash + (MontantFinalMobile ?? 0) + (MontantFinalCarte ?? 0) : null;
}

/// <summary>One manual withdrawal ("Retirer de la caisse") from a session. <paramref name="ModePaiement"/>
/// is <c>cash</c> or <c>mobile_money</c> - which pool it came out of - defaulting to <c>cash</c>
/// for a row written before this distinction existed, since every withdrawal was cash then.</summary>
/// <summary>
/// Where a session's encaissements came from, for whoever checks the till: payments on sales made
/// during the session, and payments settling factures sold before it opened (an earlier shift's or
/// an older credit), with how many such factures.
/// </summary>
public sealed record CaisseOrigineDto(decimal VentesSession, decimal FacturesAnterieures, int FacturesAnterieuresCount,
    IReadOnlyList<FactureAnterieureLineDto>? Details = null);

/// <summary>One earlier facture paid during the session, as React's current_factures_ant_details: its
/// number (or the movement's description when someone else took it), client, amount, method and when.</summary>
public sealed record FactureAnterieureLineDto(string Numero, string? Client, decimal Montant, string ModePaiement, DateTime Date,
    decimal Reste = 0);

public sealed record CaisseRetraitDto(decimal Montant, string Motif, DateTime Date, string ModePaiement = "cash");

/// <summary>Response of <c>GET /api/caisse/status</c> - null when the caller has no open
/// session right now.</summary>
public sealed record CaisseStatusResponse(CaisseDto? Caisse);

/// <summary>Opens a new session; the float is split by how it will be counted back at
/// closing - <paramref name="MontantInitialCash"/> is what a shop actually reconciles
/// (<see cref="CaisseDto.Ecart"/>), while <paramref name="MontantInitialMobile"/> just
/// records the mobile-money balance the till starts with, e.g. to give change on a mobile
/// payment.</summary>
public sealed record OpenCaisseRequest(
    decimal MontantInitialCash, decimal MontantInitialMobile = 0, string? Notes = null,
    decimal MontantInitialCarte = 0);

/// <summary>Closes the caller's open session. <paramref name="MontantFinal"/> is the cash
/// counted in the drawer; <paramref name="MontantFinalMobile"/> the mobile-money balance and
/// <paramref name="MontantFinalCarte"/> the card-account balance found on the till's accounts.
/// All three are compared against what the session expects and the écart is the sum of their
/// differences. Mobile and card are optional so an older client that only sends cash still
/// closes, with a cash-only écart as before.</summary>
public sealed record CloseCaisseRequest(
    decimal MontantFinal, string? Notes = null, decimal? MontantFinalMobile = null,
    decimal? MontantFinalCarte = null);

/// <summary>Response of <c>GET /api/caisse/historique</c>.</summary>
public sealed record CaisseHistoryResponse(IReadOnlyList<CaisseDto> Caisses, int Total);

/// <summary>One entry of the vendeur filter dropdown on the caisse history screen.</summary>
public sealed record CaisseVendeurDto(string UserId, string UserName);

/// <summary>Values <see cref="ResolveEcartRequest.ResolutionType"/> accepts.</summary>
public static class EcartResolutionTypes
{
    /// <summary>The écart is explained (e.g. a rounding difference) and left as recorded.</summary>
    public const string Justified = "justified";

    /// <summary>The écart is accepted as an unrecovered loss (or gain) and left as recorded.</summary>
    public const string WrittenOff = "written_off";

    /// <summary>The counted amount was mistaken; corrects <c>MontantFinal</c> to the expected
    /// cash figure so the écart becomes zero.</summary>
    public const string Adjusted = "adjusted";
}

/// <summary>Resolves a non-zero écart on a closed session. <paramref name="ResolutionType"/>
/// is one of <see cref="EcartResolutionTypes"/>.</summary>
public sealed record ResolveEcartRequest(string ResolutionType, string? Notes = null);

/// <summary>Takes cash out of the caller's open session's drawer for something other than a
/// sale refund - buying supplies, paying a delivery, etc. Recorded as a <c>sortie</c>
/// <c>CaisseTransaction</c>, but - unlike an avoir refund - kept out of
/// <see cref="CaisseDto.PaiementCash"/> and <see cref="CaisseDto.TotalEncaisse"/>: it has
/// nothing to do with what a customer paid, so it only reduces the cash the drawer is
/// expected to hold, via <see cref="CaisseDto.TotalRetraits"/>.
/// <paramref name="Motif"/> is required - it is what the till's history shows for the
/// withdrawal, since "cash left the drawer" alone explains nothing.</summary>
/// <param name="ModePaiement"><c>cash</c> or <c>mobile_money</c> - which pool the withdrawal
/// comes out of, and which one it is checked against and deducted from.</param>
public sealed record WithdrawCaisseRequest(decimal Montant, string Motif, string ModePaiement = "cash");

// --- Paramètres: reçu et facture ---

/// <summary>
/// What every unset receipt setting falls back to. One copy, used by the API when it builds
/// a <see cref="ReceiptSettingsDto"/> and by the settings editor's live preview, so the
/// preview cannot drift from what actually prints.
///
/// The strings are the DEFAULTs Lonnii Business's own migrations gave those columns
/// (add_facture_text_columns.sql and the rest), kept identical so a shop that has never
/// opened this screen gets the same receipt in both applications.
/// </summary>
public static class ReceiptSettingsDefaults
{
    public const string ReceiptTitle = "REÇU DE VENTE";
    public const string FactureTitle = "FACTURE";
    public const string FactureNoticeTitle = "À RÉGLER À LA CAISSE";
    public const string FactureNoticeText = "Merci de présenter cette facture pour le paiement";
    public const string FactureFooterText = "Merci de votre visite!";
    public const string ReceiptFooterText = "Merci pour votre achat!";
    public const string SellerLabel = "Vendeur";

    /// <summary>The waiter / agent field's default name ("Serveur"). The shop renames it in
    /// Paramètres Reçu et Facture; the plural names the list and the stats.</summary>
    public const string ServeurLabel = "Serveur";
    public const string ServeurLabelPlural = "Serveurs";
    public const string AvoirNoticeTitle = "NOTE IMPORTANTE:";
    public const string AvoirNoticeText = "Le client peut présenter ce reçu pour récupérer un avoir de";

    public const string FontFamily = "Courier New";
    public const int FontSize = 11;
    public const int TitleFontSize = 16;

    /// <summary>Smallest and largest body text, in points. The receipt is printed on a
    /// narrow roll, so a size outside this range either stops being legible or starts
    /// wrapping the item table.</summary>
    public const int MinFontSize = 8;

    public const int MaxFontSize = 20;

    public const int MinTitleFontSize = 10;
    public const int MaxTitleFontSize = 30;

    /// <summary>The typefaces offered in the editor. Same list the web app presents, and all
    /// of them ship with Windows, so a receipt configured on one till prints identically on
    /// another rather than silently falling back to a substitute.</summary>
    public static readonly IReadOnlyList<string> FontFamilies =
        ["Courier New", "Arial", "Helvetica", "Times New Roman", "Georgia", "Verdana"];

    /// <summary>Clamps a stored or user-supplied size into the allowed range.</summary>
    public static int ClampFontSize(int size) => Math.Clamp(size, MinFontSize, MaxFontSize);

    public static int ClampTitleFontSize(int size) => Math.Clamp(size, MinTitleFontSize, MaxTitleFontSize);

    /// <summary>What a document hides before the shop has chosen anything. Only the signature
    /// zone: every other section either printed before templates existed, or has no content
    /// until the shop fills in the field behind it, so this keeps an unconfigured workspace
    /// printing exactly the ticket it always did.</summary>
    public static readonly IReadOnlyList<string> DefaultHiddenSections = [ReceiptSections.Signature];

    public const int MaxLegalTextLength = 1000;
}

/// <summary>
/// The printed layouts a reçu or a facture can use. Each document picks its own, because a
/// shop commonly hands out a till ticket as a receipt but an A4 invoice to business clients.
/// </summary>
public static class ReceiptTemplates
{
    /// <summary>The 80 mm till ticket - the only layout that existed before templates.</summary>
    public const string Ticket = "ticket";

    /// <summary>A 58 mm ticket: each item on two lines, so it fits the narrow roll.</summary>
    public const string Compact = "compact";

    /// <summary>A full page: sender and recipient blocks, a bordered item table, totals with
    /// tax and down-payment lines, signature and legal footer.</summary>
    public const string A4 = "a4";

    /// <summary>The A4 layout drawn on a half-size page (148 x 210 mm).</summary>
    public const string A5 = "a5";

    public static readonly IReadOnlyList<string> All = [Ticket, Compact, A4, A5];

    /// <summary>A full-page layout (A4 or A5): printed on one page, scaled to fit its height.</summary>
    public static bool IsPage(string? template) => template is A4 or A5;

    public static string Label(string template) => template switch
    {
        Compact => "Ticket compact (58 mm)",
        A4 => "A4 détaillé",
        A5 => "A5 détaillé",
        _ => "Ticket (80 mm)",
    };

    /// <summary>An unknown or missing value prints as the ticket rather than failing.</summary>
    public static string Normalise(string? template) =>
        All.FirstOrDefault(t => string.Equals(t, template?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Ticket;
}

/// <summary>How a workspace's TVA rate relates to the prices it sells at.</summary>
public static class TvaModes
{
    /// <summary>Prices already include TVA. Nothing changes at the till; the printed document
    /// splits the total back into HT and TVA.</summary>
    public const string Incluse = "incluse";

    /// <summary>Prices are HT. The till adds TVA on top and the sale is recorded TTC, so
    /// payments, the balance due and the caisse all count the tax the customer paid.</summary>
    public const string Ajoutee = "ajoutee";

    public static string Normalise(string? mode) =>
        string.Equals(mode?.Trim(), Ajoutee, StringComparison.OrdinalIgnoreCase) ? Ajoutee : Incluse;

    /// <summary>
    /// TVA on an HT amount, in whole currency units. The server and the till both call this,
    /// and every amount in the app is shown and paid in whole units - a fractional TVA would
    /// leave a paid-in-full sale owing a few centimes.
    /// </summary>
    public static decimal Added(decimal amountHt, decimal rate) =>
        Math.Round(amountHt * rate / 100m, 0, MidpointRounding.AwayFromZero);
}

/// <summary>
/// The parts of a printed document a shop can switch off, to save paper or because its trade
/// has no use for them. Stored as the list of <em>hidden</em> keys, so a section added later
/// prints by default rather than silently missing from every configured shop.
/// </summary>
public static class ReceiptSections
{
    public const string Logo = "logo";
    public const string Company = "company";
    public const string CompanyContact = "company_contact";
    public const string CompanyLegal = "company_legal";
    public const string Client = "client";
    public const string Seller = "seller";
    public const string Cashier = "cashier";
    public const string UnitPrice = "unit_price";
    public const string Discounts = "discounts";
    public const string Tva = "tva";
    public const string PaymentInfo = "payment_info";
    public const string PaymentHistory = "payment_history";
    public const string Notice = "notice";
    public const string Footer = "footer";
    public const string Qr = "qr";
    public const string Signature = "signature";

    /// <summary>The customer's box inside the signature zone. Some customers refuse to sign, so a
    /// shop can keep the cachet and drop this one.</summary>
    public const string ClientSignature = "client_signature";
    public const string LegalFooter = "legal_footer";

    /// <summary>The serveur chosen on the sale ("Servi par"). Prints only when the field is
    /// enabled and the sale has one, so it is not hidden by default.</summary>
    public const string Serveur = "serveur";

    public static readonly IReadOnlyList<string> All =
    [
        Logo, Company, CompanyContact, CompanyLegal, Client, Seller, Serveur, Cashier, UnitPrice, Discounts,
        Tva, PaymentInfo, PaymentHistory, Notice, Footer, Qr, Signature, ClientSignature, LegalFooter,
    ];

    /// <summary>The sections that can appear on a facture. An unpaid sale has no payment,
    /// cashier or payment history to show, so offering those switches would do nothing.</summary>
    public static readonly IReadOnlyList<string> Facture =
        All.Where(s => s is not (PaymentInfo or PaymentHistory or Cashier)).ToList();

    /// <param name="sellerLabel">The shop's own name for the seller ("Libellé du vendeur"),
    /// which the Seller section follows instead of the fixed "Vendeur".</param>
    /// <param name="serveurLabel">The shop's own name for the serveur field.</param>
    public static string Label(string section, bool facture, string? sellerLabel = null, string? serveurLabel = null) => section switch
    {
        Logo => "Logo",
        Company => "Nom de l'entreprise",
        CompanyContact => "Adresse, téléphone, email",
        CompanyLegal => "Mentions légales (RCCM, NIU…)",
        Client => "Client",
        Seller => string.IsNullOrWhiteSpace(sellerLabel) ? "Vendeur" : sellerLabel.Trim(),
        Serveur => string.IsNullOrWhiteSpace(serveurLabel) ? ReceiptSettingsDefaults.ServeurLabel : serveurLabel.Trim(),
        Cashier => "Caissier",
        UnitPrice => "Colonne prix unitaire",
        Discounts => "Sous-total et remises",
        Tva => "Détail TVA",
        PaymentInfo => "Paiement (mode, payé, reste)",
        PaymentHistory => "Historique des paiements",
        Notice => facture ? "Encadré « à régler »" : "Notice d'avoir",
        Footer => "Message de fin",
        Qr => "QR code de paiement",
        Signature => "Signature / cachet",
        ClientSignature => "Signature du client",
        LegalFooter => "Texte de bas de page",
        _ => section,
    };

    /// <summary>Reads a stored list. Null means the shop never chose, so it gets the defaults;
    /// an empty string means it chose to hide nothing.</summary>
    public static IReadOnlyList<string> Parse(string? stored) =>
        stored is null
            ? ReceiptSettingsDefaults.DefaultHiddenSections
            : Clean(stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>Drops unknown keys and duplicates, so a typo or a key from a newer client
    /// cannot be stored and then mean something different later.</summary>
    public static IReadOnlyList<string> Clean(IEnumerable<string>? sections) =>
        (sections ?? []).Select(s => s.Trim().ToLowerInvariant()).Where(All.Contains).Distinct().ToList();

    public static string Serialize(IEnumerable<string>? sections) => string.Join(",", Clean(sections));
}

/// <summary>
/// A workspace's receipt and invoice configuration, with every default already applied - a
/// caller can print straight from this without a fallback of its own.
/// </summary>
/// <param name="CompanyName">Null when the shop has not set one; the caller shows the
/// workspace name instead, which is the only name it knows.</param>
/// <param name="LogoUrl">API-relative, as <see cref="ImageUploadResponse.ImageUrl"/> - fetch
/// the bytes with the authenticated client, not by pointing an Image control at it.</param>
public sealed record ReceiptSettingsDto(
    string? CompanyName,
    string? NoteUnderQr,
    string? LogoUrl,
    string? QrCodeUrl,
    string ReceiptTitle,
    string FactureTitle,
    string FactureNoticeTitle,
    string FactureNoticeText,
    string FactureFooterText,
    string ReceiptFooterText,
    string SellerLabel,
    string AvoirNoticeTitle,
    string AvoirNoticeText,
    string FontFamily,
    int FontSize,
    int ReceiptTitleFontSize,
    int FactureTitleFontSize,
    string ReceiptTemplate = ReceiptTemplates.Ticket,
    string FactureTemplate = ReceiptTemplates.Ticket,
    IReadOnlyList<string>? ReceiptHiddenSections = null,
    IReadOnlyList<string>? FactureHiddenSections = null,
    string? CompanyAddress = null,
    string? CompanyPhone = null,
    string? CompanyEmail = null,
    string? CompanyLegalInfo = null,
    string? LegalFooterText = null,
    decimal? TvaRate = null,
    string TvaMode = TvaModes.Incluse,
    bool ReceiptPrintAfterSale = true,
    bool FacturePrintAfterSale = true,
    bool RemiseEnabled = false,
    bool TileShowQuantity = true,
    bool TileShowPrice = true,
    bool ReceiptAmountInWords = false,
    bool FactureAmountInWords = false,
    bool ServeurEnabled = false,
    string ServeurLabel = ReceiptSettingsDefaults.ServeurLabel,
    string ServeurLabelPlural = ReceiptSettingsDefaults.ServeurLabelPlural,
    decimal? PrelevementRate = null,
    bool LivraisonEnabled = false,
    bool FractionsEnabled = false,
    bool EmballagesSuivi = false,
    string? EmballagesUnite = null,
    string PageOrientation = PageOrientations.Portrait,
    bool PrelevementApresTva = false,
    // The shop's own names for the two charges ("Autres taxes", "Taxe communale"…).
    string? PrelevementLabel = null,
    string? EffortGuerreLabel = null,
    // "Taxe fixe par unité" switched on: only then does the product form offer it.
    bool EffortGuerreEnabled = false,
    // Emballages brought back in advance (beyond what is owed) kept as a client credit and
    // used on the next purchase. Off: a client can only bring back what they owe.
    bool EmballagesCreditAccepte = false)
{
    /// <summary>"Prélèvement" unless the shop renamed it.</summary>
    public string PrelevementName => string.IsNullOrWhiteSpace(PrelevementLabel) ? "Prélèvement" : PrelevementLabel.Trim();

    /// <summary>"Effort de guerre" unless the shop renamed it.</summary>
    public string EffortGuerreName => string.IsNullOrWhiteSpace(EffortGuerreLabel) ? "Effort de guerre" : EffortGuerreLabel.Trim();

    /// <summary>"2 caisses de 12" - the count with one product's emballage size and its own unit
    /// (each product's "Unité d'affichage" from Stock; "emballage" when it has none).</summary>
    public string Emballages(decimal count, int? contenance, string? unit = null) =>
        contenance is > 0 ? $"{Emballages(count, unit)} de {contenance}" : Emballages(count, unit);

    /// <summary>Per product: "1 + 1/2 caisse de 16 (Brafaso), 1 + 1/4 casier de 24 (Castel)" - each named
    /// product printed with its own display unit.</summary>
    public string EmballagesDetail(IEnumerable<(decimal Count, int? Contenance, string? Name, string? Unit)> parts)
    {
        var all = parts.Where(p => p.Count > 0).GroupBy(p => (p.Contenance, Name: p.Name?.Trim() ?? string.Empty, p.Unit))
            .Select(g =>
            {
                var label = Emballages(g.Sum(p => p.Count), g.Key.Contenance, g.Key.Unit);
                return g.Key.Name.Length > 0 ? $"{label} ({g.Key.Name})" : label;
            }).ToList();
        return all.Count == 0 ? Emballages(0) : string.Join(", ", all);
    }

    /// <summary>"8 caisses", "1 casier", "1 + 1/2 caisse", "3 emballages". The word is the product's own
    /// display unit (from Stock); "emballage" when none is given - a sale may mix units, so there is no
    /// single shop-wide word.</summary>
    public string Emballages(decimal count, string? unit = null)
    {
        var word = SaleCharges.RealUnit(unit) ?? "emballage";
        var plural = count >= 2 && !word.EndsWith('s') && !word.EndsWith('x') ? word + "s" : word;
        return $"{SaleCharges.CountLabel(count)} {plural.ToLower(System.Globalization.CultureInfo.CurrentCulture)}";
    }

    public bool Landscape => PageOrientations.Normalise(PageOrientation) == PageOrientations.Paysage;

    public IReadOnlyList<string> HiddenSections(bool facture) =>
        (facture ? FactureHiddenSections : ReceiptHiddenSections) ?? ReceiptSettingsDefaults.DefaultHiddenSections;

    public string Template(bool facture) => facture ? FactureTemplate : ReceiptTemplate;

    /// <summary>Whether the till opens the document for printing as soon as a sale is made.</summary>
    public bool PrintAfterSale(bool facture) => facture ? FacturePrintAfterSale : ReceiptPrintAfterSale;

    /// <summary>Whether an A4 document writes its total in words too ("Montant en lettres").</summary>
    public bool AmountInWords(bool facture) => facture ? FactureAmountInWords : ReceiptAmountInWords;

    /// <summary>The rate the till adds on top of prices, or null when prices already include it.</summary>
    public decimal? AddedTvaRate => TvaMode == TvaModes.Ajoutee && TvaRate is > 0 ? TvaRate : null;
}

/// <summary>
/// Saves the text side of the receipt configuration. The logo and QR code are not here:
/// they are files, uploaded and removed through their own routes, so saving the wording does
/// not require re-sending the images.
/// </summary>
public sealed record UpdateReceiptSettingsRequest(
    string? CompanyName,
    string? NoteUnderQr,
    string ReceiptTitle,
    string FactureTitle,
    string FactureNoticeTitle,
    string FactureNoticeText,
    string FactureFooterText,
    string ReceiptFooterText,
    string SellerLabel,
    string AvoirNoticeTitle,
    string AvoirNoticeText,
    string FontFamily,
    int FontSize,
    int ReceiptTitleFontSize,
    int FactureTitleFontSize,
    string? ReceiptTemplate = null,
    string? FactureTemplate = null,
    IReadOnlyList<string>? ReceiptHiddenSections = null,
    IReadOnlyList<string>? FactureHiddenSections = null,
    string? CompanyAddress = null,
    string? CompanyPhone = null,
    string? CompanyEmail = null,
    string? CompanyLegalInfo = null,
    string? LegalFooterText = null,
    decimal? TvaRate = null,
    string? TvaMode = null,
    bool? ReceiptPrintAfterSale = null,
    bool? FacturePrintAfterSale = null,
    bool? ReceiptAmountInWords = null,
    bool? FactureAmountInWords = null,
    bool? ServeurEnabled = null,
    string? ServeurLabel = null,
    string? ServeurLabelPlural = null,
    // Null leaves the stored value (older clients). Prélèvement: send 0 to turn it off.
    decimal? PrelevementRate = null,
    bool? LivraisonEnabled = null,
    bool? FractionsEnabled = null,
    bool? EmballagesSuivi = null,
    string? EmballagesUnite = null,
    string? PageOrientation = null,
    bool? PrelevementApresTva = null,
    // Null leaves the stored name; "" goes back to the default.
    string? PrelevementLabel = null,
    string? EffortGuerreLabel = null,
    bool? EffortGuerreEnabled = null,
    bool? EmballagesCreditAccepte = null);

/// <summary>How A4 / A5 pages are laid on the sheet.</summary>
public static class PageOrientations
{
    public const string Portrait = "portrait";
    public const string Paysage = "paysage";

    public static string Normalise(string? value) =>
        string.Equals(value?.Trim(), Paysage, StringComparison.OrdinalIgnoreCase) ? Paysage : Portrait;
}

/// <summary>"Activer remise" in Configuration - saved on its own, without the receipt wording.</summary>
public sealed record SaveRemiseSettingRequest(bool Enabled);

/// <summary>Configuration: what the Nouvelle Vente product tiles show, desktop and phone.</summary>
public sealed record SaveTileDisplayRequest(bool ShowQuantity, bool ShowPrice);

// --- Images ---

/// <summary>Returned after a photo upload, so the caller can show it immediately.</summary>
public sealed record ImageUploadResponse(string ImageUrl);

// --- Activation ---

/// <summary>
/// What a new installation sends to the licence server before it will run.
///
/// <para>
/// This is what makes a forged credentials file worthless: the server has never registered
/// the workspace such a file invents, so activation refuses it and the installation has no
/// way to proceed. The check is not something the customer's machine could be argued out
/// of - the data it needs simply is not there.
/// </para>
/// <para>
/// The admin credentials are required as well as the workspace id. Without them, anyone
/// who learned a group id could burn through a shop's machine allowance from outside.
/// </para>
/// </summary>
public sealed record ActivationRequest(
    string GroupId,
    string Email,
    string Password,
    string DeviceId,
    string? DeviceName = null,
    string Platform = "windows",
    string? AppVersion = null,
    string? HardwareSignature = null);

/// <summary>
/// The settings an installation runs on, and the authority for all of them. Stored locally
/// so the shop can then work offline; refreshed whenever it next reaches the server.
/// </summary>
public sealed record ActivationResponse(
    string GroupId,
    string GroupName,
    string Mode,
    int MaxDevices,
    int DevicesUsed,
    string CurrencyLabel,
    bool SubscriptionRequired,
    string? SubscriptionStatus,
    DateTime? SubscriptionExpiresAt,
    DateTime ActivatedAt,
    string? BackupToken = null,
    string? AdminUsername = null,
    string? AdminPhone = null,
    string? ActivityType = null,
    bool ServicesStock = false);

// --- Devices ---

/// <summary>
/// Binds another machine to this workspace - a new till, or one that was replaced.
///
/// <para>
/// Needs an administrator's credentials, and reaches the licence server: a shop adding
/// machines purely on its own hardware could grant itself any number. Counting them
/// centrally is what makes the allowance mean anything, and it is also how a copied
/// installation shows up, since every machine in the other shop is one nobody bound.
/// </para>
/// </summary>
public sealed record RegisterDeviceRequest(
    string Email,
    string Password,
    string DeviceId,
    string? DeviceName = null,
    string? AppVersion = null,
    string? Platform = null,
    string? GroupId = null);

/// <summary>A machine bound to the workspace, as the device list shows it.</summary>
public sealed record DeviceDto(
    string Id,
    string DeviceId,
    string? DeviceName,
    string Platform,
    string? AppVersion,
    DateTime RegisteredAt,
    DateTime LastSeenAt,
    bool IsCurrent);

/// <summary>The workspace's machines and what it is allowed.</summary>
public sealed record DeviceListResponse(int MaxDevices, int Used, IReadOnlyList<DeviceDto> Devices);

// --- Licence refresh ---

/// <summary>
/// Asks the licence server for this workspace's current settings. Sent periodically, and
/// whenever a shop reconnects after we have changed something for them.
/// </summary>
/// <param name="Events">Attempts to get round the licence this computer noticed since its last
/// check-in (see SecurityEventKinds). Null from versions that do not report them.</param>
/// <param name="HardwareSignature">This computer's second fingerprint (see Device.HardwareSignature),
/// so our server can tell a copied MachineGuid from the real machine. Null from older versions.</param>
/// <param name="BuildHash">A hash of the host's own program files, so our server can tell when they
/// were changed without the version changing - a program patched to dodge the licence. Null from older versions.</param>
/// <param name="Devices">When the shop's other devices were last seen by its host - the phones and tablets
/// on its Wi-Fi, which never check in with our server themselves. Null from older versions.</param>
public sealed record LicenceRefreshRequest(
    string GroupId, string DeviceId, string? AppVersion = null, IReadOnlyList<SecurityEventDto>? Events = null,
    string? HardwareSignature = null, string? BuildHash = null, IReadOnlyList<DeviceSeenDto>? Devices = null,
    IReadOnlyList<ShopSignInDto>? SignIns = null);

/// <summary>Someone who signed in at the shop (on the host, a poste or a phone on the Wi-Fi), sent along
/// with a licence check-in so the dashboard sees who works there, not only who came in from outside.</summary>
public sealed record ShopSignInDto(
    DateTime At, string? UserId, string? UserEmail, string? UserName, string? DeviceId, string? DeviceName,
    string? Platform, string? IpAddress, string? AppVersion);

/// <summary>One of the shop's devices as its host last saw it, sent along with a licence check-in.</summary>
public sealed record DeviceSeenDto(
    string DeviceId, DateTime LastSeenAt, string? AppVersion = null, string? DeviceName = null, string? Platform = null);

/// <summary>
/// Who is working at the shop right now, sent by its host to our server every minute or so for the
/// dashboard's "Temps réel". Same credentials as a licence refresh: the espace and one of its machines.
/// </summary>
public sealed record PresenceReportRequest(string GroupId, string DeviceId, IReadOnlyList<PresenceUserDto>? People,
    IReadOnlyList<AssistanceSessionDto>? Assistance = null, HostPowerDto? Power = null);

/// <summary>
/// Remote assistance opened at the shop (RustDesk), as its host reports it: open ones and those closed in
/// the last minutes, so the dashboard can show a "Connecter" button and keep who/when/how long.
/// Ages in seconds, like <see cref="PresenceUserDto"/>.
/// </summary>
public sealed record AssistanceSessionDto(
    string SessionId, string? RustDeskId, string? UserId, string? UserEmail, string? UserName, string? DeviceName,
    string? Platform, int OpenedSecondsAgo, int LastSeenSecondsAgo, int? ClosedSecondsAgo);

/// <summary>
/// The app saying remote assistance is open on this computer (sent every minute while it is, with
/// RustDesk's ID once known), or that it was closed. <paramref name="SessionId"/> is chosen by the app
/// for one opening of RustDesk.
/// </summary>
public sealed record AssistanceReportRequest(string SessionId, string? RustDeskId, bool Open);

/// <summary>One person on one device at the shop. Times are ages in seconds, not dates, so a shop
/// computer with a wrong clock still reports them right.</summary>
public sealed record PresenceUserDto(
    string? UserId, string? UserEmail, string? UserName, string? DeviceId, string? DeviceName,
    string? Platform, string? AppVersion, string? IpAddress, int SinceSecondsAgo, int LastSeenSecondsAgo);

/// <summary>One attempt to get round the licence, as the shop's computer noticed it.</summary>
/// <param name="Kind">One of SecurityEventKinds.</param>
/// <param name="At">When the computer noticed it, by its own clock (which may be the thing being cheated).</param>
/// <param name="Detail">A short note: the old value, how far the clock went back...</param>
public sealed record SecurityEventDto(string Kind, DateTime At, string? Detail = null);

/// <summary>
/// The workspace's settings as the licence server sees them now - always the authority,
/// overriding whatever the installation currently believes.
/// </summary>
/// <param name="ServerTime">
/// The server's own clock. The installation stores this rather than its own, so putting a
/// till's clock back cannot extend <paramref name="MustReconnectBy"/>.
/// </param>
/// <param name="MustReconnectBy">
/// When this installation stops working if it has not reached the server again. Computed
/// here, from server time, for the same reason.
///
/// <para>
/// <b>Null in local mode, and that is deliberate.</b> An offline licence is paid in full up
/// front, with no recurring fee, so there is nothing for a deadline to protect - and the
/// tier is sold on working with no internet at all. A deadline there would punish the
/// customer who paid the most. Only online mode, sold cheaply against a yearly fee, has a
/// reason to keep checking in.
/// </para>
/// </param>
public sealed record LicenceRefreshResponse(
    string GroupId,
    string GroupName,
    string Mode,
    int MaxDevices,
    int DevicesUsed,
    string CurrencyLabel,
    bool SubscriptionRequired,
    string? SubscriptionStatus,
    DateTime? SubscriptionExpiresAt,
    bool IsBlocked,
    string? BlockReason,
    DateTime ServerTime,
    DateTime? MustReconnectBy,
    string? BackupToken = null,
    string? LicenceToken = null);

/// <summary>Asks this installation to reach the licence server now and renew its deadline.</summary>
public sealed record LicenceSyncRequest(string GroupId);

/// <summary>
/// Where this workspace stands against its offline deadline.
/// </summary>
/// <param name="Enforced">False for local mode, and for a workspace with no licence server.</param>
/// <param name="Expired">True once the deadline has passed: every group call is then refused.</param>
public sealed record LicenceStatusDto(
    bool Enforced,
    bool Expired,
    DateTime? Deadline,
    int DaysLeft,
    string? Message);

// --- First launch ---

/// <summary>
/// Brings a fresh installation to life from the credentials file we issued.
///
/// <para>
/// The file is sent rather than a path, because the person doing the setup is at a till on
/// the shop's network and the file is on their machine, not on the host running the API.
/// </para>
/// </summary>
/// <param name="CredentialsFile">The .lonnii file's bytes, base64 encoded.</param>
/// <param name="Passphrase">Sent to the customer separately from the file.</param>
/// <param name="DeviceId">Fingerprint of the machine being bound, derived by the client.</param>
public sealed record ApplyCredentialsRequest(
    string CredentialsFile,
    string Passphrase,
    string DeviceId,
    string? DeviceName = null,
    string? AppVersion = null);

/// <summary>Reports what the installation became, so the client can go straight to sign-in.</summary>
public sealed record ApplyCredentialsResponse(
    string GroupId,
    string GroupName,
    string AdminEmail,
    string Mode,
    int MaxDevices,
    int DevicesUsed,
    BackupInfoDto? CloudBackup = null);

// --- Charges ---

/// <summary>One expense. Ported from Lonnii Business's <c>charges</c> table.</summary>
public sealed record ChargeDto(
    int Id,
    string Description,
    decimal Montant,
    string TypeCharge,
    string Categorie,
    DateTime Date,
    string? CreatedByName,
    bool IsRecurring,
    DateTime? RecurringEndDate,
    bool RecurringActive,
    int? RecurringSourceId,
    string? RecurringDay);

/// <summary>A charge category - name, description and colour, customisable per group.</summary>
public sealed record ChargeCategoryDto(int Id, string Nom, string? Description, string Color);

public sealed record ChargesListResponse(IReadOnlyList<ChargeDto> Charges);

/// <summary>Creates or edits a charge. <paramref name="IsRecurring"/> is only honoured when
/// <paramref name="TypeCharge"/> is <c>fixe</c> and the charge is not itself one already
/// generated from a recurring source (see <c>Charge.RecurringSourceId</c>); in every other
/// case the server silently treats it as false, matching backend/routes/gestionCharges.js's
/// own <c>shouldRecur</c> computation. <paramref name="RecurringEndDate"/> is required
/// whenever <paramref name="IsRecurring"/> is true and must cover at least the month after
/// <paramref name="Date"/>.</summary>
public sealed record SaveChargeRequest(
    string Description,
    decimal Montant,
    string TypeCharge,
    string Categorie,
    DateTime Date,
    bool IsRecurring = false,
    DateTime? RecurringEndDate = null,
    string? RecurringDay = null);

/// <summary>Response of <c>GET /api/charges/{id}</c> - the charge itself, its recurring
/// source when it was auto-created from one, every occurrence that source has generated so
/// far, and (for an active recurring source) when its next occurrence is due.</summary>
public sealed record ChargeDetailsResponse(
    ChargeDto Charge,
    ChargeDto SourceCharge,
    string ScheduleDescription,
    DateTime? NextScheduledDate,
    IReadOnlyList<ChargeDto> GeneratedCharges);

public sealed record SaveChargeCategoryRequest(string Nom, string? Description, string? Color);

/// <summary>Restarts a recurring charge stopped with <c>PUT /{id}/stop-recurring</c>,
/// optionally moving its end date - e.g. after negotiating a new lease term.</summary>
public sealed record ReactivateRecurringRequest(DateTime? RecurringEndDate = null);

/// <summary>Response of <c>GET /api/charges/stats</c> for one calendar year -
/// "Analyses" tab.</summary>
/// <param name="FixesAnnee">The year's <c>fixe</c> charges.</param>
/// <param name="VariablesAnnee">The year's <c>variable</c> charges.</param>
/// <param name="FixesParMois">Month (1-12) → fixe charges; the variable part is
/// <paramref name="ParMois"/> minus this.</param>
public sealed record ChargesStatsResponse(
    decimal Total,
    decimal MoyenneMensuelle,
    string CategoriePrincipale,
    IReadOnlyDictionary<int, decimal> ParMois,
    IReadOnlyDictionary<int, decimal> ParTrimestre,
    IReadOnlyDictionary<string, decimal> ParCategorie,
    decimal FixesAnnee,
    decimal VariablesAnnee,
    IReadOnlyDictionary<int, decimal> FixesParMois);

// --- Marges ---

/// <summary>Where a sale line's cost came from - see <see cref="MargeLineDto.CostSource"/>.</summary>
public static class MargeCostSources
{
    /// <summary>A recorded purchase price: the one in force when the sale was made (from
    /// the sale's stock history row) or, failing that, the product's current one.</summary>
    public const string Reel = "reel";

    /// <summary>No purchase price known - none recorded, or the product was deleted or
    /// renamed/reused since the sale: estimated as the line's own sale total less a 30%
    /// markup, the fallback rate Lonnii Business's gestionMarges.js applies.</summary>
    public const string Estime = "estime";

    /// <summary>Counted at zero cost - a vente-libre product (a service), same as the
    /// source app.</summary>
    public const string Aucun = "aucun";
}

/// <summary>One product's margin over the filtered period. <paramref name="Margin"/> is the
/// margin rate on revenue (taux de marque), in percent.</summary>
public sealed record MargeLineDto(
    string? ProductId,
    string Nom,
    string? CategoryId,
    string Categorie,
    int QuantiteVendue,
    decimal Revenue,
    decimal Cost,
    decimal Profit,
    decimal Margin,
    string CostSource);

public sealed record MargeCategoryDto(
    string? CategoryId,
    string Categorie,
    int QuantiteVendue,
    decimal Revenue,
    decimal Cost,
    decimal Profit,
    decimal Margin);

/// <summary>One calendar month (client-local) of the trailing-twelve-months chart.
/// <paramref name="Charges"/> is every charge; <paramref name="ChargesFixes"/> the fixe part of it.</summary>
public sealed record MargeMonthDto(DateOnly Mois, decimal Revenue, decimal Cost, decimal Charges, decimal ChargesFixes);

public sealed record MargeCategoryOptionDto(string Id, string Nom);

/// <summary>
/// Response of <c>GET /api/marges</c> - Lonnii Business's gestionMarges.js figures
/// (revenue, cost of sales, gross and net profit and their rates, per-product, per-category
/// and monthly breakdowns), plus the ratios derived from them and a comparison with the
/// preceding period of the same length.
/// </summary>
/// <param name="TotalCharges">Every charge in the period - never narrowed by a category
/// filter, since a charge has no product category. Same as the source app.</param>
/// <param name="ChargesFixes">The <c>fixe</c> charges - rent, salaries: owed whatever is sold.</param>
/// <param name="ChargesVariables">The <c>variable</c> charges - they move with activity, so
/// the break-even analysis counts them with the cost of sales.</param>
/// <param name="MargeCoutsVariables">MCV = revenue − cost of sales − variable charges.</param>
/// <param name="TauxMcv">MCV as a percentage of revenue.</param>
/// <param name="SeuilRentabilite">Charges fixes ÷ taux de MCV: the revenue at which the MCV
/// exactly pays the fixed charges. Null when the rate is not positive, since no amount of
/// revenue would then break even.</param>
/// <param name="PointMortDate">The day that revenue was reached, assuming sales spread
/// evenly over the period; null when it was not reached within it, or the period is unbounded.</param>
/// <param name="PreviousRevenue">Revenue of the preceding period of the same length; null
/// when the filter has no bounded date range to compare against.</param>
/// <param name="EstimatedLines">Sale lines whose cost is <see cref="MargeCostSources.Estime"/>.</param>
/// <param name="EstimatedRevenue">Revenue carried by those lines.</param>
/// <param name="CategoryOptions">Every product category in the group, for the filter.</param>
/// <param name="FixableEstimatedLines">Of <paramref name="EstimatedLines"/>, those whose product
/// still exists under the name it was sold as: entering its purchase price makes them exact.
/// The rest were sold as a product since deleted, or renamed and reused, before the cost at sale
/// was recorded - nothing can make those exact. Null from a server that predates the field.</param>
public sealed record MargesResponse(
    decimal TotalRevenue,
    decimal TotalCosts,
    decimal TotalCharges,
    decimal ChargesFixes,
    decimal ChargesVariables,
    decimal GrossProfit,
    decimal NetProfit,
    decimal GrossMargin,
    decimal NetMargin,
    int NombreVentes,
    decimal MargeCoutsVariables,
    decimal TauxMcv,
    decimal? SeuilRentabilite,
    DateOnly? PointMortDate,
    decimal? PreviousRevenue,
    decimal? PreviousGrossProfit,
    int EstimatedLines,
    decimal EstimatedRevenue,
    IReadOnlyList<MargeLineDto> Products,
    IReadOnlyList<MargeCategoryDto> Categories,
    IReadOnlyList<MargeMonthDto> Monthly,
    IReadOnlyList<MargeCategoryOptionDto> CategoryOptions,
    int? FixableEstimatedLines = null);

/// <summary>How far a forecast can be trusted - see <see cref="MargesPrevisionResponse.Fiabilite"/>.</summary>
public static class MargePrevisionFiabilite
{
    public const string Elevee = "elevee";
    public const string Moyenne = "moyenne";
    public const string Faible = "faible";
}

/// <summary>One month of the Prévisions chart. <paramref name="Prevu"/> false: actual
/// figures (bands equal to the value). Today's month is prévu: actual so far plus forecast.</summary>
public sealed record MargePrevisionMoisDto(
    DateOnly Mois, bool Prevu, decimal Revenue, decimal RevenueBas, decimal RevenueHaut,
    decimal MargeBrute, decimal BeneficeNet);

/// <summary>
/// Response of <c>GET /api/marges/previsions</c>: a statistical projection of the calendar
/// year from the shop's monthly history. Rates are percentages of revenue. Bas/haut are an
/// 80 % interval. "Réalisé" is the year to date, "restant" the forecast from today to 31/12;
/// <paramref name="BeneficeAnnee"/> = réalisé + revenue restant × taux de MCV − charges fixes
/// restantes, so a client can re-run it with other assumptions.
/// </summary>
/// <param name="MoisHistorique">Completed months the trend was fitted on.</param>
/// <param name="Saisonnier">Whether a per-calendar-month seasonal index was applied (Holt-Winters).</param>
/// <param name="ErreurMoyenne">Backtest: the last <paramref name="MoisTestes"/> months forecast
/// from the months before them, sum |actual - forecast| / sum actual, in %. Null under nine months.</param>
/// <param name="CroissanceMensuelle">Trend growth per month, % of the average month.</param>
/// <param name="ProbabiliteBenefice">Chance (%) that the year ends with a net profit.</param>
/// <param name="PointMortDate">Day cumulative revenue reaches <paramref name="SeuilAnnuel"/>
/// this year, past or forecast; null when not reached by 31/12.</param>
/// <param name="PremierMoisRentable">First month from today's whose forecast pays its fixed charges.</param>
/// <param name="CaJournalierNecessaire">Revenue per remaining day for the year to break even; 0 when already secured.</param>
/// <param name="ResultatCumule">Net result since the first recorded activity.</param>
/// <param name="DateRecuperationPertes">Month a negative <paramref name="ResultatCumule"/> is forecast to turn positive.</param>
public sealed record MargesPrevisionResponse(
    int Annee, int MoisHistorique, bool Saisonnier, string Fiabilite, decimal? ErreurMoyenne, int MoisTestes,
    decimal? CroissanceMensuelle,
    decimal TauxCoutVentes, decimal TauxChargesVariables, decimal TauxMcv, decimal ChargesFixesMensuelles,
    decimal RevenueRealise, decimal BeneficeRealise, decimal ChargesFixesRealisees,
    decimal RevenueRestant, decimal ChargesFixesRestantes,
    decimal RevenueAnnee, decimal RevenueAnneeBas, decimal RevenueAnneeHaut,
    decimal MargeBruteAnnee, decimal BeneficeAnnee, decimal BeneficeAnneeBas, decimal BeneficeAnneeHaut,
    decimal ProbabiliteBenefice,
    decimal? SeuilAnnuel, DateOnly? PointMortDate, decimal? SeuilMensuel, DateOnly? PremierMoisRentable,
    decimal? CaJournalierNecessaire, int JoursRestants,
    decimal ResultatCumule, DateOnly? DateRecuperationPertes, DateOnly? PremiereVente,
    IReadOnlyList<MargePrevisionMoisDto> Mois);

// --- Programme ---

/// <summary>One worker's day on the Programme board. <paramref name="Type"/> is one of
/// <c>Lonnii.Data.Entities.ProgrammeEntryTypes</c> ("travail", "reunion", "repos") - the
/// client owns the French label the same way it already does for other stored type strings.</summary>
public sealed record ProgrammeEntryDto(
    int Id,
    string UserId,
    string UserName,
    DateOnly Date,
    string Type,
    TimeSpan? HeureDebut,
    TimeSpan? HeureFin,
    string? Note);

/// <summary>Creates or edits one day of one worker's schedule. Saving a second entry for the
/// same worker and date replaces the first rather than adding a duplicate.</summary>
public sealed record SaveProgrammeEntryRequest(
    string UserId,
    DateOnly Date,
    string Type,
    TimeSpan? HeureDebut = null,
    TimeSpan? HeureFin = null,
    string? Note = null);

/// <summary>A notice on the Programme board - <paramref name="UserId"/> null means every
/// worker's printed sheet shows it; set, only that worker's does.</summary>
public sealed record ProgrammeAnnouncementDto(
    int Id,
    string? UserId,
    string? UserName,
    string Titre,
    string Message,
    DateOnly Date,
    string? CreatedByName);

public sealed record SaveProgrammeAnnouncementRequest(
    string? UserId,
    string Titre,
    string Message,
    DateOnly Date);

/// <summary>Response of <c>GET /api/programme</c> for one date range - every entry and
/// announcement in it, optionally narrowed to one worker's own (announcements addressed to
/// someone else are left out, but group-wide ones always come through).</summary>
public sealed record ProgrammeResponse(
    IReadOnlyList<ProgrammeEntryDto> Entries,
    IReadOnlyList<ProgrammeAnnouncementDto> Announcements);

// --- Amortissement ---

/// <summary>One year of a depreciation schedule - a row of <c>amortissement_echeances</c>.
/// <paramref name="ValeurDebutPeriode"/> and <paramref name="ValeurNetteComptable"/> are the
/// net book value at the start and end of the period.</summary>
public sealed record AmortissementEcheanceDto(
    int Annee,
    int NumeroAnnee,
    DateOnly DateDebut,
    DateOnly DateFin,
    decimal ValeurDebutPeriode,
    decimal DotationAnnuelle,
    decimal AmortissementCumule,
    decimal ValeurNetteComptable);

/// <summary>A fixed asset. The four figures at the end are computed for the current year, not
/// stored: <paramref name="AmortissementCumule"/> and <paramref name="ValeurNetteComptable"/>
/// as at 31 December, or as at the exit year for an asset sold or scrapped, whose schedule
/// stops there. <paramref name="TotalementAmorti"/> is true once an active asset's schedule has
/// run out.</summary>
public sealed record ImmobilisationDto(
    int Id,
    string Nom,
    string? Description,
    string Categorie,
    DateOnly DateAcquisition,
    decimal ValeurAcquisition,
    decimal ValeurResiduelle,
    int DureeAmortissement,
    string MethodeAmortissement,
    decimal? TauxDegressif,
    DateOnly? DateMiseEnService,
    string Statut,
    DateOnly? DateCession,
    decimal? ValeurCession,
    string? MotifSortie,
    string? NumeroInventaire,
    string? Localisation,
    string? Fournisseur,
    string? NumeroFacture,
    string? Notes,
    string? CreatedByName,
    decimal AmortissementCumule,
    decimal ValeurNetteComptable,
    decimal DotationAnneeCourante,
    bool TotalementAmorti);

/// <summary>Creates or edits a fixed asset. Its schedule is recomputed and stored on every
/// save. <paramref name="TauxDegressif"/> is the declining-balance coefficient, only read for
/// that method; null uses the fiscal default for the duration.</summary>
public sealed record SaveImmobilisationRequest(
    string Nom,
    string Categorie,
    DateOnly DateAcquisition,
    decimal ValeurAcquisition,
    decimal ValeurResiduelle,
    int DureeAmortissement,
    string MethodeAmortissement,
    decimal? TauxDegressif = null,
    DateOnly? DateMiseEnService = null,
    string? Description = null,
    string? NumeroInventaire = null,
    string? Localisation = null,
    string? Fournisseur = null,
    string? NumeroFacture = null,
    string? Notes = null);

/// <summary>Records an asset leaving the books. <paramref name="Statut"/> is <c>cede</c> (sold,
/// for <paramref name="ValeurCession"/>) or <c>reforme</c> (scrapped).</summary>
public sealed record CederImmobilisationRequest(
    string Statut,
    DateOnly DateCession,
    decimal? ValeurCession,
    string? MotifSortie);

/// <summary>Response of <c>GET /api/amortissement/{id}</c>. For an asset that has left the
/// books, <paramref name="VncALaSortie"/> is its net book value at the end of its exit year
/// and <paramref name="PlusMoinsValue"/> the sale price less that value (negative for a loss,
/// −VNC for a scrapped asset).</summary>
public sealed record ImmobilisationDetailsResponse(
    ImmobilisationDto Immobilisation,
    IReadOnlyList<AmortissementEcheanceDto> Echeances,
    decimal? VncALaSortie,
    decimal? PlusMoinsValue);

public sealed record AmortissementCategorieStatDto(string Categorie, int Nombre, decimal ValeurBrute, decimal ValeurNette);

/// <summary>The four summary tiles, over active assets only - as the source app.</summary>
public sealed record AmortissementStatsDto(
    int Annee,
    int TotalImmobilisations,
    decimal TotalValeurAcquisition,
    decimal DotationAnneeCourante,
    decimal AmortissementCumule,
    decimal ValeurNetteComptable,
    IReadOnlyList<AmortissementCategorieStatDto> ParCategorie);

/// <summary>Response of <c>GET /api/amortissement</c>: every asset of the group, newest
/// acquisition first, and the summary figures.</summary>
public sealed record AmortissementListResponse(
    IReadOnlyList<ImmobilisationDto> Immobilisations,
    AmortissementStatsDto Stats);

// --- Bilan & compte de résultat ---

/// <summary>One account line of the bilan or the compte de résultat.
/// <paramref name="SoldeManuel"/> is what was entered by hand - the écritures on a bilan
/// account, the typed amount on a résultat account; <paramref name="SoldeAuto"/> what the app
/// fed in from other modules (sales, stock, assets, charges); <paramref name="Solde"/> both
/// together.</summary>
public sealed record BilanCompteDto(
    int Id,
    string NumeroCompte,
    string Libelle,
    string TypeCompte,
    string? SousType,
    string? Description,
    bool IsSystem,
    decimal SoldeManuel,
    decimal SoldeAuto,
    decimal Solde);

/// <summary>The assets carried from the Amortissement module: gross value, cumulative
/// depreciation and net book value at the year-end.</summary>
public sealed record BilanImmobilisationsDto(decimal ValeurBrute, decimal Amortissements, decimal ValeurNette);

/// <summary>
/// Response of <c>GET /api/bilan?annee=</c>: the balance sheet at 31 December of
/// <paramref name="Annee"/>, or as of today for the current year
/// (<paramref name="IsProvisoire"/>). <paramref name="Ecart"/> is total actif − total passif;
/// zero means the sheet balances.
/// </summary>
public sealed record BilanResponse(
    int Annee,
    bool IsProvisoire,
    IReadOnlyList<BilanCompteDto> ActifImmobilise,
    IReadOnlyList<BilanCompteDto> ActifCirculant,
    IReadOnlyList<BilanCompteDto> TresorerieActif,
    IReadOnlyList<BilanCompteDto> CapitauxPropres,
    IReadOnlyList<BilanCompteDto> DettesLongTerme,
    IReadOnlyList<BilanCompteDto> DettesCourtTerme,
    IReadOnlyList<BilanCompteDto> TresoreriePassif,
    BilanImmobilisationsDto Immobilisations,
    decimal Stocks,
    decimal CreancesClients,
    decimal ResultatExercice,
    decimal TotalActif,
    decimal TotalPassif,
    decimal Ecart);

/// <summary>
/// What the compte de résultat took from the other modules for the year.
/// <paramref name="CoutMarchandisesVendues"/> is the cost of the goods actually sold, costed
/// exactly as Marges does; <paramref name="ChargesAchats"/> the charges filed under a purchase
/// category, which join it on account 60. <paramref name="VariationStocks"/> (stock fin − stock
/// début) is shown for information only - the cost of goods sold already accounts for what
/// left the shelves, so adding it again would count the same goods twice.
/// </summary>
/// <param name="StockDebutSaisi">False when no 1 January value was stored for the year yet, so
/// the one shown is a guess: today's stock for the year in progress (stored from then on, as
/// the source does), zero for a past year.</param>
/// <param name="VentesEstimees">Sale lines whose cost was estimated, as on the Marges screen.</param>
public sealed record ResultatIntegrationDto(
    decimal Ventes,
    decimal CoutMarchandisesVendues,
    decimal ChargesAchats,
    decimal Charges,
    decimal DotationAmortissement,
    decimal StockDebut,
    decimal StockFin,
    decimal VariationStocks,
    bool StockDebutSaisi,
    int VentesEstimees);

/// <summary>
/// Response of <c>GET /api/bilan/resultat?annee=</c>: income and expenses for one calendar
/// year, grouped SYSCOHADA-style into exploitation, financier and exceptionnel, each with its
/// own sub-result.
/// </summary>
public sealed record ResultatResponse(
    int Annee,
    IReadOnlyList<BilanCompteDto> ProduitsExploitation,
    IReadOnlyList<BilanCompteDto> ChargesExploitation,
    IReadOnlyList<BilanCompteDto> ProduitsFinanciers,
    IReadOnlyList<BilanCompteDto> ChargesFinancieres,
    IReadOnlyList<BilanCompteDto> ProduitsExceptionnels,
    IReadOnlyList<BilanCompteDto> ChargesExceptionnelles,
    ResultatIntegrationDto Integration,
    decimal TotalProduits,
    decimal TotalCharges,
    decimal ResultatExploitation,
    decimal ResultatFinancier,
    decimal ResultatExceptionnel,
    decimal ResultatNet,
    bool CalculAutomatique = true);

/// <summary>Whether the Bilan and compte de résultat feed themselves automatically from the
/// other modules (the default) or are kept entirely by hand, via écriture - see
/// <c>Lonnii.Data.Entities.ComptabiliteParametres</c>.</summary>
/// <param name="GrandLivreParVente">Configuration (user, 2026-11-28): the grand livre shows one line per sale
/// (true) or one line per day and account (false, the default - readable and printable for a busy shop).</param>
public sealed record ComptabiliteParametresDto(bool CalculAutomatique, bool GrandLivreParVente = false);

/// <param name="GrandLivreParVente">Null keeps the stored choice (older clients send only CalculAutomatique).</param>
public sealed record SaveComptabiliteParametresRequest(bool CalculAutomatique, bool? GrandLivreParVente = null);

/// <summary>One movement of an account in the grand livre. <see cref="Solde"/> is the running balance after
/// it, débit minus crédit (positive = débiteur).</summary>
public sealed record GrandLivreLigneDto(
    DateOnly Date, string? Piece, string Libelle, decimal Debit, decimal Credit, decimal Solde,
    // N° d'écriture of a hand-entered line - both halves of a double entry carry the same one.
    int? Numero = null);

/// <summary>One account of the grand livre over the period: balance brought forward, its movements, totals.</summary>
/// <param name="Table">"bilan" or "resultat" - a résultat account starts each exercice from zero.</param>
/// <param name="Tiers">41 Clients (and later 40 Fournisseurs): the same movements split per client,
/// one per sale and payment whatever the account's own grouping. Null for every other account.</param>
public sealed record GrandLivreCompteDto(
    string Numero, string Libelle, string Table,
    decimal SoldeOuverture, decimal TotalDebit, decimal TotalCredit, decimal SoldeCloture,
    IReadOnlyList<GrandLivreLigneDto> Lignes,
    IReadOnlyList<GrandLivreTiersDto>? Tiers = null);

/// <summary>One client (or supplier) inside its account: its own sub-account number, balance brought
/// forward, movements and totals. <paramref name="Numero"/> is null for a client never registered.</summary>
public sealed record GrandLivreTiersDto(
    string? Numero, string Nom,
    decimal SoldeOuverture, decimal TotalDebit, decimal TotalCredit, decimal SoldeCloture,
    IReadOnlyList<GrandLivreLigneDto> Lignes);

/// <summary>Response of <c>GET /api/bilan/grand-livre</c>.</summary>
/// <param name="ParVente">Sales shown one per line (Configuration), else one line per day and account.</param>
/// <param name="CalculAutomatique">Off: only the écritures entered by hand appear (as in the Bilan).</param>
public sealed record GrandLivreResponse(
    DateOnly Du, DateOnly Au, bool ParVente, bool CalculAutomatique,
    IReadOnlyList<GrandLivreCompteDto> Comptes, decimal TotalDebit, decimal TotalCredit);

/// <summary>Response of <c>GET /api/bilan/comptes</c> - the chart of accounts, without
/// balances.</summary>
public sealed record BilanComptesResponse(
    IReadOnlyList<BilanCompteDto> BilanComptes,
    IReadOnlyList<BilanCompteDto> ResultatComptes);

/// <summary>Creates or edits an account. <paramref name="TableType"/> is <c>bilan</c> or
/// <c>resultat</c> and cannot change on an edit.</summary>
public sealed record SaveBilanCompteRequest(
    string TableType,
    string NumeroCompte,
    string Libelle,
    string TypeCompte,
    string? SousType = null,
    string? Description = null);

/// <summary>A manual entry on a bilan account.</summary>
public sealed record BilanEcritureDto(
    int Id,
    int CompteId,
    string NumeroCompte,
    string CompteLibelle,
    DateOnly DateEcriture,
    string Libelle,
    decimal MontantDebit,
    decimal MontantCredit,
    string? Reference,
    string? Notes,
    string? CreatedByName,
    string TableType = TablesCompte.Bilan,
    // Optional client / supplier on 41 / 40: "client" or "fournisseur", the id ("divers" = 41100 / 40100),
    // and how to show it ("41101 · Awa").
    string? TiersType = null,
    string? TiersId = null,
    string? TiersLabel = null,
    // Double entry: the compte de contrepartie, which took the same amount the other way
    // (null = an écriture on one account only), and the N° d'écriture both lines share.
    int? ContrepartieCompteId = null,
    string? ContrepartieTableType = null,
    string? ContrepartieNumero = null,
    string? ContrepartieLibelle = null,
    int Numero = 0);

/// <summary>Creates or edits an écriture. Exactly one of debit and credit is expected to be
/// non-zero, though the server only requires that they are not both zero - as the source.
/// <paramref name="TableType"/> picks which table <paramref name="CompteId"/> is a row of -
/// <c>bilan</c> for any bilan account, or <c>resultat</c> for one of the compte de résultat's
/// four hand-fed accounts (produit/charge financier or exceptionnel) - every other résultat
/// account is fed by its own module and refuses an écriture.</summary>
public sealed record SaveBilanEcritureRequest(
    int CompteId,
    DateOnly DateEcriture,
    string Libelle,
    decimal MontantDebit,
    decimal MontantCredit,
    string? Reference = null,
    string? Notes = null,
    string TableType = TablesCompte.Bilan,
    // Optional, only on 41 Clients ("client") or 40 Fournisseurs ("fournisseur"); TiersId "divers" = 41100 / 40100.
    string? TiersType = null,
    string? TiersId = null,
    // Optional compte de contrepartie (user, 2026-12-01): the same amount is written on it the other
    // way (débit <-> crédit), so the entry balances. The client / supplier goes on whichever of the
    // two accounts is 41 Clients or 40 Fournisseurs.
    int? ContrepartieCompteId = null,
    string? ContrepartieTableType = null);

/// <summary>Sets the stock value at 1 January of <paramref name="Annee"/>.</summary>
public sealed record StockSnapshotRequest(int Annee, decimal StockValueDebut);

// --- Audit (présences) ---

/// <summary>Sent by every signed-in client about once a minute: "I am still here, on this
/// screen, at this machine". <paramref name="UtcOffsetMinutes"/> is the machine's offset from
/// UTC, so the server files the stretch under the shop's calendar day, not its own.</summary>
public sealed record PresenceHeartbeatRequest(string? Module, string? DeviceName, int UtcOffsetMinutes);

/// <summary>Values of <see cref="AttendanceMemberDto.Status"/>, as the web app spells them.</summary>
public static class AttendanceStatuses
{
    public const string EnLigne = "en-ligne";
    public const string Inactif = "inactif";
    public const string Retard = "retard";
    public const string Absent = "absent";
    public const string Repos = "repos";
    public const string HorsLigne = "hors-ligne";
}

/// <summary>
/// One member's attendance today and this week.
/// </summary>
/// <param name="ScheduleType">Today's Programme entry type (travail, reunion, repos), or null
/// when nothing is planned for them today.</param>
/// <param name="RetardMinutes">Minutes after the planned start of the first connection today,
/// when beyond the 5-minute grace; otherwise null.</param>
/// <param name="Productivity">Worked ÷ planned this week, capped at 100; null with nothing planned.</param>
public sealed record AttendanceMemberDto(
    string UserId,
    string Name,
    string? Email,
    string Role,
    string Status,
    int? RetardMinutes,
    DateTime? FirstLoginAt,
    DateTime? LastSeenAt,
    string? CurrentModule,
    string? DeviceName,
    string? IpAddress,
    string? ScheduleType,
    TimeSpan? ScheduleStart,
    TimeSpan? ScheduleEnd,
    int WeekMinutesWorked,
    int WeekMinutesScheduled,
    int? Productivity);

public sealed record AttendanceResponse(DateOnly Date, IReadOnlyList<AttendanceMemberDto> Members);

/// <summary>One connected stretch in a member's history.</summary>
public sealed record WorkSessionDto(
    DateTime LoginAt, DateTime? LogoutAt, int DurationMinutes, bool IsOpen, string? DeviceName, string? IpAddress);

/// <summary>A day in a member's history, with its planned hours for comparison.</summary>
public sealed record WorkDayDto(
    DateOnly Date,
    int TotalMinutes,
    string? ScheduleType,
    TimeSpan? ScheduleStart,
    TimeSpan? ScheduleEnd,
    IReadOnlyList<WorkSessionDto> Sessions);

public sealed record MemberWorkHistoryResponse(string UserId, string Name, IReadOnlyList<WorkDayDto> Days);

// --- Paramètres: consommation données ---

/// <summary>One section of the data-consumption breakdown. <paramref name="Bytes"/> is the web
/// app's per-row estimate, not a measurement.</summary>
public sealed record DataConsumptionRowDto(string Key, string Label, string Section, int Count, long Bytes);

public sealed record DataConsumptionResponse(
    int? Year,
    int TotalRecords,
    long TotalBytes,
    int Sections,
    int SectionsWithData,
    int TotalFiles,
    int TotalMembers,
    IReadOnlyList<DataConsumptionRowDto> Rows);

// --- Paramètres: transfert d'espace (export / import) ---

/// <summary>
/// What an exported <c>.db</c> file says about itself, read back from its manifest table
/// before anything in it is trusted.
/// </summary>
/// <param name="FormatVersion">Bumped whenever the file layout changes; see
/// <c>EspaceArchive.FormatVersion</c>. A file from a newer version is refused.</param>
public sealed record EspaceExportManifestDto(
    int FormatVersion,
    DateTime ExportedAt,
    string SourceGroupId,
    string SourceGroupName,
    int RecordCount,
    int ImageCount);

/// <summary>One line of the "what was transferred" table shown after an export or import.</summary>
public sealed record EspaceTransferSectionDto(string Label, int Count);

/// <summary>The outcome of a successful import.</summary>
public sealed record EspaceImportResultDto(
    string SourceGroupName,
    DateTime ExportedAt,
    int RecordCount,
    int ImageCount,
    IReadOnlyList<EspaceTransferSectionDto> Sections);

// --- Cloud backup ---

/// <summary>One photo as the backup refers to it: the folder and the stored filename.</summary>
public sealed record BackupImageRef(string Folder, string Name);

/// <summary>What the licence server holds for a workspace, as it answers <c>GET /api/backup/info</c>.</summary>
/// <param name="Epoch">
/// Identifies one unbroken line of backups. A machine may only add to the line it started or
/// restored from, which is what stops a freshly installed, empty host from overwriting a
/// shop's real backup with nothing.
/// </param>
public sealed record BackupInfoDto(
    bool Exists,
    string? Epoch,
    DateTime? SnapshotAt,
    int RecordCount,
    int ImageCount,
    long SizeBytes);

/// <summary>Opens (or confirms) a line of backups. <paramref name="Epoch"/> is null for a host that has never backed up.</summary>
public sealed record BackupBeginRequest(string? Epoch);

public sealed record BackupBeginResponse(string Epoch, bool Created);

/// <summary>
/// One member of an online shop as its own computer knows them, sent to our server so the same
/// person can sign in there too (another computer, remote access, the phone). Privileges travel
/// by name: their ids differ between databases.
/// </summary>
public sealed record AccountSyncMember(
    string IdUser,
    string Email,
    string? Username,
    string? FirstName,
    string? LastName,
    string? Phone,
    string? PasswordHash,
    DateTime? PasswordChangedAt,
    string Role,
    DateTime RoleAssignedAt,
    IReadOnlyList<string> CorePrivileges,
    IReadOnlyList<string> OptionPrivileges,
    IReadOnlyList<string> GestionPrivileges);

/// <summary>Body of <c>PUT /api/backup/accounts</c>.</summary>
public sealed record AccountSyncRequest(IReadOnlyList<AccountSyncMember> Members);

/// <summary>What our server did with an <see cref="AccountSyncRequest"/>.</summary>
public sealed record AccountSyncResponse(int Created, int Joined, int Updated);

public sealed record BackupImagesRequest(IReadOnlyList<BackupImageRef> Images);

/// <summary>The photos the server does not hold yet - the only ones worth uploading.</summary>
public sealed record BackupImagesMissingDto(IReadOnlyList<BackupImageRef> Missing);

/// <summary>Where the host stands with its cloud backup, shown in Paramètres.</summary>
/// <param name="Applicable">False for a local-mode shop, or one with no licence server: nothing to back up to.</param>
/// <param name="Reason">Why it is not applicable or not currently possible, in words for the shopkeeper.</param>
public sealed record CloudBackupStatusDto(
    bool Applicable,
    bool Running,
    DateTime? LastSuccessAt,
    DateTime? LastAttemptAt,
    string? LastError,
    int LastRecordCount,
    int LastImageCount,
    string? Reason);

// --- Registration (licence server) ---

public sealed record RegistrationStartRequest(
    string ShopName,
    string Email,
    string Password,
    string DeviceId,
    string? DeviceName = null,
    string? Username = null,
    string? Phone = null,
    string? Platform = null);

public sealed record RegistrationStartResponse(string RequestId, DateTime ExpiresAt);

public sealed record RegistrationVerifyRequest(string RequestId, string Code);

/// <summary>The shop now exists on the licence server, awaiting our approval.</summary>
public sealed record RegistrationVerifyResponse(string GroupId, string ApprovalStatus);

/// <summary>
/// An existing shop owner adds another espace. Authenticated by email and password, like
/// activation: the caller is a host that has nothing to sign in with yet.
/// </summary>
public sealed record RegistrationEspaceRequest(string Email, string Password, string ShopName, string DeviceId);

/// <summary>An espace registered with Lonnii and waiting for its approval before this machine can
/// build and open it.</summary>
public sealed record PendingEspaceDto(string GroupId, string Name, DateTime RequestedAt);

/// <summary>Picks up an approved espace: the online account's password, as for creating it.</summary>
public sealed record ActivatePendingEspaceRequest(string Password);

// --- Forgotten password (licence server) ---

/// <summary>Asks the licence server to email a reset code to a shop owner.</summary>
public sealed record PasswordResetStartRequest(string Email);

/// <summary>
/// The same answer whether or not the address belongs to a shop owner, so the endpoint does not
/// reveal who our customers are.
/// </summary>
public sealed record PasswordResetStartResponse(string RequestId, DateTime ExpiresAt);

public sealed record PasswordResetVerifyRequest(string RequestId, string Email, string Code, string NewPassword);

public sealed record PasswordResetVerifyResponse(bool Changed);

// --- Forgotten password (as the desktop host exposes it to the login screen) ---

/// <summary>The email or username typed on the login screen.</summary>
public sealed record ForgotPasswordStartRequest(string Identifier);

/// <summary><paramref name="MaskedEmail"/> says where the code went without spelling it out.</summary>
public sealed record ForgotPasswordStartResponse(string RequestId, DateTime ExpiresAt, string MaskedEmail);

public sealed record ForgotPasswordVerifyRequest(string RequestId, string Identifier, string Code, string NewPassword);

/// <summary>The tag the owner reads out to Lonnii to get an offline reset code (see ResetCode).</summary>
public sealed record OfflineResetTagResponse(string AccountTag);

public sealed record OfflineResetApplyRequest(string Identifier, string Code, string NewPassword);

// --- Registration (as the desktop host exposes it to its own client) ---

/// <summary>The email and shop name come back with the code: the host keeps no state between the two steps.</summary>
public sealed record SetupRegisterVerifyRequest(string RequestId, string Code, string Email, string ShopName);

/// <summary>Whether this host has a registration awaiting our approval, so the window can resume it.</summary>
public sealed record PendingRegistrationDto(bool Pending, string? Email, string? ShopName);

/// <summary>Turns an approved registration into a working installation. The password is asked
/// again rather than stored: the host never keeps it between launches.</summary>
public sealed record SetupActivatePendingRequest(
    string Password,
    string DeviceId,
    string? DeviceName = null,
    string? AppVersion = null);

/// <summary>An existing Lonnii account asking which of its espaces it may install on a new
/// computer. Sent by a fresh host to the licence server, and by its client to the host.</summary>
public sealed record AccountEspacesRequest(string Email, string Password);

/// <summary>An approved espace the account administers. <paramref name="IsOwner"/>: it created it.</summary>
public sealed record AccountEspaceDto(string GroupId, string Name, string Mode, bool IsOwner);

/// <summary>Installs one of the account's existing espaces on this computer.</summary>
public sealed record SetupInstallEspaceRequest(
    string Email,
    string Password,
    string GroupId,
    string DeviceId,
    string? DeviceName = null,
    string? AppVersion = null);

// --- Errors ---

/// <summary>A failure response. <paramref name="Required"/> names the missing privilege on a 403.</summary>
public sealed record ApiError(string Error, string? Required = null);

// --- Paramètres: connexion ---

public static class ConnexionRoles
{
    /// <summary>The shop's own server: the API this client is talking to.</summary>
    public const string Boutique = "boutique";
    /// <summary>The central Lonnii server: licence, synchronisation, updates.</summary>
    public const string Central = "central";
    public const string Sauvegarde = "sauvegarde";
}

public static class ConnexionEtats
{
    public const string Connecte = "connecte";
    public const string HorsLigne = "hors_ligne";
    /// <summary>Not in use yet - an online backup that has never run.</summary>
    public const string Inactif = "inactif";
}

/// <summary>One server this espace depends on.</summary>
/// <param name="Hote">The machine's name, for the shop's own server; null for ours, which is never addressed.</param>
/// <param name="DernierContact">When it last answered (UTC).</param>
public sealed record ConnexionServeurDto(string Role, string Nom, string? Hote, string Etat, DateTime? DernierContact, string? Detail);

/// <summary>Response of <c>GET /api/parametres/connexion</c>.</summary>
/// <param name="Active">Whether the espace was activated against the central server at all.</param>
public sealed record ConnexionResponse(string Mode, bool Active, IReadOnlyList<ConnexionServeurDto> Serveurs)
{
    /// <summary>How the shop's server keeps itself awake; null from an older server.</summary>
    public HostPowerDto? Power { get; init; }
}

/// <summary>
/// The shop's server and sleep: whether it holds Windows awake, and whether this computer has Modern
/// Standby (it may stop when the screen turns off unless the screen is kept on).
/// </summary>
/// <param name="Supported">False off a shop's Windows computer (our server, tests).</param>
/// <param name="KeepAwake">Windows accepted "system required": the computer does not sleep, the screen still turns off.</param>
/// <param name="ModernStandby">Recent laptop with Modern Standby ("S0 Low Power Idle").</param>
/// <param name="KeepScreenOn">"Garder l'écran allumé" chosen for this computer.</param>
/// <param name="ScreenHeld">Windows accepted "display required".</param>
/// <param name="OnBattery">Unplugged right now; null when unknown, false for a computer without battery.</param>
/// <param name="LidPresent">A laptop: closing the lid puts it to sleep whatever we ask.</param>
public sealed record HostPowerDto(
    bool Supported, bool KeepAwake, bool ModernStandby, bool KeepScreenOn, bool ScreenHeld, bool? OnBattery, bool LidPresent);

/// <summary>Body of <c>PUT /api/parametres/connexion/ecran</c>.</summary>
public sealed record KeepScreenOnRequest(bool KeepScreenOn);

/// <summary>One line in the top bar's notification panel.</summary>
/// <param name="Kind">stock, backup, annonce or caisse - the client picks an icon from it.</param>
/// <param name="Severity">info, warning or danger.</param>
/// <param name="Module">The menu key the line opens when clicked, or null.</param>
/// <param name="ActionId">What an action on the line acts on - for a caisse, its id (force close).</param>
public sealed record NotificationDto(string Kind, string Severity, string Title, string Message, string? Module, string? ActionId = null);

/// <summary>Response of <c>GET /api/notifications</c>.</summary>
public sealed record NotificationsResponse(IReadOnlyList<NotificationDto> Items);

/// <summary>Body of <c>POST/DELETE /api/push-token</c>, as the phone app sends it. Its userId is
/// ignored: the server takes the user from the sign-in token.</summary>
public sealed record PushTokenRequest(string? UserId, string? PushToken, string? Platform);

/// <summary>Kinds of <c>emballages_mouvements</c> rows.</summary>
public static class EmballageMouvementTypes
{
    public const string Inventaire = "inventaire";
    public const string RetourFournisseur = "retour_fournisseur";
    public const string Casse = "casse";
    /// <summary>Full crates delivered by a supplier. Tracks what the shop owes that supplier in
    /// emballages (reçus - rendus); it does not change the Vides, and the product's stock is still
    /// added the usual way.</summary>
    public const string RecuFournisseur = "recu_fournisseur";

    public static string Label(string? type) => type switch
    {
        Inventaire => "Inventaire",
        RetourFournisseur => "Retour fournisseur",
        RecuFournisseur => "Reçus du fournisseur",
        Casse => "Casse / perte",
        "retour_client" => "Rapportés par le client",
        _ => type ?? "",
    };
}

/// <summary>
/// One returnable product in Stock > Emballages. Pleins = the product's stock (null when stock is
/// not counted), Vides = empties in the shop, ChezClients = still owed by identified clients.
/// Total = everything the shop owns. Counts are in the product's unit, by quarters.
/// </summary>
public sealed record EmballageStockDto(
    string ProductId,
    string NomProduit,
    string? Unite,
    decimal? Pleins,
    decimal Vides,
    decimal ChezClients,
    decimal Total,
    decimal? ConsigneMontant,
    decimal ConsigneDetenue,
    int? Contenance = null,
    // Set when the row is a shared emballage type (interchangeable crates): ProductId and TypeId
    // are then the type's id, NomProduit its name, and Produits the products it groups.
    string? TypeId = null,
    List<EmballageProduitDto>? Produits = null);

/// <summary>One product of a shared emballage type, with its own full stock.</summary>
public sealed record EmballageProduitDto(string ProductId, string NomProduit, decimal? Pleins, decimal? ConsigneMontant, int? Contenance);

/// <summary>Interchangeable packaging: the products whose crates are the same.</summary>
public sealed record EmballageTypeDto(string Id, string Nom, List<string> ProductIds);

public sealed record SaveEmballageTypeRequest(string Nom, List<string> ProductIds);

/// <summary>A client holding empties: one line per product. Dus below 0 = brought back in advance.</summary>
public sealed record EmballageClientDto(
    string ClientNom,
    string? Telephone,
    string? Email,
    decimal TotalDus,
    decimal ConsigneVersee,
    DateTime? DernierAchat,
    List<EmballageClientLigne> Lignes);

/// <summary>What moved for one returnable product during a period (Stock > Emballages, date filter).
/// All positive except Inventaire (the net correction counts made, signed).</summary>
public sealed record EmballageFluxDto(
    string ProductId,
    string NomProduit,
    string? Unite,
    decimal PrisClients,
    decimal RapportesClients,
    decimal RetourFournisseur,
    decimal Casse,
    decimal Inventaire,
    decimal ConsigneFournisseur,
    decimal RecusFournisseur = 0);

/// <summary>A supplier's emballages: full crates received from them, empties sent back, and what
/// is still to give back (ARendre below 0 = sent back more than recorded as received).</summary>
public sealed record EmballageFournisseurDto(
    string SupplierId,
    string Nom,
    decimal Recus,
    decimal Rendus,
    decimal ARendre,
    DateTime? Dernier,
    List<EmballageFournisseurLigne> Lignes);

public sealed record EmballageFournisseurLigne(string ProductId, string NomProduit, string? Unite, decimal Recus, decimal Rendus, decimal ARendre);

public sealed record EmballageClientLigne(
    string ProductId,
    string NomProduit,
    string? Unite,
    decimal Dus,
    decimal ConsigneVersee,
    int? Contenance);

public sealed record EmballageMouvementDto(
    string Id,
    string? ProductId,
    string? NomProduit,
    string Type,
    decimal Quantite,
    decimal? Montant,
    string? ModePaiement,
    string? SupplierName,
    string? Note,
    string? CreatedByName,
    DateTime CreatedAt,
    // retour_client only: who brought the empties back (Note also carries the name for older clients).
    string? ClientNom = null,
    string? ClientTelephone = null);

/// <summary>
/// Inventaire: Quantite = the empties counted now (the server stores the difference).
/// Retour fournisseur / casse: Quantite = how many leave (positive). Montant = consigne the
/// supplier paid back, put into the caller's open caisse in ModePaiement.
/// </summary>
public sealed record EmballageMouvementRequest(
    string ProductId,
    string Type,
    decimal Quantite,
    decimal? Montant = null,
    string? ModePaiement = null,
    string? SupplierId = null,
    string? Note = null);

