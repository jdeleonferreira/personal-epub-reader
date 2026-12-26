using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace Atril.Pdf;

/// <summary>Writes the text and figures read from a PDF as an EPUB 3 file (with the EPUB 2 contents file too).</summary>
public static class EpubWriter
{
    static readonly XNamespace H = "http://www.w3.org/1999/xhtml", Ops = "http://www.idpf.org/2007/ops", Opf = "http://www.idpf.org/2007/opf",
        Dc = "http://purl.org/dc/elements/1.1/", Ncx = "http://www.daisy.org/z3986/2005/ncx/";

    const string Css = """
        p { margin: 0; text-indent: 1.2em; }
        h1 + p, h2 + p, h3 + p, figure + p, pre + p, .li + p { text-indent: 0; }
        h1, h2, h3 { line-height: 1.25; margin: 1.4em 0 .6em; text-align: left; }
        h1 { font-size: 1.5em; } h2 { font-size: 1.25em; } h3 { font-size: 1.05em; }
        .li { text-indent: -1.2em; margin: .2em 0 .2em 1.6em; }
        .small { font-size: .85em; text-indent: 0; margin: .5em 0; }
        .gap { margin-top: .8em; text-indent: 0; }
        pre { font-size: .8em; line-height: 1.4; white-space: pre-wrap; margin: 1em 0; }
        figure { margin: 1em 0; text-align: center; }
        figure img { max-width: 100%; height: auto; }
        """;

    /// <summary>Text shown for a figure that has no words inside.</summary>
    public static string PlainFigure(int page) => $"Figure, page {page}";

    public static void Write(string path, BookText book, string title, string? author, Pdfium pdf, IReadOnlyDictionary<int, PageLayout> pages, Action<int> progress, CancellationToken ct)
    {
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        Put(zip, "mimetype", "application/epub+zip"u8.ToArray(), CompressionLevel.NoCompression);
        Put(zip, "META-INF/container.xml", new XDocument(new XElement(XName.Get("container", "urn:oasis:names:tc:opendocument:xmlns:container"), new XAttribute("version", "1.0"),
            new XElement(XName.Get("rootfiles", "urn:oasis:names:tc:opendocument:xmlns:container"), new XElement(XName.Get("rootfile", "urn:oasis:names:tc:opendocument:xmlns:container"),
                new XAttribute("full-path", "OEBPS/content.opf"), new XAttribute("media-type", "application/oebps-package+xml"))))));
        Put(zip, "OEBPS/style.css", Encoding.UTF8.GetBytes(Css), CompressionLevel.Optimal);

        var manifest = new List<XElement>();
        void Manifest(string id, string href, string type, string? properties = null) =>
            manifest.Add(new XElement(Opf + "item", new XAttribute("id", id), new XAttribute("href", href), new XAttribute("media-type", type), properties is null ? null : new XAttribute("properties", properties)));

        // The cover is the first page, as it looks
        var first = pages[1];
        var coverJpeg = first.Blocks is [{ Figure: { Jpeg: { } j } f }] && f.Box.Area > first.Width * first.Height * .9 ? j : null;
        var cover = coverJpeg != null ? "img/cover.jpg" : "img/cover.png";
        Put(zip, "OEBPS/" + cover, coverJpeg ?? Png.Encode(pdf.Render(1, 0, 0, first.Width, first.Height, Math.Min(4, 1000 / Math.Max(first.Width, first.Height)))), CompressionLevel.NoCompression);
        Manifest("cover", cover, Mime(cover), "cover-image");

        // Which file each item goes to
        var starts = book.Chapters.Select((c, i) => (c.Target, i)).ToDictionary(x => x.Target, x => x.i);
        var fileOf = new Dictionary<Item, string>();
        var files = new List<(string Name, string Title, List<Item> Items)>();
        foreach (var item in book.Items)
        {
            if (starts.TryGetValue(item, out var c)) files.Add(($"c{c + 1:000}.xhtml", book.Chapters[c].Title, []));
            files[^1].Items.Add(item); fileOf[item] = files[^1].Name;
        }

        var body = book.Items.Where(i => i.Kind == ItemKind.Paragraph).GroupBy(i => i.Size).OrderByDescending(g => g.Sum(i => i.Text.Length)).FirstOrDefault()?.Key ?? 10;
        var drawn = 0;
        foreach (var (name, chapter, items) in files)
        {
            ct.ThrowIfCancellationRequested();
            var content = new List<XElement>();
            var counter = new Dictionary<int, int>();
            foreach (var item in items)
            {
                switch (item.Kind)
                {
                    case ItemKind.PageStart: content.Add(new XElement(H + "div", PageMark(item.Page))); progress(item.Page); break;
                    case ItemKind.Figure:
                        ct.ThrowIfCancellationRequested();
                        var fig = item.Figure!; var page = pages[item.Page];
                        var n = counter[item.Page] = counter.GetValueOrDefault(item.Page) + 1;
                        var src = $"img/p{item.Page}-{n}.{(fig.Jpeg != null ? "jpg" : "png")}";
                        if (fig.Jpeg != null && coverJpeg == fig.Jpeg) src = cover;
                        else
                        {
                            var bytes = fig.Jpeg ?? Png.Encode(pdf.Render(item.Page, fig.Box.Left, page.Height - fig.Box.Top, fig.Box.Width, fig.Box.Height, Math.Min(2.5, 1600 / Math.Max(fig.Box.Width, fig.Box.Height))));
                            Put(zip, "OEBPS/" + src, bytes, CompressionLevel.NoCompression);
                            Manifest($"img{++drawn}", src, Mime(src));
                        }
                        content.Add(new XElement(H + "figure", new XElement(H + "img", new XAttribute("src", src), new XAttribute("alt", fig.Text.Length > 0 ? fig.Text : PlainFigure(item.Page)))));
                        break;
                    case ItemKind.Code: content.Add(new XElement(H + "pre", new XElement(H + "code", item.Code))); break;
                    case ItemKind.Heading:
                        content.Add(new XElement(H + (item.Level <= 1 ? "h1" : item.Level == 2 ? "h2" : "h3"), item.Id is null ? null : new XAttribute("id", item.Id), Styled(item, true)));
                        break;
                    default:
                        var cls = item.Kind == ItemKind.ListItem ? "li" : item.Size < body * .92 ? "small" : null;
                        content.Add(new XElement(H + "p", item.Id is null ? null : new XAttribute("id", item.Id), cls is null ? null : new XAttribute("class", cls),
                            item.Moved ? new XAttribute("data-page", item.Page) : null, Styled(item, false)));
                        break;
                }
            }
            Put(zip, "OEBPS/" + name, Page(chapter, book.Language, content));
            Manifest(name[..^6], name, "application/xhtml+xml");
        }

        // Contents
        var pageFile = files.SelectMany(f => f.Items.SelectMany(i => i.Kind == ItemKind.PageStart ? [i.Page] : i.Content.Where(c => c.Run is null).Select(c => c.Page)).Select(p => (p, f)))
            .ToDictionary(x => x.p, x => x.f);
        string Href(Item i)
        {
            if (i.Kind != ItemKind.PageStart) return $"{fileOf[i]}#{i.Id}";
            var f = pageFile[i.Page];
            return f.Items[0] == i ? f.Name : $"{f.Name}#pg{i.Page}";
        }
        XElement List(IEnumerable<TocEntry> entries) => new(H + "ol", entries.Select(e =>
            new XElement(H + "li", new XElement(H + "a", new XAttribute("href", Href(e.Target)), e.Title), e.Children.Count > 0 ? List(e.Children) : null)));
        var nav = new XElement(H + "nav", new XAttribute(Ops + "type", "toc"), new XElement(H + "h1", title), List(book.Chapters));
        Put(zip, "OEBPS/nav.xhtml", Page(title, book.Language, [nav]));
        Manifest("nav", "nav.xhtml", "application/xhtml+xml", "nav");

        var id = "urn:uuid:" + Guid.NewGuid();
        var order = 0;
        XElement Point(TocEntry e) => new(Ncx + "navPoint", new XAttribute("id", $"n{++order}"), new XAttribute("playOrder", order),
            new XElement(Ncx + "navLabel", new XElement(Ncx + "text", e.Title)), new XElement(Ncx + "content", new XAttribute("src", Href(e.Target))), e.Children.Select(Point));
        Put(zip, "OEBPS/toc.ncx", new XDocument(new XElement(Ncx + "ncx", new XAttribute("version", "2005-1"),
            new XElement(Ncx + "head", new XElement(Ncx + "meta", new XAttribute("name", "dtb:uid"), new XAttribute("content", id))),
            new XElement(Ncx + "docTitle", new XElement(Ncx + "text", title)), new XElement(Ncx + "navMap", book.Chapters.Select(Point)))));
        Manifest("ncx", "toc.ncx", "application/x-dtbncx+xml");
        Manifest("css", "style.css", "text/css");

        Put(zip, "OEBPS/content.opf", new XDocument(new XElement(Opf + "package", new XAttribute("version", "3.0"), new XAttribute("unique-identifier", "uid"),
            new XElement(Opf + "metadata", new XAttribute(XNamespace.Xmlns + "dc", Dc),
                new XElement(Dc + "identifier", new XAttribute("id", "uid"), id), new XElement(Dc + "title", title),
                string.IsNullOrWhiteSpace(author) ? null : new XElement(Dc + "creator", author), new XElement(Dc + "language", book.Language),
                new XElement(Opf + "meta", new XAttribute("property", "dcterms:modified"), DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")),
                new XElement(Opf + "meta", new XAttribute("name", "cover"), new XAttribute("content", "cover"))),
            new XElement(Opf + "manifest", manifest),
            new XElement(Opf + "spine", new XAttribute("toc", "ncx"), files.Select(f => new XElement(Opf + "itemref", new XAttribute("idref", f.Name[..^6])))))));
    }

    static XElement PageMark(int page) => new(H + "span", new XAttribute(Ops + "type", "pagebreak"), new XAttribute("id", $"pg{page}"), new XAttribute("title", page));

    static IEnumerable<object> Styled(Item item, bool heading)
    {
        foreach (var c in item.Content)
        {
            if (c.Run is null) { yield return PageMark(c.Page); continue; }
            object o = c.Run.Text;
            if (c.Run.Mono) o = new XElement(H + "code", o);
            if (c.Run.Italic) o = new XElement(H + "i", o);
            if (c.Run.Bold && !heading) o = new XElement(H + "b", o);
            yield return o;
        }
    }

    static XDocument Page(string title, string language, IEnumerable<XElement> content) => new(new XDocumentType("html", null, null, null),
        new XElement(H + "html", new XAttribute(XNamespace.Xmlns + "epub", Ops), new XAttribute(XNamespace.Xml + "lang", language),
            new XElement(H + "head", new XElement(H + "title", title), new XElement(H + "link", new XAttribute("rel", "stylesheet"), new XAttribute("type", "text/css"), new XAttribute("href", "style.css"))),
            new XElement(H + "body", content)));

    static string Mime(string name) => name.EndsWith(".jpg") ? "image/jpeg" : "image/png";

    static void Put(ZipArchive zip, string name, XDocument doc)
    {
        using var ms = new MemoryStream();
        using (var w = System.Xml.XmlWriter.Create(ms, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false })) doc.Save(w);
        Put(zip, name, ms.ToArray(), CompressionLevel.Optimal);
    }

    static void Put(ZipArchive zip, string name, byte[] bytes, CompressionLevel level)
    {
        using var s = zip.CreateEntry(name, level).Open();
        s.Write(bytes);
    }
}
