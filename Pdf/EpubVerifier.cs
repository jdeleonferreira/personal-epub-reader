using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Atril.Pdf;

/// <param name="Blocking">The file is unusable: it can't be added to the library even if the user wants to.</param>
public sealed record Check(string Name, bool Ok, string Detail, bool Blocking = false);

/// <summary>Kinds of PDF that don't become a good EPUB even if no letter is lost.</summary>
/// <param name="Scanned">Pages that are only an image.</param>
/// <param name="Ocr">Scanned pages with automatically recognized text.</param>
/// <param name="Math">Letters and signs in formulas.</param>
public sealed record Risks(int Scanned, int Ocr, int Math);

/// <summary>
/// Checks a finished EPUB against the PDF it came from. It knows nothing about how the conversion went: it reads the
/// EPUB again from disk, and the PDF with a different engine (PDFium) than the one the converter takes the text from.
/// The PDF is only deleted when every check passes.
/// </summary>
public static class EpubVerifier
{
    static readonly XNamespace H = "http://www.w3.org/1999/xhtml", Ops = "http://www.idpf.org/2007/ops", Opf = "http://www.idpf.org/2007/opf";

    /// <param name="removed">Page numbers and running headers the converter left out on purpose, per page.</param>
    public static List<Check> Verify(string epub, Pdfium pdf, IReadOnlyDictionary<int, string> removed, Risks risks, Action<int> progress, CancellationToken ct)
    {
        var checks = new List<Check>();
        Book book;
        try { book = Open(epub); }
        catch (Exception e) when (e is InvalidDataException or XmlException or ConvertException or IOException)
        {
            checks.Add(new("The EPUB is valid", false, e.Message, true));
            return checks;
        }
        checks.Add(new("The EPUB is valid", true, $"{book.Files} files read back without errors"));

        // Pages
        var n = pdf.PageCount;
        var pagesOk = book.Marks.SequenceEqual(Enumerable.Range(1, n));
        checks.Add(new("Every page is there", pagesOk, pagesOk ? $"{n} of {n} pages, in order" : $"the PDF has {n} pages and the EPUB has {book.Marks.Distinct().Count()}", !pagesOk));
        if (!pagesOk) return checks;

        // Text, compared page by page
        long letters = 0, same = 0, dropped = 0, words = 0, sameWords = 0, odd = 0;
        var bad = new List<int>(); var lostScans = new List<int>(); var broken = new List<int>(); var nonsense = new List<int>();
        for (var p = 1; p <= n; p++)
        {
            ct.ThrowIfCancellationRequested();
            var original = pdf.PageText(p);
            var left = removed.GetValueOrDefault(p, "");
            var mine = book.Text.GetValueOrDefault(p, "") + "\n" + left;
            var a = TextStats.Letters(original); var b = TextStats.Letters(mine);
            int total = a.Values.Sum(), shared = TextStats.Shared(a, b);
            letters += total; same += shared; dropped += TextStats.Letters(left).Values.Sum();
            if (total >= 100 && shared < total * .92 || total is >= 20 and < 100 && shared < total * .7) bad.Add(p);
            var wa = Count(original); var wb = Count(mine);
            words += wa.Values.Sum(); sameWords += TextStats.Shared(wa, wb);
            if (book.Fragments.GetValueOrDefault(p) >= 6) broken.Add(p);
            // Text made of loose signs: a font of this page says the wrong letters
            var tokens = mine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(t => t.Any(c => c is not ('.' or '·' or '_' or '-' or '…' or '•' or '|'))).ToList();
            if (tokens.Count >= 40 && tokens.Count(t => !t.Any(char.IsLetterOrDigit)) > tokens.Count * .3) nonsense.Add(p);
            odd += mine.Count(c => c is '\uFFFD' or >= '\uE000' and <= '\uF8FF');
            if (total < 5 && !book.PagesWithImage.Contains(p) && HasInk(pdf, p)) lostScans.Add(p);
            progress(p);
        }
        double share = letters == 0 ? 1 : (double)same / letters, wordShare = words == 0 ? 1 : (double)sameWords / words;
        var textOk = share >= .985 && wordShare >= .95 && bad.Count <= n / 200 && dropped <= Math.Max(200, letters * .08);
        checks.Add(new("The text matches the PDF", textOk,
            $"{Percent(share)} of the letters and {Percent(wordShare)} of the words" + (bad.Count > 0 ? $"; text missing on page{(bad.Count > 1 ? "s" : "")} {List(bad)}" : "")
            + (dropped > Math.Max(200, letters * .08) ? "; too much text was taken for page headers" : "")));

        // Readable text
        var all = string.Join(' ', book.Text.OrderBy(t => t.Key).Select(t => t.Value));
        var enough = letters >= Math.Min(200, n * 20);
        var oddShare = letters == 0 ? 0 : (double)odd / letters;
        var garbled = TextStats.LooksGarbled(all);
        var signs = nonsense.Count > n / 200;
        checks.Add(new("The text can be read", enough && oddShare < .01 && !garbled && !signs,
            !enough ? "the PDF has almost no text" : garbled || oddShare >= .01 ? "the PDF's fonts give the wrong letters, so the text comes out as nonsense" : signs ? $"the fonts give the wrong letters on page{(nonsense.Count > 1 ? "s" : "")} {List(nonsense)}" : $"{letters.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} letters"));

        // Formulas and complicated layouts: every letter may be there and still make no sense
        var formulas = risks.Math > Math.Max(60, letters * .012);
        var messy = broken.Count > Math.Max(1, n * .03);
        checks.Add(new("The layout is kept", !formulas && !messy, formulas ? "the book has many formulas, and they lose their shape in an EPUB"
            : messy ? $"the text comes out in loose pieces on page{(broken.Count > 1 ? "s" : "")} {List(broken)}" : "paragraphs in one piece"));

        var scans = risks.Scanned > Math.Max(3, n * .3) || risks.Ocr > n * .1;
        if (scans) checks.Add(new("Not a scan", false, risks.Ocr > n * .1
            ? "the pages are scanned images with automatically recognized text, which may have mistakes that can't be checked"
            : $"{risks.Scanned} of {n} pages are images without text"));

        // Images
        checks.Add(new("The images are complete", book.BadImages.Count == 0 && lostScans.Count == 0,
            book.BadImages.Count > 0 ? $"can't be opened: {string.Join(", ", book.BadImages.Take(3))}" : lostScans.Count > 0 ? $"nothing was kept from page{(lostScans.Count > 1 ? "s" : "")} {List(lostScans)}"
            : book.Images == 0 ? "the book has no images" : $"{book.Images} image{(book.Images == 1 ? "" : "s")}"));

        // Chapters
        var empty = book.Chapters.Where(c => !c.HasContent).Select(c => c.Title).ToList();
        var chaptersOk = book.Chapters.Count >= (n > 60 ? 2 : 1) && empty.Count <= book.Chapters.Count / 4;
        checks.Add(new("The contents work", chaptersOk, book.Chapters.Count == 0 ? "no chapters" : empty.Count > book.Chapters.Count / 4 ? $"{empty.Count} chapters are empty"
            : $"{book.Chapters.Count} chapter{(book.Chapters.Count == 1 ? "" : "s")}, {book.Links} links checked"));
        return checks;
    }

    static string Percent(double v) => (Math.Floor(v * 1000) / 10).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "%";
    static string List(List<int> pages) => string.Join(", ", pages.Take(8)) + (pages.Count > 8 ? $"… ({pages.Count} in total)" : "");

    static Dictionary<string, int> Count(string text)
    {
        var d = new Dictionary<string, int>();
        foreach (var w in TextStats.Words(text)) if (w.Length >= 4) d[w] = d.GetValueOrDefault(w) + 1;
        return d;
    }

    /// <summary>Whether something is drawn on a page (blank pages are fine without content).</summary>
    static bool HasInk(Pdfium pdf, int page)
    {
        var (w, h) = pdf.PageSize(page);
        var img = pdf.Render(page, 0, 0, w, h, 200 / Math.Max(w, h));
        // Compared with the most common color, so a plain colored page counts as blank
        var colors = new Dictionary<int, int>();
        for (var i = 0; i < img.Pixels.Length; i += 3)
        {
            var c = img.Pixels[i] >> 4 << 8 | img.Pixels[i + 1] >> 4 << 4 | img.Pixels[i + 2] >> 4;
            colors[c] = colors.GetValueOrDefault(c) + 1;
        }
        return colors.Values.Max() < img.Width * img.Height * .985;
    }

    // ---------- Reading the EPUB ----------

    sealed class Book
    {
        public int Files, Images, Links;
        public List<int> Marks = [];
        public Dictionary<int, string> Text = [];
        public HashSet<int> PagesWithImage = [];
        /// <summary>Paragraphs of very few letters that aren't a sentence, per page.</summary>
        public Dictionary<int, int> Fragments = [];
        public List<string> BadImages = [];
        public List<(string Title, bool HasContent)> Chapters = [];
    }

    static Book Open(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var book = new Book { Files = zip.Entries.Count };
        if (zip.Entries.Count == 0 || zip.Entries[0].FullName != "mimetype" || zip.Entries[0].CompressedLength != zip.Entries[0].Length || System.Text.Encoding.ASCII.GetString(Bytes(zip, "mimetype")) != "application/epub+zip")
            throw new ConvertException("it isn't marked as an EPUB");
        foreach (var e in zip.Entries) { using var s = e.Open(); s.CopyTo(Stream.Null); } // reads everything, which also checks the CRC

        var container = Xml(zip, "META-INF/container.xml");
        var opfPath = container.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value ?? throw new ConvertException("it doesn't say where the book is");
        var opf = Xml(zip, opfPath);
        var dir = opfPath[..(opfPath.LastIndexOf('/') + 1)];
        if (string.IsNullOrWhiteSpace(opf.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value)) throw new ConvertException("it has no title");
        var items = opf.Descendants(Opf + "item").ToDictionary(e => e.Attribute("id")!.Value, e => (Href: e.Attribute("href")!.Value, Type: e.Attribute("media-type")!.Value, Properties: e.Attribute("properties")?.Value));
        foreach (var i in items.Values) if (zip.GetEntry(dir + i.Href) is null) throw new ConvertException($"{i.Href} is missing");
        foreach (var i in items.Values.Where(i => i.Type.StartsWith("image/")))
        {
            book.Images++;
            if (Png.Size(Bytes(zip, dir + i.Href)) is not { Width: > 0, Height: > 0 }) book.BadImages.Add(i.Href);
        }
        if (items.Values.Any(i => i.Properties == "cover-image")) book.Images--; // counted apart from the book's own images

        var spine = opf.Descendants(Opf + "itemref").Select(e => items.TryGetValue(e.Attribute("idref")!.Value, out var i) ? i.Href : throw new ConvertException("the reading order names a missing file")).ToList();
        if (spine.Count == 0) throw new ConvertException("it has nothing to read");
        var ids = new Dictionary<string, HashSet<string>>(); var full = new HashSet<string>();
        var texts = new Dictionary<int, System.Text.StringBuilder>();
        var current = 0;
        foreach (var href in spine)
        {
            var doc = Xml(zip, dir + href);
            var body = doc.Root?.Element(H + "body") ?? throw new ConvertException($"{href} has no content");
            var list = doc.Descendants().Attributes("id").Select(a => a.Value).ToList();
            ids[href] = [.. list];
            if (ids[href].Count != list.Count) throw new ConvertException($"{href} repeats an internal name");
            foreach (var img in body.Descendants(H + "img"))
                if (!items.Values.Any(i => i.Href == img.Attribute("src")?.Value && i.Type.StartsWith("image/"))) throw new ConvertException($"{href} shows an image that isn't in the book");
            var before = texts.Values.Sum(t => t.Length);
            Walk(body, null);
            if (body.Descendants(H + "img").Any() || texts.Values.Sum(t => t.Length) - before > 3) full.Add(href);
        }

        void Walk(XElement e, int? moved)
        {
            if (e.Attribute(Ops + "type")?.Value == "pagebreak") { current = int.Parse(e.Attribute("title")!.Value); book.Marks.Add(current); return; }
            if (int.TryParse(e.Attribute("data-page")?.Value, out var other)) moved = other;
            if (e.Name == H + "img")
            {
                book.PagesWithImage.Add(moved ?? current);
                if (e.Attribute("alt")?.Value is { } alt && alt != EpubWriter.PlainFigure(moved ?? current)) Add(moved ?? current, alt + "\n");
                return;
            }
            if (e.Name == H + "p" && e.Attribute("class")?.Value != "li" && e.Value.Trim() is { Length: > 0 and < 10 } bit && !".!?…:;”»\"".Contains(bit[^1]) && bit[0] != '—' && !bit.All(char.IsDigit))
                book.Fragments[moved ?? current] = book.Fragments.GetValueOrDefault(moved ?? current) + 1;
            foreach (var node in e.Nodes())
                if (node is XElement child) Walk(child, moved); else if (node is XText t) Add(moved ?? current, t.Value);
            if (e.Name.LocalName is "p" or "h1" or "h2" or "h3" or "pre" or "div") Add(moved ?? current, "\n");
        }
        void Add(int page, string s) { if (!texts.TryGetValue(page, out var b)) texts[page] = b = new(); b.Append(s); }
        book.Text = texts.ToDictionary(t => t.Key, t => t.Value.ToString());

        // Contents: every link must lead somewhere
        var nav = items.Values.FirstOrDefault(i => i.Properties == "nav").Href ?? throw new ConvertException("it has no table of contents");
        var toc = Xml(zip, dir + nav).Descendants(H + "nav").FirstOrDefault() ?? throw new ConvertException("it has no table of contents");
        foreach (var a in toc.Descendants(H + "a"))
        {
            var parts = a.Attribute("href")!.Value.Split('#');
            if (!ids.TryGetValue(parts[0], out var names) || parts.Length > 1 && !names.Contains(parts[1])) throw new ConvertException($"the contents entry “{a.Value}” leads nowhere");
            book.Links++;
        }
        book.Chapters = toc.Element(H + "ol")?.Elements(H + "li").Select(li => li.Element(H + "a")!).Select(a => (a.Value, full.Contains(a.Attribute("href")!.Value.Split('#')[0]))).ToList() ?? [];
        return book;
    }

    static byte[] Bytes(ZipArchive zip, string name)
    {
        using var s = (zip.GetEntry(name) ?? throw new ConvertException($"{name} is missing")).Open();
        using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
    }

    static XDocument Xml(ZipArchive zip, string name)
    {
        using var s = new MemoryStream(Bytes(zip, name));
        using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        return XDocument.Load(r, LoadOptions.PreserveWhitespace);
    }
}
