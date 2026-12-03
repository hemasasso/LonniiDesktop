using System.Windows;
using System.Windows.Controls;
using Lonnii.Client.Services;
using Lonnii.Shared.Comptabilite;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Bilan;

/// <summary>Creates or edits a manual écriture on a bilan account. Says, as the amounts are
/// typed, whether the entry raises or lowers the chosen account's balance - the part of
/// debit/credit that is easy to get backwards.</summary>
public partial class BilanEcritureDialog : Window
{
    private sealed record CompteChoice(BilanCompteDto Compte, string TableType)
    {
        /// <summary>In the contrepartie list: one of the account's usual contreparties (Contreparties), shown first.</summary>
        public bool Suggere { get; init; }

        public override string ToString() => $"{(Suggere ? "★ " : string.Empty)}{Compte.NumeroCompte} — {Compte.Libelle}";
    }

    /// <summary>A client or supplier for the écriture; Id null = none (the account as a whole).</summary>
    private sealed record TiersChoice(string? Type, string? Id, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Lonnii.Client.Services.LonniiApiClient? _api;
    private List<TiersChoice>? _clients;
    private List<TiersChoice>? _suppliers;
    private string? _listError;
    private readonly BilanEcritureDto? _existing;
    private string? _shownType;
    private readonly List<CompteChoice> _choices;
    /// <summary>"No contrepartie" in the list (an écriture on one account only).</summary>
    private static readonly object AucuneContrepartie = "— Aucune (écriture sur un seul compte) —";

    public SaveBilanEcritureRequest? Result { get; private set; }

    /// <summary><paramref name="comptes"/> carries both tables; <paramref name="calculAutomatique"/>
    /// decides which résultat accounts are offered at all - see BilanEndpoints.EcritureEligible,
    /// which this mirrors.</summary>
    /// <param name="api">Lists the clients and suppliers an écriture on 41 / 40 may name; without it the
    /// field stays hidden.</param>
    public BilanEcritureDialog(
        BilanComptesResponse comptes, bool calculAutomatique, BilanEcritureDto? existing,
        int? compteId = null, string? tableType = null, Lonnii.Client.Services.LonniiApiClient? api = null)
    {
        InitializeComponent();
        _api = api;
        _existing = existing;

        // Amounts read "1 000" while they are typed (see MoneyInput).
        MoneyInput.GroupAsYouType(DebitBox);
        MoneyInput.GroupAsYouType(CreditBox);

        var choices = comptes.BilanComptes.Select(c => new CompteChoice(c, TablesCompte.Bilan))
            .Concat(comptes.ResultatComptes
                .Where(c => TypesCompteResultat.IsManuel(c.TypeCompte) || !calculAutomatique)
                .Select(c => new CompteChoice(c, TablesCompte.Resultat)))
            .ToList();
        CompteCombo.ItemsSource = choices;
        _choices = choices;

        if (existing is null)
        {
            HeaderText.Text = "Nouvelle écriture";
            DatePicker.SelectedDate = DateTime.Today;
            CompteCombo.SelectedItem = choices.FirstOrDefault(c => c.Compte.Id == compteId && c.TableType == tableType);
        }
        else
        {
            HeaderText.Text = "Modifier l'écriture";
            CompteCombo.SelectedItem = choices.FirstOrDefault(c => c.Compte.Id == existing.CompteId && c.TableType == existing.TableType);
            DatePicker.SelectedDate = existing.DateEcriture.ToDateTime(TimeOnly.MinValue);
            LibelleBox.Text = existing.Libelle;
            DebitBox.Text = Money.FormatPlain(existing.MontantDebit);
            CreditBox.Text = Money.FormatPlain(existing.MontantCredit);
            ReferenceBox.Text = existing.Reference ?? string.Empty;
            NotesBox.Text = existing.Notes ?? string.Empty;
        }

        foreach (var box in new[] { DebitBox, CreditBox })
        {
            box.TextChanged += (_, _) => Refresh();
            box.LostFocus += (_, _) =>
            {
                if (Money.TryParse(box.Text, out decimal v)) box.Text = Money.FormatPlain(v);
            };
        }
        FillContreparties(existing?.ContrepartieCompteId is { } contreId
            ? (contreId, existing.ContrepartieTableType ?? TablesCompte.Bilan) : null);

        CompteCombo.SelectionChanged += (_, _) =>
        {
            FillContreparties(ContrepartieCombo.SelectedItem is CompteChoice c ? (c.Compte.Id, c.TableType) : null);
            Refresh();
        };
        ContrepartieCombo.SelectionChanged += (_, _) => Refresh();

        Refresh();
        Loaded += async (_, _) =>
        {
            (CompteCombo.SelectedItem is null ? (Control)CompteCombo : LibelleBox).Focus();
            await LoadTiersAsync();
        };
    }

    /// <summary>
    /// The contrepartie list for the chosen account: "none", then its usual contreparties marked ★
    /// (53 Caisse, 51 Banque, 41 Clients for a sale…), then every other account. The account itself is
    /// left out. Keeps the current choice when it is still in the list.
    /// </summary>
    private void FillContreparties((int Id, string Table)? keep)
    {
        var compte = CompteCombo.SelectedItem as CompteChoice;
        var numero = compte?.Compte.NumeroCompte;
        var items = _choices
            .Select((c, index) => (Choice: c, Index: index, Rang: Lonnii.Shared.Comptabilite.Contreparties.RangSuggestion(numero, c.Compte.NumeroCompte)))
            .Where(x => compte is null || !(x.Choice.Compte.Id == compte.Compte.Id && x.Choice.TableType == compte.TableType))
            .OrderBy(x => x.Rang ?? int.MaxValue).ThenBy(x => x.Index)
            .Select(x => x.Choice with { Suggere = x.Rang is not null })
            .ToList();
        ContrepartieCombo.ItemsSource = new List<object> { AucuneContrepartie }.Concat(items).ToList();
        ContrepartieCombo.SelectedItem = keep is { } k
            ? items.FirstOrDefault(c => c.Compte.Id == k.Id && c.TableType == k.Table) ?? AucuneContrepartie
            : AucuneContrepartie;
    }

    /// <summary>Registered clients and suppliers with their account numbers, read once.</summary>
    private async Task LoadTiersAsync()
    {
        if (_api is null) return;
        try
        {
            var clients = await _api.GetClientsAsync();
            _clients = clients.Where(c => c.IsRegistered)
                .OrderBy(c => c.CompteNumero?.Length ?? 99).ThenBy(c => c.CompteNumero, StringComparer.Ordinal)
                .Select(c => new TiersChoice(TiersTypes.Client, c.Id, c.CompteNumero is null ? c.Nom : $"{c.CompteNumero} · {c.Nom}"))
                .Prepend(new TiersChoice(TiersTypes.Client, TiersTypes.Divers, $"{ClientsDivers.Numero} · {ClientsDivers.Nom}"))
                .ToList();
        }
        catch (Exception ex) when (ex is ApiException or System.Net.Http.HttpRequestException)
        {
            _listError = "La liste des clients n'a pas pu être lue.";
        }
        try
        {
            var suppliers = await _api.GetSuppliersAsync();
            _suppliers = suppliers
                .OrderBy(s => s.CompteNumero?.Length ?? 99).ThenBy(s => s.CompteNumero, StringComparer.Ordinal)
                .Select(s => new TiersChoice(TiersTypes.Fournisseur, s.Id, s.CompteNumero is null ? s.Name : $"{s.CompteNumero} · {s.Name}"))
                .Prepend(new TiersChoice(TiersTypes.Fournisseur, TiersTypes.Divers, "40100 · Fournisseurs divers"))
                .ToList();
        }
        catch (Exception ex) when (ex is ApiException or System.Net.Http.HttpRequestException)
        {
            _listError ??= "La liste des fournisseurs n'a pas pu être lue.";
        }
        _shownType = null;
        Refresh();
    }

    private static string? TiersTypeOf(CompteChoice? choice) => choice is { TableType: TablesCompte.Bilan } c
        ? c.Compte.SousType == SousTypesCompte.Clients ? TiersTypes.Client
        : c.Compte.SousType == SousTypesCompte.Fournisseurs ? TiersTypes.Fournisseur : null
        : null;

    /// <summary>Shows the client / supplier field when the account or its contrepartie is 41 Clients /
    /// 40 Fournisseurs (the server puts it on that one).</summary>
    private void RefreshTiers(CompteChoice? choice)
    {
        var type = TiersTypeOf(choice) ?? TiersTypeOf(ContrepartieCombo.SelectedItem as CompteChoice);
        TiersPanel.Visibility = type is null || _api is null ? Visibility.Collapsed : Visibility.Visible;
        if (type == _shownType) return;
        _shownType = type;
        if (type is null) { TiersCombo.ItemsSource = null; return; }

        var list = type == TiersTypes.Client ? _clients : _suppliers;
        TiersLabel.Text = type == TiersTypes.Client ? "Client (facultatif)" : "Fournisseur (facultatif)";
        var items = new List<TiersChoice> { new(null, null, "— Aucun (le compte en général) —") };
        if (list is not null) items.AddRange(list);
        TiersCombo.ItemsSource = items;
        var current = items.FirstOrDefault(i => i.Type == _existing?.TiersType && i.Id == _existing?.TiersId && i.Id is not null);
        TiersCombo.SelectedItem = current ?? items[0];
        TiersHint.Text = list is null
            ? _listError ?? "Chargement de la liste…"
            : type == TiersTypes.Client
                ? "L'écriture apparaîtra sur le compte de ce client (411…) dans le grand livre."
                : "L'écriture apparaîtra sur le compte de ce fournisseur (401…) dans le grand livre.";
    }

    /// <summary>True when a debit increases this account - actif (bilan) or charge (résultat);
    /// false when a credit does - passif (bilan) or produit (résultat).</summary>
    private static bool DebitIncreases(CompteChoice choice) => choice.TableType == TablesCompte.Resultat
        ? !TypesCompteResultat.IsProduit(choice.Compte.TypeCompte)
        : TypesCompteBilan.IsActif(choice.Compte.TypeCompte);

    private void Refresh()
    {
        RefreshTiers(CompteCombo.SelectedItem as CompteChoice);
        if (CompteCombo.SelectedItem is not CompteChoice choice)
        {
            CompteHint.Text = string.Empty;
            EffetText.Text = string.Empty;
            return;
        }

        var compte = choice.Compte;
        var debitAugmente = DebitIncreases(choice);
        var label = choice.TableType == TablesCompte.Resultat
            ? TypesCompteResultat.Label(compte.TypeCompte) : TypesCompteBilan.Label(compte.TypeCompte);
        CompteHint.Text = $"{label} — "
                          + (debitAugmente ? "un débit augmente ce compte, un crédit le diminue."
                                           : "un crédit augmente ce compte, un débit le diminue.");

        var debit = Money.TryParse(DebitBox.Text, out decimal d) ? d : 0m;
        var credit = Money.TryParse(CreditBox.Text, out decimal c) ? c : 0m;
        var effet = debitAugmente ? debit - credit : credit - debit;

        EffetText.Text = effet switch
        {
            > 0 => $"Le solde du compte {compte.NumeroCompte} augmentera de {Money.Format(effet)}.",
            < 0 => $"Le solde du compte {compte.NumeroCompte} diminuera de {Money.Format(-effet)}.",
            _ => string.Empty,
        };
        EffetText.SetResourceReference(TextBlock.ForegroundProperty, effet >= 0 ? "Success" : "Warning");

        // The other half: the same amount the other way.
        if (ContrepartieCombo.SelectedItem is CompteChoice contre)
        {
            var montant = debit - credit;
            // A pair that makes no sense (a sale against a purchase…) is flagged, never refused.
            var avertissement = Lonnii.Shared.Comptabilite.Contreparties.Avertissement(compte.NumeroCompte, contre.Compte.NumeroCompte);
            ContrepartieHint.Text = avertissement is not null
                ? "⚠ " + avertissement
                : montant == 0
                    ? $"Le compte {contre.Compte.NumeroCompte} recevra le même montant en sens inverse."
                    : $"Le compte {contre.Compte.NumeroCompte} sera {(montant > 0 ? "crédité" : "débité")} de {Money.Format(Math.Abs(montant))} : l'écriture est équilibrée.";
            ContrepartieHint.SetResourceReference(TextBlock.ForegroundProperty, avertissement is null ? "TextMuted" : "Warning");
        }
        else
        {
            ContrepartieHint.Text = "Facultatif. Les comptes ★ sont les contreparties habituelles de ce compte. "
                                    + "Sans contrepartie, l'écriture ne touche qu'un compte et le grand livre ne s'équilibre pas.";
            ContrepartieHint.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (CompteCombo.SelectedItem is not CompteChoice { Compte: var compte, TableType: var tableType })
        {
            ErrorText.Text = "Choisissez un compte.";
            CompteCombo.Focus();
            return;
        }

        if (DatePicker.SelectedDate is not { } date)
        {
            ErrorText.Text = "La date est requise.";
            DatePicker.Focus();
            return;
        }

        var libelle = LibelleBox.Text.Trim();
        if (libelle.Length == 0)
        {
            ErrorText.Text = "Le libellé est requis.";
            LibelleBox.Focus();
            return;
        }

        if (!TryAmount(DebitBox, out var debit) || !TryAmount(CreditBox, out var credit))
        {
            ErrorText.Text = "Montant invalide.";
            return;
        }

        if (debit == 0 && credit == 0)
        {
            ErrorText.Text = "Indiquez un montant au débit ou au crédit.";
            DebitBox.Focus();
            return;
        }

        static string? Text(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();

        var contre = ContrepartieCombo.SelectedItem as CompteChoice;
        if (contre is not null && contre.Compte.Id == compte.Id && contre.TableType == tableType)
        {
            ErrorText.Text = "Le compte de contrepartie doit être un autre compte.";
            ContrepartieCombo.Focus();
            return;
        }

        var tiers = TiersPanel.Visibility == Visibility.Visible ? TiersCombo.SelectedItem as TiersChoice : null;
        Result = new SaveBilanEcritureRequest(
            compte.Id, DateOnly.FromDateTime(date), libelle, debit, credit, Text(ReferenceBox), Text(NotesBox), tableType,
            tiers?.Id is null ? null : tiers.Type, tiers?.Id,
            contre?.Compte.Id, contre?.TableType);
        DialogResult = true;
    }

    private static bool TryAmount(TextBox box, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(box.Text)) return true;
        return Money.TryParse(box.Text, out value) && value >= 0;
    }
}
