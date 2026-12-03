using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Lonnii.Client.Common;

/// <summary>
/// Wraps a document's paginator to write "label - page X / N" at the foot of every page: a long statement
/// (the grand livre runs to many pages) handed to an accountant needs its pages numbered. Drawn inside the
/// document's bottom padding, so it never covers the content.
/// </summary>
public sealed class FooterPaginator(DocumentPaginator inner, string label) : DocumentPaginator
{
    private static readonly Typeface Face = new("Segoe UI");

    public override DocumentPage GetPage(int pageNumber)
    {
        var page = inner.GetPage(pageNumber);
        if (!inner.IsPageCountValid) inner.ComputePageCount();

        var visual = new ContainerVisual();
        visual.Children.Add(page.Visual);

        var footer = new DrawingVisual();
        using (var dc = footer.RenderOpen())
        {
            var text = new FormattedText($"{label} - page {pageNumber + 1} / {inner.PageCount}",
                CultureInfo.GetCultureInfo("fr-FR"), FlowDirection.LeftToRight, Face, 9, Brushes.DimGray, 1.0);
            dc.DrawText(text, new Point(page.Size.Width - 36 - text.Width, page.Size.Height - 26));
        }
        visual.Children.Add(footer);

        return new DocumentPage(visual, page.Size, page.BleedBox, page.ContentBox);
    }

    public override bool IsPageCountValid => inner.IsPageCountValid;
    public override int PageCount => inner.PageCount;
    public override Size PageSize { get => inner.PageSize; set => inner.PageSize = value; }
    public override IDocumentPaginatorSource Source => inner.Source;
    public override void ComputePageCount() => inner.ComputePageCount();
}
