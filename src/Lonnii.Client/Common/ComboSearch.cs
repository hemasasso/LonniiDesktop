using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Lonnii.Client.Common;

/// <summary>
/// <c>common:ComboSearch.IsEnabled="True"</c> on a ComboBox: opening the list shows a search box at
/// its top (Theme/Styles.xaml, PART_Search) with the cursor already in it. Typing a few letters
/// keeps only the names containing them - case and accents ignored, so "ko" finds "Koffi" and
/// "Akossi". The first match is selected as you type; Enter confirms and closes, Down goes into
/// the list, Échap closes and puts back the choice the list was opened with.
/// </summary>
public static class ComboSearch
{
    private static readonly CompareInfo Compare = CultureInfo.GetCultureInfo("fr-FR").CompareInfo;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ComboSearch), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox combo) return;
        combo.DropDownOpened -= Opened;
        combo.DropDownClosed -= Closed;
        if (e.NewValue is true)
        {
            combo.DropDownOpened += Opened;
            combo.DropDownClosed += Closed;
        }
    }

    /// <summary>The choice when the list was opened, put back by Échap.</summary>
    private static readonly DependencyProperty OpenedWithProperty = DependencyProperty.RegisterAttached(
        "OpenedWith", typeof(object), typeof(ComboSearch));

    private static TextBox? SearchBox(ComboBox combo) => combo.Template?.FindName("PART_Search", combo) as TextBox;

    private static void Opened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox combo || SearchBox(combo) is not { } box) return;

        if (box.Tag is not ComboBox)
        {
            // Hooked once per template instance.
            box.Tag = combo;
            box.TextChanged += (_, _) => ApplyFilter(combo, box.Text);
            box.PreviewKeyDown += (_, args) => SearchKeyDown(combo, args);
        }

        combo.SetValue(OpenedWithProperty, combo.SelectedItem);
        box.Text = string.Empty;
        combo.Items.Filter = null;
        combo.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            box.Focus();
            Keyboard.Focus(box);
        });
    }

    private static void Closed(object? sender, EventArgs e)
    {
        if (sender is not ComboBox combo) return;
        combo.Items.Filter = null;
        if (SearchBox(combo) is { } box) box.Text = string.Empty;
    }

    private static void ApplyFilter(ComboBox combo, string query)
    {
        query = query.Trim();
        if (query.Length == 0)
        {
            combo.Items.Filter = null;
            return;
        }

        // Go straight to the first name that matches, so the cashier sees it picked while typing.
        // Selected before filtering: hiding the current choice would otherwise clear it.
        var first = combo.Items.SourceCollection.Cast<object>().FirstOrDefault(i => Matches(combo, i, query));
        if (first is not null) combo.SelectedItem = first;

        var selected = combo.SelectedItem;
        combo.Items.Filter = item => ReferenceEquals(item, selected) || Matches(combo, item, query);
    }

    private static bool Matches(ComboBox combo, object item, string query) =>
        Compare.IndexOf(DisplayOf(combo, item), query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private static void SearchKeyDown(ComboBox combo, KeyEventArgs e)
    {
        var query = SearchBox(combo)?.Text.Trim() ?? string.Empty;
        switch (e.Key)
        {
            case Key.Enter:
                var first = combo.Items.Cast<object>().FirstOrDefault(i => query.Length == 0 || Matches(combo, i, query));
                if (first is not null) combo.SelectedItem = first;
                combo.IsDropDownOpen = false;
                combo.Focus();
                e.Handled = true;
                break;

            case Key.Down:
                // Into the list, on the first match, so arrows and Enter carry on from there.
                var target = combo.Items.Cast<object>().FirstOrDefault(i => query.Length == 0 || Matches(combo, i, query))
                             ?? combo.Items.Cast<object>().FirstOrDefault();
                if (target is not null && combo.ItemContainerGenerator.ContainerFromItem(target) is ComboBoxItem container)
                    container.Focus();
                e.Handled = true;
                break;

            case Key.Escape:
                combo.Items.Filter = null;
                combo.SelectedItem = combo.GetValue(OpenedWithProperty);
                combo.IsDropDownOpen = false;
                combo.Focus();
                e.Handled = true;
                break;
        }
    }

    /// <summary>The text a person sees for <paramref name="item"/>.</summary>
    private static string DisplayOf(ComboBox combo, object? item)
    {
        switch (item)
        {
            case null: return string.Empty;
            case string s: return s;
            case ComboBoxItem cbi: return cbi.Content as string ?? cbi.Content?.ToString() ?? string.Empty;
        }

        var path = TextSearch.GetTextPath(combo);
        if (string.IsNullOrEmpty(path)) path = combo.DisplayMemberPath;
        if (!string.IsNullOrEmpty(path) && item.GetType().GetProperty(path) is { } property)
            return property.GetValue(item)?.ToString() ?? string.Empty;

        return item.ToString() ?? string.Empty;
    }
}
