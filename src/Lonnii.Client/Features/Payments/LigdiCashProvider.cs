// =====================================================================================
//  Lonnii Business — intégration LigdiCash (payin sans redirection, avec OTP)
// -------------------------------------------------------------------------------------
//  Ce fichier contient TOUS les appels faits à l'API LigdiCash. Il tourne sur le poste
//  de caisse de la boutique (application Windows) : les requêtes partent directement de
//  la caisse vers app.ligdicash.com en HTTPS, sans passer par un serveur Lonnii.
//
//  Déroulement d'un paiement :
//    1. ChargeAsync  : POST .../straight/checkout-invoice/create  → LigdiCash répond "00"
//                      + un token si la demande est acceptée (pas encore payée).
//    2. PollAsync    : GET  .../checkout-invoice/confirm/?invoiceToken=<token>
//                      toutes les 4 s, 15 fois maximum, jusqu'au statut final.
//    3. "completed"  : la caisse enregistre la vente.  "notcompleted" : refus, rien
//                      n'est enregistré.  Toujours "pending" après 1 minute : le caissier
//                      peut revérifier le MÊME token (ConfirmAsync), jamais recréer.
//
//  Le code OTP et le numéro du client ne sont jamais enregistrés ni écrits dans un
//  journal : ils existent seulement dans la requête envoyée pour ce paiement.
// =====================================================================================

using System.Net.Http;        // HttpClient : envoi des requêtes HTTP
using System.Net.Http.Json;   // JsonContent : transforme un objet C# en corps JSON
using System.Text.Json;       // JsonDocument : lecture des réponses JSON de LigdiCash

namespace Lonnii.Client.Features.Payments;

/// <summary>
/// LigdiCash aggregator: handles Orange Money BF (operator_id = 11) and Moov Money BF
/// (operator_id = 12) through a single POST endpoint. For Orange the customer generates a
/// one-time code on their phone via *144*4*6# then hands it to the cashier. For Moov the
/// customer validates on their own phone — the OTP field is left empty. No OTP value is
/// stored or logged; it lives only in the HTTP request body for that one charge. The Orange OTP
/// is tied to the amount: a code made for another amount is refused (Code17) and nothing is
/// debited. A charge counts as paid only once confirm says "completed".
/// </summary>
public sealed class LigdiCashProvider : IPaymentProvider
{
    // Endpoint de création d'un paiement sans redirection (le client ne voit aucune page web).
    private const string ApiUrl = "https://app.ligdicash.com/pay/v01/straight/checkout-invoice/create";

    // Endpoint de vérification du statut ; le token reçu à la création est ajouté à la fin.
    private const string ConfirmUrl = "https://app.ligdicash.com/pay/v01/redirect/checkout-invoice/confirm/?invoiceToken=";

    // Un seul client HTTP partagé par tous les paiements. Chaque appel doit répondre en
    // moins de 30 secondes ; l'attente du client (validation Moov, etc.) est gérée par PollAsync.
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    // Description de ce moyen de paiement (nom, champs à remplir dans Paramètres), définie
    // dans PaymentProviders.cs.
    public PaymentProviderInfo Info =>
        PaymentProviderRegistry.Planned.First(p => p.Id == PaymentProviderIds.MobileMoney);

    // Un compte LigdiCash est prêt à l'emploi quand la boutique a saisi l'Apikey ET le Token API.
    // L'opérateur n'est pas un réglage : le caissier le choisit à chaque vente.
    public bool IsConfigured(PaymentProviderSettings account) =>
        account.Values.ContainsKey("api_key")
        && account.Values.ContainsKey("api_token");

    // ---------------------------------------------------------------------------------
    //  ÉTAPE 1 — Création du paiement
    //  request : montant, référence de la vente, numéro du client, OTP, opérateur choisi.
    //  account : le compte LigdiCash de la boutique (Apikey + Token).
    // ---------------------------------------------------------------------------------
    public async Task<PaymentOutcome> ChargeAsync(
        PaymentRequest request, PaymentProviderSettings account, CancellationToken ct = default)
    {
        // Apikey du projet marchand LigdiCash, saisie par la boutique dans Paramètres.
        var apiKey   = account.Values.GetValueOrDefault("api_key")   ?? string.Empty;

        // Token API tel qu'enregistré sur le disque : chiffré par Windows (DPAPI).
        var rawToken = account.Values.GetValueOrDefault("api_token") ?? string.Empty;

        // Token API déchiffré, en mémoire seulement le temps de l'appel.
        var apiToken = PaymentSettingsStore.Unprotect(rawToken);

        // Nom affiché sur la facture LigdiCash : le nom donné au compte (ex. « LigdiCash caisse 1 »),
        // ou « Lonnii » s'il est vide.
        var storeName = account.Values.GetValueOrDefault("store_name")
                        ?? (string.IsNullOrWhiteSpace(account.Label) ? "Lonnii" : account.Label);

        // operator_id envoyé à LigdiCash : 11 = Orange Money Burkina, 12 = Moov Africa Burkina.
        // 1) l'opérateur choisi par le caissier dans la liste « Opérateur » de Ventes ;
        // 2) sinon, celui d'un ancien compte enregistré avec un opérateur fixe ;
        // 3) sinon Orange (11) par défaut.
        var operatorId = int.TryParse(request.CustomerValues?.GetValueOrDefault(CustomerInputKeys.Operator), out var chosen) ? chosen
                       : int.TryParse(account.Values.GetValueOrDefault("operator_id"), out var saved) ? saved
                       : 11;

        // Numéro du client mis au format LigdiCash : 226 + 8 chiffres, sans « + » ni espaces
        // (ex. « 70 35 03 85 » → « 22670350385 »).
        var phone = NormalizePhone(request.CustomerValues?.GetValueOrDefault(CustomerInputKeys.Phone) ?? string.Empty);

        // Code OTP donné par le client (Orange : généré par *144*4*6# pour ce montant exact).
        // Vide pour Moov, où le client valide sur son propre téléphone.
        var otp   = request.CustomerValues?.GetValueOrDefault(CustomerInputKeys.Otp) ?? string.Empty;

        // Montant en nombre entier : le franc CFA (XOF) n'a pas de centimes.
        var amount = (int)Math.Round(request.Amount);

        // Corps JSON de la requête de création, au format attendu par LigdiCash.
        var body = new
        {
            commande = new
            {
                invoice = new
                {
                    // Une seule ligne de facture : la vente entière, au montant total.
                    items = new[]
                    {
                        new
                        {
                            name        = storeName,          // nom du compte de la boutique
                            description = request.Reference,  // référence de la vente, ex. « V-20261205143012 »
                            quantity    = 1,
                            unit_price  = amount,
                            total_price = amount,
                        }
                    },
                    total_amount = amount,                                  // montant à débiter, en XOF
                    devise       = "XOF",                                   // franc CFA
                    description  = $"{storeName} — {request.Reference}",   // libellé visible dans LigdiCash
                    customer     = phone,                                   // numéro du client, 226XXXXXXXX
                    otp          = otp,                                     // code OTP (Orange) ou vide (Moov)
                    operator_id  = operatorId,                              // 11 Orange, 12 Moov
                },
                // Pas de redirection (la caisse n'ouvre aucune page) et pas de callback :
                // le statut est obtenu par l'endpoint confirm (voir PollAsync).
                return_url   = "",
                cancel_url   = "",
                callback_url = "",
            }
        };

        // Prépare la requête POST vers l'endpoint de création.
        using var msg = new HttpRequestMessage(HttpMethod.Post, ApiUrl);

        // Ajoute les en-têtes d'authentification (Apikey + Bearer token), voir AddHeaders.
        AddHeaders(msg, apiKey, apiToken);

        // Joint le corps JSON construit plus haut (Content-Type: application/json).
        msg.Content = JsonContent.Create(body);

        // Le token renvoyé par LigdiCash : il identifie ce paiement pour la vérification.
        string token;
        try
        {
            // Envoie la requête et attend la réponse de LigdiCash.
            using var resp = await Http.SendAsync(msg, ct);

            // Lit le texte JSON de la réponse.
            var json = await resp.Content.ReadAsStringAsync(ct);

            // Analyse ce JSON pour en lire les champs.
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // response_code « 00 » = LigdiCash a ACCEPTÉ la demande (« en cours de traitement »).
            // Cela NE veut PAS dire que le client a payé : le résultat vient de l'étape 2.
            var code = Text(root, "response_code");
            token = Text(root, "token") ?? string.Empty;

            // Tout autre code (ex. « 01 »), ou une réponse sans token, est un refus immédiat.
            // Le message « Echec (CodeXX) » de LigdiCash est traduit pour le caissier (voir Explain).
            // Rien n'est débité et la vente n'est pas enregistrée.
            if (code != "00" || token.Length == 0)
                return new PaymentOutcome(false, Error: Explain(Text(root, "response_text"), amount) ?? $"Paiement refusé (code {code ?? "inconnu"}).");
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException)
        {
            // Pas d'Internet, délai dépassé ou réponse illisible : message clair au caissier.
            return NetworkError(ex);
        }

        // Demande acceptée : on passe à l'étape 2, la vérification du statut avec ce token.
        return await PollAsync(token, apiKey, apiToken, ct);
    }

    // ---------------------------------------------------------------------------------
    //  « Vérifier à nouveau » : le caissier redemande le statut d'un paiement resté
    //  « pending ». On réutilise le MÊME token, sans créer de nouveau paiement, pour ne
    //  jamais débiter le client deux fois.
    // ---------------------------------------------------------------------------------
    public Task<PaymentOutcome> ConfirmAsync(string transactionId, PaymentProviderSettings account, CancellationToken ct = default) =>
        PollAsync(transactionId,
            account.Values.GetValueOrDefault("api_key") ?? string.Empty,
            PaymentSettingsStore.Unprotect(account.Values.GetValueOrDefault("api_token") ?? string.Empty), ct);

    /// <summary>
    /// LigdiCash's advice for payin: ask confirm every 3-5 s, 10-15 times. 15 x 4 s = one minute,
    /// enough for a Moov customer to approve on their phone. Still pending after that: the charge
    /// comes back Pending with its token, so the cashier checks the same charge again rather than
    /// creating a second one.
    /// </summary>
    // ---------------------------------------------------------------------------------
    //  ÉTAPE 2 — Vérification du statut (recommandation LigdiCash : toutes les 3 à 5 s,
    //  10 à 15 fois). Ici : toutes les 4 s, 15 fois = 1 minute au maximum.
    // ---------------------------------------------------------------------------------
    private static async Task<PaymentOutcome> PollAsync(string token, string apiKey, string apiToken, CancellationToken ct)
    {
        // Nombre maximum de vérifications pour ce paiement.
        const int attempts = 15;
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                // Attend 4 secondes avant chaque vérification (jamais moins de 3 s entre deux appels).
                await Task.Delay(TimeSpan.FromSeconds(4), ct);

                // GET .../confirm/?invoiceToken=<token> : le token est encodé pour l'URL.
                using var msg = new HttpRequestMessage(HttpMethod.Get, ConfirmUrl + Uri.EscapeDataString(token));

                // Mêmes en-têtes d'authentification qu'à la création.
                AddHeaders(msg, apiKey, apiToken);

                // Envoie la vérification et lit la réponse JSON.
                using var resp = await Http.SendAsync(msg, ct);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var root = doc.RootElement;

                // Seul le champ « status » décide du résultat du paiement.
                switch (Text(root, "status"))
                {
                    // Payé : la caisse enregistre la vente et garde le token comme référence.
                    case "completed":
                        return new PaymentOutcome(true, TransactionId: token);

                    // Échoué ou annulé (refus, annulation par le client, solde insuffisant) :
                    // la vente n'est pas enregistrée et le caissier voit pourquoi.
                    case "notcompleted":
                        return new PaymentOutcome(false, token,
                            Explain(Text(root, "response_text"), null)
                            ?? "Paiement non abouti : refusé, annulé par le client ou solde insuffisant. Rien n'a été débité.");
                }
                // « pending » (le client n'a pas encore validé), ou erreur technique passagère
                // (response_code « 01 », status vide) : on revérifie au tour suivant.
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // La fenêtre de paiement a été fermée : on arrête de vérifier.
                break;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException)
            {
                // Une vérification qui échoue (réseau, réponse illisible) n'est pas un refus :
                // la suivante peut passer.
            }
        }

        // Toujours « pending » après 1 minute : on rend la main au caissier avec le token.
        // Le bouton devient « Vérifier à nouveau » (ConfirmAsync, même token) ; aucun
        // nouveau paiement n'est créé, pour éviter un double débit.
        return new PaymentOutcome(false, token,
            "Le client n'a pas encore confirmé. Demandez-lui de valider sur son téléphone, puis cliquez « Vérifier à nouveau ». "
            + "Ne refaites pas un nouveau paiement : il pourrait être débité deux fois.", Pending: true);
    }

    // En-têtes envoyés à chaque appel LigdiCash (création et vérification).
    private static void AddHeaders(HttpRequestMessage msg, string apiKey, string apiToken)
    {
        msg.Headers.TryAddWithoutValidation("Apikey",        apiKey);              // clé du projet marchand
        msg.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiToken}"); // token API
        msg.Headers.TryAddWithoutValidation("Accept",        "application/json");  // réponse en JSON
    }

    // Lit un champ texte de la réponse JSON ; renvoie null si le champ est absent ou n'est pas un texte.
    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>LigdiCash answers "Echec (CodeXX)": said in words the cashier can act on (codes from
    /// developers.ligdicash.com, erreurs/sous-codes). Unknown codes keep LigdiCash's own text.</summary>
    // Traduit les réponses « Echec (CodeXX) » de LigdiCash en consignes pour le caissier.
    // Le texte d'origine de LigdiCash reste affiché entre parenthèses.
    private static string? Explain(string? responseText, int? amount)
    {
        // Pas de texte d'erreur : rien à traduire.
        if (string.IsNullOrWhiteSpace(responseText)) return null;

        // Cherche le numéro de code dans le texte, ex. « Echec (Code17) » → « 17 ».
        var match = System.Text.RegularExpressions.Regex.Match(responseText, @"Code\s*(\d+)");

        // Pas de code reconnaissable : on affiche le texte de LigdiCash tel quel.
        if (!match.Success) return responseText;

        // Montant de la vente, cité dans le message du Code17.
        var montant = amount is { } a ? $" de {Money.Format(a)}" : string.Empty;

        // Sous-codes de la documentation LigdiCash (erreurs/sous-codes, createInvoice).
        var meaning = match.Groups[1].Value switch
        {
            "00" => "Clés LigdiCash refusées : vérifiez l'Apikey et le Token dans Administration ▸ Paramètres ▸ Moyens de paiement.",  // échec d'authentification
            "02" => "Montant refusé par LigdiCash : hors des limites de l'opérateur (Orange 10, Moov 100, au plus 2 000 000 FCFA).",   // montant hors limites
            "15" => "Code OTP incorrect. Le client doit vérifier le code reçu ou en générer un nouveau.",                              // mauvais OTP
            "16" => "Code OTP expiré. Le client doit composer à nouveau *144*4*6# pour en générer un nouveau.",                        // OTP expiré
            "17" => $"Le code OTP ne correspond pas au montant{montant}. Le client doit générer un nouveau code pour exactement ce montant.", // OTP fait pour un autre montant
            "18" => "Le portefeuille LigdiCash de la boutique est insuffisant pour cette opération : contactez LigdiCash.",           // solde du wallet marchand
            _ => null,                                                                                                               // code inconnu
        };

        // Code connu : consigne + texte d'origine. Code inconnu : texte d'origine seul.
        return meaning is null ? responseText : $"{meaning} ({responseText})";
    }

    // Messages affichés quand LigdiCash ne peut pas être joint (aucun paiement n'a été créé).
    private static PaymentOutcome NetworkError(Exception ex) => ex switch
    {
        // Plus de 30 secondes sans réponse.
        OperationCanceledException => new PaymentOutcome(false, Error: "Délai dépassé — vérifiez la connexion Internet."),

        // Connexion impossible (pas d'Internet, serveur injoignable).
        HttpRequestException http when (http.InnerException?.Message ?? http.Message) is var m
            && (m.Contains("connect", StringComparison.OrdinalIgnoreCase)
                || m.Contains("refused", StringComparison.OrdinalIgnoreCase)
                || m.Contains("respond", StringComparison.OrdinalIgnoreCase))
            => new PaymentOutcome(false, Error: "Impossible de joindre le serveur LigdiCash — vérifiez la connexion Internet."),

        // Autre erreur HTTP : on affiche son code (ex. 500).
        HttpRequestException http => new PaymentOutcome(false, Error: $"Erreur réseau : {http.StatusCode?.ToString() ?? "connexion échouée"}."),

        // Réponse qui n'est pas du JSON valide.
        _ => new PaymentOutcome(false, Error: "Réponse inattendue du serveur LigdiCash."),
    };

    /// <summary>Ensures the number has the BF country prefix (226). Strips a leading zero or plus.</summary>
    // Met le numéro au format attendu par LigdiCash : 226 suivi des 8 chiffres.
    private static string NormalizePhone(string raw)
    {
        // Retire les espaces autour et un « + » au début (« +226… » → « 226… »).
        raw = raw.Trim().TrimStart('+');

        // Déjà avec l'indicatif du Burkina : on le garde tel quel.
        if (raw.StartsWith("226")) return raw;

        // Retire un zéro de tête éventuel (« 070… » → « 70… »).
        raw = raw.TrimStart('0');

        // Ajoute l'indicatif : « 70350385 » → « 22670350385 ».
        return "226" + raw;
    }
}
