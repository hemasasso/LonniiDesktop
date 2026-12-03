using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Lonnii.Client.Common;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Bilan;

/// <summary>
/// Builds a printable FlowDocument for the Bilan and Compte de Résultat tabs of BilanView.
///
/// Unlike <see cref="ReceiptDocument"/>, which draws one fixed-size page, this uses a real
/// FlowDocument paginator: a full chart of accounts easily runs past one page, and this is
/// meant to be handed to someone else (an owner, an accountant) rather than glanced at on
/// screen, so content has to keep flowing onto further pages instead of being cut off.
/// </summary>
public static class BilanDocument
{
    private static readonly Brush Muted = Brushes.DimGray;
    private static readonly Brush Warn = Brushes.Firebrick;
    private static readonly Brush RuleBrush = Brushes.Black;

    /// <summary>Opens the print preview - the pages laid out as they will print, on A4 - and
    /// prints from there once the printer is chosen. Printing to a PDF file works through the
    /// "Microsoft Print to PDF" printer the print dialog lists, which is how this also covers
    /// handing the statement to someone else as a file.</summary>
    /// <param name="footer">When set, every page ends with "footer - page X / N" (FooterPaginator).</param>
    public static void Print(FlowDocument document, string jobName, string? footer = null)
    {
        document.PageWidth = PrintPreviewWindow.A4.Width;
        document.PageHeight = PrintPreviewWindow.A4.Height;
        document.PagePadding = new Thickness(36, 36, 36, footer is null ? 36 : 44);
        document.ColumnWidth = double.PositiveInfinity;

        DocumentPaginator paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        if (footer is not null) paginator = new FooterPaginator(paginator, footer);
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        PrintPreviewWindow.Show(owner, paginator, jobName);
    }

    public static FlowDocument BuildBilan(BilanResponse b, string company)
    {
        var doc = NewDocument();
        Heading(doc, "BILAN", company, b.Annee, b.IsProvisoire);

        doc.Blocks.Add(SectionTitle("ACTIF"));
        var actif = NewTable();
        Accounts(actif, "Actif immobilisé", b.ActifImmobilise);
        Accounts(actif, "Actif circulant", b.ActifCirculant);
        Accounts(actif, "Trésorerie", b.TresorerieActif);
        TotalRow(actif, "TOTAL ACTIF", b.TotalActif);
        doc.Blocks.Add(actif);

        doc.Blocks.Add(SectionTitle("PASSIF"));
        var passif = NewTable();
        Accounts(passif, "Capitaux propres", b.CapitauxPropres);
        Accounts(passif, "Dettes à long terme", b.DettesLongTerme);
        Accounts(passif, "Dettes à court terme", b.DettesCourtTerme);
        if (b.TresoreriePassif.Count > 0) Accounts(passif, "Trésorerie passif", b.TresoreriePassif);
        TotalRow(passif, "TOTAL PASSIF", b.TotalPassif);
        doc.Blocks.Add(passif);

        if (b.Ecart != 0)
            doc.Blocks.Add(Note($"Écart actif / passif : {Money.Format(b.Ecart)} — le bilan ne s'équilibre pas.", warn: true));

        return doc;
    }

    public static FlowDocument BuildResultat(ResultatResponse r, string company)
    {
        var doc = NewDocument();
        Heading(doc, "COMPTE DE RÉSULTAT", company, r.Annee, r.Annee == DateTime.Now.Year);

        var i = r.Integration;
        doc.Blocks.Add(SectionTitle("Données intégrées automatiquement"));
        var integ = NewTable(labelStar: 3, amountStar: 1);
        Row(integ, "Ventes de marchandises", i.Ventes);
        Row(integ, "Coût des marchandises vendues", i.CoutMarchandisesVendues);
        Row(integ, "Charges (module Charges)", i.Charges);
        Row(integ, "Dotations aux amortissements", i.DotationAmortissement);
        Row(integ, "Stock début", i.StockDebut);
        Row(integ, "Stock fin", i.StockFin);
        Row(integ, "Variation de stocks (information)", i.VariationStocks);
        doc.Blocks.Add(integ);

        doc.Blocks.Add(SectionTitle("PRODUITS"));
        var produits = NewTable();
        Accounts(produits, "Produits d'exploitation", r.ProduitsExploitation);
        Accounts(produits, "Produits financiers", r.ProduitsFinanciers);
        Accounts(produits, "Produits exceptionnels", r.ProduitsExceptionnels);
        TotalRow(produits, "TOTAL PRODUITS", r.TotalProduits);
        doc.Blocks.Add(produits);

        doc.Blocks.Add(SectionTitle("CHARGES"));
        var charges = NewTable();
        Accounts(charges, "Charges d'exploitation", r.ChargesExploitation);
        Accounts(charges, "Charges financières", r.ChargesFinancieres);
        Accounts(charges, "Charges exceptionnelles", r.ChargesExceptionnelles);
        TotalRow(charges, "TOTAL CHARGES", r.TotalCharges);
        doc.Blocks.Add(charges);

        doc.Blocks.Add(SectionTitle("RÉSULTATS"));
        var resultats = NewTable(labelStar: 3, amountStar: 1);
        Row(resultats, "Résultat d'exploitation", r.ResultatExploitation);
        Row(resultats, "Résultat financier", r.ResultatFinancier);
        Row(resultats, "Résultat exceptionnel", r.ResultatExceptionnel);
        doc.Blocks.Add(resultats);
        doc.Blocks.Add(Note($"RÉSULTAT NET : {Money.Format(r.ResultatNet)}", warn: r.ResultatNet < 0));

        return doc;
    }

    /// <summary>The grand livre: one block per account - balance brought forward, movements with a running
    /// balance, account totals - then the general totals. Smaller type than the statements: it runs long.</summary>
    public static FlowDocument BuildGrandLivre(GrandLivreResponse g, string company)
    {
        var doc = NewDocument();
        doc.FontSize = 10;
        doc.Blocks.Add(new Paragraph(new Run(company.ToUpperInvariant())) { FontSize = 12, Foreground = Muted, Margin = new Thickness(0) });
        doc.Blocks.Add(new Paragraph(new Run("GRAND LIVRE")) { FontSize = 20, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 0) });
        doc.Blocks.Add(new Paragraph(new Run(
            // How sales are grouped only means something while they are fed automatically.
            $"Du {g.Du:dd/MM/yyyy} au {g.Au:dd/MM/yyyy} - "
            + (g.CalculAutomatique ? $"ventes {(g.ParVente ? "une par ligne" : "regroupées par jour")}" : "écritures saisies")
            + $" - imprimé le {DateTime.Now:dd/MM/yyyy HH:mm}"))
        { FontSize = 11, Foreground = Muted, Margin = new Thickness(0, 2, 0, 12) });

        if (g.Comptes.Count == 0)
        {
            doc.Blocks.Add(Note("Aucun mouvement sur cette période.", warn: false));
            return doc;
        }

        foreach (var c in g.Comptes)
        {
            doc.Blocks.Add(new Paragraph(new Run($"{c.Numero} — {c.Libelle}"))
            {
                FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 14, 0, 4), KeepWithNext = true,
            });

            var table = new Table { CellSpacing = 0 };
            // N° d'écriture first, as a journal-style grand livre shows it (both lines of an entry share it).
            foreach (var star in new[] { 0.6, 1.2, 1.4, 4.0, 1.6, 1.6, 1.8 })
                table.Columns.Add(new TableColumn { Width = new GridLength(star, GridUnitType.Star) });
            var group = new TableRowGroup();
            table.RowGroups.Add(group);

            var header = new TableRow { Background = Brushes.WhiteSmoke };
            foreach (var (text, right) in new[] { ("N°", false), ("Date", false), ("Pièce", false), ("Libellé", false), ("Débit", true), ("Crédit", true), ("Solde", true) })
                header.Cells.Add(Cell(text, bold: true, right: right));
            group.Rows.Add(header);

            var report = new TableRow();
            report.Cells.Add(Cell(string.Empty));
            report.Cells.Add(Cell(g.Du.ToString("dd/MM/yyyy"), italic: true));
            report.Cells.Add(Cell(string.Empty));
            report.Cells.Add(Cell(c.Table == "resultat" ? "Solde reporté (depuis le 1er janvier)" : "Solde reporté", italic: true));
            report.Cells.Add(Cell(string.Empty));
            report.Cells.Add(Cell(string.Empty));
            report.Cells.Add(Cell(GrandLivreSolde(c.SoldeOuverture), right: true, italic: true));
            group.Rows.Add(report);

            foreach (var l in c.Lignes)
            {
                var row = new TableRow();
                row.Cells.Add(Cell(l.Numero?.ToString() ?? string.Empty));
                row.Cells.Add(Cell(l.Date.ToString("dd/MM/yyyy")));
                row.Cells.Add(Cell(l.Piece ?? string.Empty));
                row.Cells.Add(Cell(l.Libelle));
                row.Cells.Add(Cell(l.Debit > 0 ? Money.FormatPlain(l.Debit) : string.Empty, right: true));
                row.Cells.Add(Cell(l.Credit > 0 ? Money.FormatPlain(l.Credit) : string.Empty, right: true));
                row.Cells.Add(Cell(GrandLivreSolde(l.Solde), right: true));
                group.Rows.Add(row);
            }

            var total = new TableRow { Background = Brushes.WhiteSmoke };
            var label = Cell($"Totaux {c.Numero}", bold: true);
            label.ColumnSpan = 4;
            total.Cells.Add(label);
            total.Cells.Add(Cell(Money.FormatPlain(c.TotalDebit), bold: true, right: true));
            total.Cells.Add(Cell(Money.FormatPlain(c.TotalCredit), bold: true, right: true));
            total.Cells.Add(Cell(GrandLivreSolde(c.SoldeCloture), bold: true, right: true));
            foreach (var cell in total.Cells) { cell.BorderBrush = RuleBrush; cell.BorderThickness = new Thickness(0, 1, 0, 0); }
            group.Rows.Add(total);

            // 41 Clients: each client's own account with their totals (the detail stays on screen).
            if (c.Tiers is { Count: > 0 } tiers)
            {
                var titre = new TableRow();
                var titreCell = Cell($"Détail par client ({tiers.Count})", bold: true);
                titreCell.ColumnSpan = 7;
                titre.Cells.Add(titreCell);
                group.Rows.Add(titre);
                foreach (var t in tiers)
                {
                    var row = new TableRow();
                    row.Cells.Add(Cell(string.Empty));
                    row.Cells.Add(Cell(string.Empty));
                    row.Cells.Add(Cell(t.Numero ?? string.Empty));
                    row.Cells.Add(Cell(t.SoldeOuverture != 0 ? $"{t.Nom} (reporté {GrandLivreSolde(t.SoldeOuverture)})" : t.Nom));
                    row.Cells.Add(Cell(Money.FormatPlain(t.TotalDebit), right: true));
                    row.Cells.Add(Cell(Money.FormatPlain(t.TotalCredit), right: true));
                    row.Cells.Add(Cell(GrandLivreSolde(t.SoldeCloture), right: true));
                    group.Rows.Add(row);
                }
            }

            doc.Blocks.Add(table);
        }

        // Totaux of the whole grand livre, laid out like an account's: solde 0 = it balances.
        var totaux = new Table { CellSpacing = 0, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var star in new[] { 7.2, 1.6, 1.6, 1.8 })
            totaux.Columns.Add(new TableColumn { Width = new GridLength(star, GridUnitType.Star) });
        var totauxGroup = new TableRowGroup();
        totaux.RowGroups.Add(totauxGroup);
        var totauxRow = new TableRow { Background = Brushes.WhiteSmoke };
        totauxRow.Cells.Add(Cell(GrandLivreTotauxLibelle(g), bold: true, right: true));
        totauxRow.Cells.Add(Cell(Money.FormatPlain(g.TotalDebit), bold: true, right: true));
        totauxRow.Cells.Add(Cell(Money.FormatPlain(g.TotalCredit), bold: true, right: true));
        totauxRow.Cells.Add(Cell(GrandLivreSolde(g.TotalDebit - g.TotalCredit), bold: true, right: true));
        foreach (var cell in totauxRow.Cells) { cell.BorderBrush = RuleBrush; cell.BorderThickness = new Thickness(0, 2, 0, 0); }
        totauxGroup.Rows.Add(totauxRow);
        doc.Blocks.Add(totaux);
        return doc;
    }

    /// <summary>"Totaux du grand livre - équilibré", or the écart when débit and crédit differ.</summary>
    public static string GrandLivreTotauxLibelle(GrandLivreResponse g) => g.TotalDebit == g.TotalCredit
        ? "Totaux du grand livre - équilibré"
        : $"Totaux du grand livre - écart {Money.FormatPlain(Math.Abs(g.TotalDebit - g.TotalCredit))}";

    /// <summary>A balance as accountants write it: the amount, then D (débiteur) or C (créditeur).</summary>
    public static string GrandLivreSolde(decimal solde) =>
        solde == 0 ? "0" : $"{Money.FormatPlain(Math.Abs(solde))} {(solde > 0 ? "D" : "C")}";

    private static FlowDocument NewDocument() => new()
    {
        FontFamily = new FontFamily("Segoe UI"),
        FontSize = 12,
    };

    private static void Heading(FlowDocument doc, string title, string company, int annee, bool provisoire)
    {
        doc.Blocks.Add(new Paragraph(new Run(company.ToUpperInvariant()))
        {
            FontSize = 12, Foreground = Muted, Margin = new Thickness(0),
        });
        doc.Blocks.Add(new Paragraph(new Run(title))
        {
            FontSize = 20, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 0),
        });
        doc.Blocks.Add(new Paragraph(new Run(
            $"Exercice {annee}{(provisoire ? " (provisoire)" : " (clôturé)")} — imprimé le {DateTime.Now:dd/MM/yyyy HH:mm}"))
        {
            FontSize = 11, Foreground = Muted, Margin = new Thickness(0, 2, 0, 16),
        });
    }

    private static Paragraph SectionTitle(string text) => new(new Run(text))
    {
        FontSize = 14, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 18, 0, 6),
    };

    /// <summary>A table with N°/Libellé/Saisi/Automatique/Solde columns, for a compte listing.</summary>
    private static Table NewTable(double labelStar = 0, double amountStar = 0)
    {
        var table = new Table { CellSpacing = 0 };
        if (labelStar > 0)
        {
            // The two-column layout used for the Résultat "integration"/"résultats" tables.
            table.Columns.Add(new TableColumn { Width = new GridLength(labelStar, GridUnitType.Star) });
            table.Columns.Add(new TableColumn { Width = new GridLength(amountStar, GridUnitType.Star) });
        }
        else
        {
            table.Columns.Add(new TableColumn { Width = new GridLength(1.5, GridUnitType.Star) });
            table.Columns.Add(new TableColumn { Width = new GridLength(4, GridUnitType.Star) });
            table.Columns.Add(new TableColumn { Width = new GridLength(1.5, GridUnitType.Star) });
            table.Columns.Add(new TableColumn { Width = new GridLength(1.5, GridUnitType.Star) });
            table.Columns.Add(new TableColumn { Width = new GridLength(1.5, GridUnitType.Star) });

            var group = new TableRowGroup();
            var header = new TableRow { Background = Brushes.WhiteSmoke };
            header.Cells.Add(Cell("N° compte", bold: true));
            header.Cells.Add(Cell("Libellé", bold: true));
            header.Cells.Add(Cell("Saisi", bold: true, right: true));
            header.Cells.Add(Cell("Automatique", bold: true, right: true));
            header.Cells.Add(Cell("Solde", bold: true, right: true));
            group.Rows.Add(header);
            table.RowGroups.Add(group);
        }

        if (table.RowGroups.Count == 0) table.RowGroups.Add(new TableRowGroup());
        return table;
    }

    private static void Accounts(Table table, string title, IReadOnlyList<BilanCompteDto> comptes)
    {
        var group = table.RowGroups[0];

        var titleRow = new TableRow();
        var titleCell = Cell(title, bold: true, italic: true);
        titleCell.ColumnSpan = 5;
        titleCell.Padding = new Thickness(4, 8, 4, 2);
        titleRow.Cells.Add(titleCell);
        group.Rows.Add(titleRow);

        foreach (var c in comptes)
        {
            var row = new TableRow();
            row.Cells.Add(Cell(c.NumeroCompte));
            row.Cells.Add(Cell(c.Libelle));
            row.Cells.Add(Cell(Money.Format(c.SoldeManuel), right: true));
            row.Cells.Add(Cell(Money.Format(c.SoldeAuto), right: true));
            row.Cells.Add(Cell(Money.Format(c.Solde), right: true, bold: true));
            group.Rows.Add(row);
        }

        if (comptes.Count == 0)
        {
            var empty = new TableRow();
            var cell = Cell("Aucun compte", italic: true);
            cell.ColumnSpan = 5;
            empty.Cells.Add(cell);
            group.Rows.Add(empty);
        }
    }

    private static void TotalRow(Table table, string label, decimal amount)
    {
        var row = new TableRow { Background = Brushes.WhiteSmoke };
        var labelCell = Cell(label, bold: true);
        labelCell.ColumnSpan = 4;
        labelCell.BorderBrush = RuleBrush;
        labelCell.BorderThickness = new Thickness(0, 1, 0, 0);
        row.Cells.Add(labelCell);
        var amountCell = Cell(Money.Format(amount), bold: true, right: true);
        amountCell.BorderBrush = RuleBrush;
        amountCell.BorderThickness = new Thickness(0, 1, 0, 0);
        row.Cells.Add(amountCell);
        table.RowGroups[0].Rows.Add(row);
    }

    /// <summary>A plain label/amount row, for the Résultat tables that have no compte columns.</summary>
    private static void Row(Table table, string label, decimal amount)
    {
        var row = new TableRow();
        row.Cells.Add(Cell(label));
        row.Cells.Add(Cell(Money.Format(amount), right: true));
        table.RowGroups[0].Rows.Add(row);
    }

    private static TableCell Cell(string text, bool bold = false, bool italic = false, bool right = false)
    {
        var run = new Run(text);
        var paragraph = new Paragraph(run) { Margin = new Thickness(0) };
        if (bold) paragraph.FontWeight = FontWeights.Bold;
        if (italic) paragraph.FontStyle = FontStyles.Italic;
        if (right) paragraph.TextAlignment = TextAlignment.Right;
        return new TableCell(paragraph) { Padding = new Thickness(4, 2, 4, 2) };
    }

    private static Paragraph Note(string text, bool warn) => new(new Run(text))
    {
        FontSize = 13, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 14, 0, 0),
        Foreground = warn ? Warn : Brushes.Black,
    };
}
