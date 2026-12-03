using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Parametres;

/// <summary>
/// "Quel type d'activité ?" - asked once of a new espace's admin when it is first opened, and
/// reopened from Configuration → Type d'activité. One card per type; Services adds its
/// "Gérer aussi un stock" switch. The choice only shapes what the app shows and suggests.
/// </summary>
public sealed class ActivityTypeDialog : Window
{
    private sealed record Choice(string Type, string Icon, string Title, string Description);

    private static readonly Choice[] Choices =
    [
        new(ActivityTypes.Commerce, "🛒", "Ventes régulières",
            "Boutique, supermarché, quincaillerie… Stock, ventes et factures comme aujourd'hui."),
        new(ActivityTypes.Services, "✂", "Services",
            "Salon, garage, pressing, atelier, imprimerie… Vous vendez des prestations, sans gestion de stock."),
        new(ActivityTypes.Cave, "📦", "Cave",
            "Dépôt de boissons : achat et revente en caisses, en ½, ¼ et ¾ de caisse."),
        new(ActivityTypes.DebitBoisson, "🍺", "Débit de boisson",
            "Maquis, bar : achat en caisses, vente à la bouteille. Serveurs, emballages et consigne."),
        new(ActivityTypes.Pharmacie, "💊", "Pharmacie",
            "Un préparateur crée la facture, la caisse encaisse. Stock toujours suivi."),
    ];

    private readonly AppSession _session;
    private readonly Dictionary<string, Border> _cards = [];
    private readonly CheckBox _stock = new()
    {
        Content = "Gérer aussi un stock (produits vendus en plus des prestations)",
        Margin = new Thickness(0, 10, 0, 0),
    };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button _save = new() { Content = "Enregistrer", MinWidth = 120 };
    private string _selected;

    /// <summary>Shows the dialog; true when a choice was saved (the session already holds it).</summary>
    public static bool Show(Window? owner, AppSession session, bool firstTime)
    {
        var dialog = new ActivityTypeDialog(owner, session, firstTime);
        return dialog.ShowDialog() == true;
    }

    private ActivityTypeDialog(Window? owner, AppSession session, bool firstTime)
    {
        Owner = owner;
        _session = session;
        var groupe = session.Groupe;
        _selected = ActivityTypes.Normalize(groupe?.ActivityType);
        _stock.IsChecked = groupe?.ServicesStock == true;

        Title = "Type d'activité";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Surface");

        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(Text(firstTime ? "Quel type d'activité avez-vous ?" : "Type d'activité", 18, "TextPrimary", FontWeights.SemiBold));
        var intro = Text(
            (firstTime ? $"Bienvenue dans « {groupe?.Nom} ». " : "")
            + "Lonnii adapte ses écrans à votre activité. Rien n'est perdu : vous pourrez changer à tout moment "
            + "dans Administration → Configuration.", 12.5, "TextSecondary");
        intro.Margin = new Thickness(0, 4, 0, 14);
        root.Children.Add(intro);

        foreach (var choice in Choices)
        {
            var card = Card(choice);
            _cards[choice.Type] = card;
            root.Children.Add(card);
            if (choice.Type == ActivityTypes.Services)
            {
                _stock.Margin = new Thickness(48, -2, 0, 8);
                root.Children.Add(_stock);
            }
        }

        _error.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        root.Children.Add(_error);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = false };
        _save.SetResourceReference(StyleProperty, "PrimaryButton");
        _save.IsDefault = true;
        _save.Click += async (_, _) => await SaveAsync();
        DockPanel.SetDock(_save, Dock.Right);
        footer.Children.Add(_save);
        var later = new Button
        {
            // First time: closing keeps Ventes régulières and the question comes back next time.
            Content = firstTime ? "Plus tard" : "Annuler",
            IsCancel = true,
            MinWidth = 100,
            Margin = new Thickness(0, 0, 8, 0),
        };
        later.SetResourceReference(StyleProperty, "SecondaryButton");
        DockPanel.SetDock(later, Dock.Right);
        footer.Children.Add(later);
        root.Children.Add(footer);

        Content = root;
        Refresh();
    }

    private Border Card(Choice choice)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = Text(choice.Icon, 22, "TextPrimary");
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Text(choice.Title, 14, "TextPrimary", FontWeights.SemiBold));
        texts.Children.Add(Text(choice.Description, 12, "TextSecondary"));
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var card = new Border
        {
            Child = grid,
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.5),
            Cursor = Cursors.Hand,
            Tag = choice.Type,
        };
        card.MouseLeftButtonUp += (_, _) =>
        {
            _selected = choice.Type;
            Refresh();
        };
        return card;
    }

    private void Refresh()
    {
        foreach (var (type, card) in _cards)
        {
            var on = type == _selected;
            card.SetResourceReference(Border.BorderBrushProperty, on ? "Accent" : "Border");
            card.SetResourceReference(Border.BackgroundProperty, on ? "AccentLight" : "SurfaceAlt");
        }
        _stock.Visibility = _selected == ActivityTypes.Services ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task SaveAsync()
    {
        // Changing a type already chosen: the admin confirms with their password (the server checks it).
        var groupe = _session.Groupe;
        string? password = null;
        if (groupe?.ActivityTypeChosen == true
            && (ActivityTypes.Normalize(groupe.ActivityType) != _selected || groupe.ServicesStock != (_stock.IsChecked == true)))
        {
            password = Lonnii.Client.Common.PasswordPromptDialog.Show(this, "Changer le type d'activité",
                $"Passer à « {ActivityTypes.DisplayName(_selected)} » change les menus et les écrans de tout l'espace.\n" +
                "Entrez votre mot de passe d'administrateur pour confirmer.");
            if (password is null) return;
        }

        _save.IsEnabled = false;
        _error.Text = "";
        try
        {
            var updated = await _session.Api.UpdateActivityTypeAsync(_selected, _stock.IsChecked == true, password);
            _session.ApplyGroupeChange(updated);
            // Switching to or from Services can rename the Serveur field (Prestataire).
            try { _session.ApplyReceiptSettingsChange(await _session.Api.GetReceiptSettingsAsync()); }
            catch (ApiException) { /* the next workspace entry reads them again */ }
            // The menu depends on it (Services without stock has no Gestion de Stock).
            await _session.RefreshAsync();
            DialogResult = true;
        }
        catch (Exception ex) when (ex is ApiException or System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            _error.Text = ex is ApiException api ? api.Message : "Le serveur de la boutique ne répond pas. Réessayez.";
            _save.IsEnabled = true;
        }
    }

    private static TextBlock Text(string text, double size, string brush, FontWeight? weight = null)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        if (weight is { } w) block.FontWeight = w;
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }
}
