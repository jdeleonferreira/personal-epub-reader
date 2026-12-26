using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Outline;

namespace Atril.Pdf;

public sealed class ConvertException(string message) : Exception(message);

/// <summary>A rectangle in points, measured from the bottom left corner of the displayed page.</summary>
public readonly record struct Box(double Left, double Bottom, double Right, double Top)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);
    public Box Union(Box o) => new(Math.Min(Left, o.Left), Math.Min(Bottom, o.Bottom), Math.Max(Right, o.Right), Math.Max(Top, o.Top));
    public Box Grow(double d) => new(Left - d, Bottom - d, Right + d, Top + d);
    public bool Touches(Box o) => Left <= o.Right && o.Left <= Right && Bottom <= o.Top && o.Bottom <= Top;
    public bool Holds(double x, double y) => x >= Left && x <= Right && y >= Bottom && y <= Top;
    public Box Clip(double w, double h) => new(Math.Clamp(Left, 0, w), Math.Clamp(Bottom, 0, h), Math.Clamp(Right, 0, w), Math.Clamp(Top, 0, h));
    public static Box From(PdfRectangle r) => new(
        Math.Min(Math.Min(r.TopLeft.X, r.BottomLeft.X), Math.Min(r.TopRight.X, r.BottomRight.X)), Math.Min(Math.Min(r.TopLeft.Y, r.BottomLeft.Y), Math.Min(r.TopRight.Y, r.BottomRight.Y)),
        Math.Max(Math.Max(r.TopLeft.X, r.BottomLeft.X), Math.Max(r.TopRight.X, r.BottomRight.X)), Math.Max(Math.Max(r.TopLeft.Y, r.BottomLeft.Y), Math.Max(r.TopRight.Y, r.BottomRight.Y)));
}

/// <summary>A stretch of text with one style.</summary>
public sealed record Run(string Text, bool Bold, bool Italic, bool Mono);

public sealed class Word
{
    public required string Text { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    /// <summary>Written with a fixed width font, like program listings.</summary>
    public bool Mono { get; init; }
    public double Left { get; init; }
    public double Right { get; init; }
}

public sealed class Line
{
    public required List<Word> Words { get; init; }
    public required Box Box { get; init; }
    /// <summary>Most common letter size of the line, in points.</summary>
    public required double Size { get; init; }
    public string Text => string.Join(' ', Words.Select(w => w.Text));
    public bool Mono => Words.All(w => w.Mono);
    public bool Bold => Words.All(w => w.Bold);
}

/// <summary>Piece of a page in reading order: text lines, or a figure (drawing, photo or table) kept as an image.</summary>
public sealed class Block
{
    public List<Line> Lines { get; init; } = [];
    public Box Box { get; init; }
    public Figure? Figure { get; init; }
}

/// <param name="Text">Words inside the figure, so they can still be searched.</param>
/// <param name="Jpeg">The original photo when the figure is exactly one JPEG; otherwise the area is drawn.</param>
public sealed record Figure(Box Box, string Text, byte[]? Jpeg);

public sealed class PageLayout
{
    public required int Number { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required List<Block> Blocks { get; init; }
    /// <summary>The page has something drawn but no text (a scan, a full page photo).</summary>
    public bool ImageOnly { get; init; }
    /// <summary>A scan with an invisible text layer added by a text recognition (OCR) program.</summary>
    public bool Ocr { get; init; }
    /// <summary>Letters and signs of formulas, outside figures.</summary>
    public int Math { get; init; }
    /// <summary>Identifies the image that fills the page behind the text, if there's one.</summary>
    public string? Background { get; init; }
}

public sealed record Bookmark(string Title, int Page, List<Bookmark> Children);

/// <summary>Reads a PDF page by page and separates text blocks, in reading order, from figures.</summary>
public sealed partial class PdfLayout
{
    // Width of each character in each font, to find out which fonts have a fixed width
    readonly Dictionary<string, Dictionary<string, double>> widths = [];
    HashSet<string> mono = [];
    // Letters whose accent is drawn apart (´ + ı): the letter with its accent
    readonly Dictionary<Letter, string> accented = new(ReferenceEqualityComparer.Instance);

    public static List<PageLayout> ReadAll(PdfDocument pdf, Action<int> progress, CancellationToken ct)
    {
        var reader = new PdfLayout();
        // Which fonts have a fixed width must be known before looking at the pages: a sample of them is enough
        var step = Math.Max(1, pdf.NumberOfPages / 40);
        for (var p = 1; p <= pdf.NumberOfPages; p += step)
        {
            ct.ThrowIfCancellationRequested();
            try { reader.MeasureFonts(pdf.GetPage(p).Letters); }
            catch (Exception e) when (e is not OutOfMemoryException) { } // the main loop below reports it
        }
        reader.mono = reader.widths.Where(f => IsFixedWidth(f.Key, f.Value)).Select(f => f.Key).ToHashSet();
        var pages = new List<PageLayout>();
        for (var p = 1; p <= pdf.NumberOfPages; p++)
        {
            ct.ThrowIfCancellationRequested();
            progress(p);
            try { pages.Add(reader.Read(pdf.GetPage(p))); }
            catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException)) { throw new ConvertException($"Page {p} can't be read: {e.Message}"); }
        }
        return pages;
    }

    void MeasureFonts(IEnumerable<Letter> letters)
    {
        foreach (var l in letters)
        {
            if (l.PointSize <= 0 || l.Value is not { Length: 1 } || char.IsWhiteSpace(l.Value[0])) continue;
            if (!widths.TryGetValue(FontOf(l), out var w)) widths[FontOf(l)] = w = [];
            w[l.Value] = Math.Abs(l.EndBaseLine.X - l.StartBaseLine.X) / l.PointSize;
        }
    }

    static bool IsFixedWidth(string name, Dictionary<string, double> w)
    {
        if (MonoFont().IsMatch(name)) return true;
        bool Has(string some) => some.Any(c => w.ContainsKey(c.ToString()));
        if (w.Count < 8 || !Has("il.,;:1!'") || !Has("mwMWoen")) return false;
        // Some odd sign may be wider (icons, other alphabets)
        var usual = w.Values.Order().ElementAt(w.Count / 2);
        return w.Values.Count(v => Math.Abs(v - usual) < .02) >= w.Count * .9;
    }

    public static List<Bookmark> Bookmarks(PdfDocument pdf)
    {
        try
        {
            if (!pdf.TryGetBookmarks(out var b)) return [];
            List<Bookmark> Map(IReadOnlyList<BookmarkNode> nodes) => nodes.SelectMany(n =>
            {
                var children = Map(n.Children);
                var title = Clean(n.Title).Trim();
                return n is DocumentBookmarkNode d && title.Length > 0 && d.PageNumber >= 1 && d.PageNumber <= pdf.NumberOfPages
                    ? [new Bookmark(title, d.PageNumber, children)] : children;
            }).ToList();
            return Map(b.Roots);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return []; } // broken outlines are common: go on without them
    }

    PageLayout Read(Page page)
    {
        double w = page.Width, h = page.Height;
        var visible = new Box(0, 0, w, h);
        var letters = DuplicateOverlappingTextProcessor.Get(page.Letters)
            .Where(l => !string.IsNullOrEmpty(l.Value))
            .Where(l => { var c = Center(l); return visible.Holds(c.X, c.Y); })
            .ToList();
        PutAccents(letters);
        var written = letters.Count(l => !string.IsNullOrWhiteSpace(l.Value));

        var figures = FindFigures(page, letters, w, h, out var background);
        if (written < 5)
        {
            var draws = background != null || figures.Count > 0;
            // The whole page as one image, unless there's nothing on it
            var only = new List<Block>();
            if (draws) only.Add(new Block { Box = visible, Figure = new Figure(visible, Text(letters), SingleJpeg(page, visible)) });
            else if (written > 0) only.AddRange(TextBlocks(letters));
            return new PageLayout { Number = page.Number, Width = w, Height = h, Blocks = only, ImageOnly = draws };
        }

        var blocks = new List<Block>();
        var free = new List<Letter>();
        var inside = figures.ToDictionary(f => f, _ => new List<Letter>());
        foreach (var l in letters)
        {
            var c = Center(l);
            var f = figures.FindIndex(b => b.Holds(c.X, c.Y));
            if (f < 0) free.Add(l); else inside[figures[f]].Add(l);
        }
        // Tables without lines and program listings go first: their rows make sense only as a whole
        var rows = Rows(free);
        foreach (var t in LooseTables(rows))
        {
            var box = t.Select(l => Box.From(l.BoundingBox)).Aggregate((a, b) => a.Union(b)).Grow(2).Clip(w, h);
            if (figures.Any(f => f.Touches(box))) continue;
            figures.Add(box); inside[box] = free.Where(l => { var c = Center(l); return box.Holds(c.X, c.Y); }).ToList();
            free.RemoveAll(l => { var c = Center(l); return box.Holds(c.X, c.Y); });
        }
        var code = CodeBlocks(Rows(free));
        var used = code.SelectMany(c => c.Letters).ToHashSet<Letter>(ReferenceEqualityComparer.Instance);
        blocks.AddRange(TextBlocks(free.Where(l => !used.Contains(l)).ToList()));
        foreach (var (block, _) in code.OrderByDescending(c => c.Block.Box.Top)) Insert(blocks, block);
        // Each figure goes before the first text block that is below it in the same column
        foreach (var f in figures.OrderByDescending(f => f.Top))
        {
            Insert(blocks, new Block { Box = f, Figure = new Figure(f, Text(inside[f]), SingleJpeg(page, f)) });
        }
        var invisible = letters.Count(l => l.RenderingMode is TextRenderingMode.Neither or TextRenderingMode.NeitherClip);
        return new PageLayout { Number = page.Number, Width = w, Height = h, Blocks = blocks, Ocr = background != null && invisible > letters.Count / 2, Background = background,
            Math = free.Count(l => MathFont().IsMatch(FontOf(l)) && l.Value is not ("•" or "·" or "∗" or "*" or "©")) };
    }

    /// <summary>Puts a figure or listing before the first text that is below it in the same column.</summary>
    static void Insert(List<Block> blocks, Block block)
    {
        var at = blocks.FindIndex(b => b.Figure is null && b.Box.Top <= block.Box.Bottom + 3 && b.Box.Left < block.Box.Right && b.Box.Right > block.Box.Left);
        if (at < 0) blocks.Add(block); else blocks.Insert(at, block);
    }

    // ---------- Rows: letters at the same height, from side to side of the page ----------

    static List<List<Letter>> Rows(List<Letter> letters)
    {
        var rows = new List<List<Letter>>();
        foreach (var l in letters.Where(l => !string.IsNullOrWhiteSpace(l.Value) && l.TextOrientation == TextOrientation.Horizontal).OrderByDescending(l => l.StartBaseLine.Y))
            if (rows.Count > 0 && Math.Abs(rows[^1][0].StartBaseLine.Y - l.StartBaseLine.Y) < 1.5) rows[^1].Add(l); else rows.Add([l]);
        foreach (var r in rows) r.Sort((a, b) => a.StartBaseLine.X.CompareTo(b.StartBaseLine.X));
        return rows;
    }

    /// <summary>Three or more rows in a row, each with three or more short pieces far apart: a table without lines.</summary>
    static IEnumerable<List<Letter>> LooseTables(List<List<Letter>> rows)
    {
        var table = new List<List<Letter>>();
        foreach (var row in rows.Append([]))
        {
            var pieces = new List<int>();
            for (var i = 0; i < row.Count; i++)
                if (i == 0 || row[i].StartBaseLine.X - row[i - 1].EndBaseLine.X > row[i].PointSize * 1.8) pieces.Add(1); else pieces[^1]++;
            var close = table.Count == 0 || row.Count > 0 && table[^1][0].StartBaseLine.Y - row[0].StartBaseLine.Y < row[0].PointSize * 3.5;
            // Dot leaders of a contents page aren't table cells
            if (pieces.Count >= 3 && pieces.Order().ElementAt(pieces.Count / 2) < 16 && row.Count(l => l.Value == ".") < row.Count / 3 && close) { table.Add(row); continue; }
            if (table.Count >= 3) yield return table.SelectMany(r => r).ToList();
            table = [];
        }
    }

    /// <summary>Program listings: rows written only with fixed width letters, with their line breaks and indentation.</summary>
    List<(Block Block, List<Letter> Letters)> CodeBlocks(List<List<Letter>> rows)
    {
        var result = new List<(Block, List<Letter>)>();
        var group = new List<List<Letter>>(); var before = false;
        for (var i = 0; i <= rows.Count; i++)
        {
            var row = i < rows.Count ? rows[i] : null;
            var isCode = row != null && row.All(l => mono.Contains(FontOf(l)) || MonoFont().IsMatch(FontOf(l)));
            if (isCode && (group.Count == 0 || group[^1][0].StartBaseLine.Y - row![0].StartBaseLine.Y < row[0].PointSize * 3.2))
            {
                // The last words of a paragraph may be in this kind of letter too
                if (group.Count == 0) before = i > 0 && rows[i - 1][0].StartBaseLine.Y - row![0].StartBaseLine.Y < row[0].PointSize * 1.6 && rows[i - 1].Count > 20;
                group.Add(row!); continue;
            }
            if (group.Count > 1 || group.Count == 1 && !before && group[0].Count > 3)
            {
                var letters = group.SelectMany(r => r).ToList();
                var lines = group.Select(r => ToLine(r)).ToList();
                result.Add((new Block { Lines = lines, Box = lines.Select(l => l.Box).Aggregate((a, b) => a.Union(b)) }, letters));
            }
            group = isCode ? [row!] : []; before = false;
        }
        return result;
    }

    Line ToLine(List<Letter> row)
    {
        var words = new List<Word>(); var from = 0;
        for (var i = 1; i <= row.Count; i++)
        {
            if (i < row.Count && row[i].StartBaseLine.X - row[i - 1].EndBaseLine.X < row[i].PointSize * .25) continue;
            var some = row[from..i]; from = i;
            words.Add(new Word { Text = Clean(string.Concat(some.Select(l => accented.GetValueOrDefault(l, l.Value)))), Mono = true, Left = some[0].StartBaseLine.X, Right = some[^1].EndBaseLine.X });
        }
        return new Line { Words = words, Box = row.Select(l => Box.From(l.BoundingBox)).Aggregate((a, b) => a.Union(b)), Size = Math.Round(row[0].PointSize * 2) / 2 };
    }

    static PdfPoint Center(Letter l)
    {
        // The box of some letters is empty (odd fonts): fall back to the baseline
        var b = Box.From(l.BoundingBox);
        return b.Width > 0 && b.Height > 0 ? new((b.Left + b.Right) / 2, (b.Bottom + b.Top) / 2)
            : new((l.StartBaseLine.X + l.EndBaseLine.X) / 2, l.StartBaseLine.Y + l.PointSize * .25);
    }

    static string FontOf(Letter l) => l.FontDetails?.Name ?? l.FontName ?? "";

    /// <summary>Some programs (TeX above all) draw "í" as two signs, one over the other: puts them back together.</summary>
    void PutAccents(List<Letter> letters)
    {
        const string signs = "´¨`ˆ˜¸ˇ˚", combining = "\u0301\u0308\u0300\u0302\u0303\u0327\u030C\u030A";
        for (var i = letters.Count - 1; i >= 0; i--)
        {
            var sign = letters[i].Value.Length == 1 ? signs.IndexOf(letters[i].Value[0]) : -1;
            if (sign < 0) continue;
            var mark = Box.From(letters[i].BoundingBox);
            var x = (mark.Left + mark.Right) / 2;
            for (var k = Math.Max(0, i - 2); k <= Math.Min(letters.Count - 1, i + 2); k++)
            {
                var l = letters[k]; var b = Box.From(l.BoundingBox);
                if (k == i || l.Value.Length != 1 || !char.IsLetter(l.Value[0]) || x < b.Left - .5 || x > b.Right + .5 || Math.Abs(l.StartBaseLine.Y - letters[i].StartBaseLine.Y) > l.PointSize * .5) continue;
                var letter = l.Value[0] switch { 'ı' => 'i', 'ȷ' => 'j', var c => c };
                accented[l] = $"{letter}{combining[sign]}".Normalize(NormalizationForm.FormC);
                letters.RemoveAt(i);
                break;
            }
        }
    }

    // Letters of a word are at most this far apart. Justified text may squeeze spaces to less than a fifth of the letter size.
    static readonly NearestNeighbourWordExtractor Extractor = new(new NearestNeighbourWordExtractor.NearestNeighbourWordExtractorOptions
    {
        MaximumDistance = (a, b) => Math.Max(a.PointSize, b.PointSize) * .13,
        MaxDegreeOfParallelism = 1
    });

    List<(UglyToad.PdfPig.Content.Word Word, string Text)> Words(List<Letter> letters) => Extractor.GetWords(letters)
        .Select(w => (w, Clean(string.Concat(w.Letters.Select(l => accented.GetValueOrDefault(l, l.Value)))).Trim())).Where(w => w.Item2.Length > 0).ToList();

    string Text(List<Letter> letters) => letters.Count == 0 ? "" : string.Join(' ', Words(letters).Select(w => w.Text));

    // ---------- Text ----------

    List<Block> TextBlocks(List<Letter> letters)
    {
        if (letters.Count == 0) return [];
        var words = Words(letters);
        var texts = new Dictionary<UglyToad.PdfPig.Content.Word, string>(ReferenceEqualityComparer.Instance);
        foreach (var (w, t) in words) texts[w] = t;
        if (words.Count == 0) return [];
        var found = new DocstrumBoundingBoxes().GetBlocks(words.Select(w => w.Word).ToList());
        // The order in which the PDF draws its text is nearly always the reading order, columns included
        return found.OrderBy(b => b.TextLines.SelectMany(l => l.Words).SelectMany(x => x.Letters).Average(l => l.TextSequence))
            .Select(b => new Block { Lines = b.TextLines.Select(l => ToLine(l, texts)).ToList(), Box = Box.From(b.BoundingBox) }).ToList();
    }

    Line ToLine(TextLine l, Dictionary<UglyToad.PdfPig.Content.Word, string> texts)
    {
        var words = l.Words.Select(x =>
        {
            var b = Box.From(x.BoundingBox);
            var font = x.Letters[0].FontDetails;
            var name = FontOf(x.Letters[0]);
            return new Word
            {
                Text = texts[x], Mono = mono.Contains(name) || MonoFont().IsMatch(name), Left = b.Left, Right = b.Right,
                Bold = (font?.IsBold ?? false) || BoldFont().IsMatch(name), Italic = (font?.IsItalic ?? false) || ItalicFont().IsMatch(name)
            };
        }).ToList();
        var size = l.Words.SelectMany(x => x.Letters).GroupBy(x => Math.Round(x.PointSize * 2) / 2).MaxBy(g => g.Count())!.Key;
        // Subset fonts sometimes declare size 1 and scale the text; the height of the line is then the best clue
        var box = Box.From(l.BoundingBox);
        return new Line { Words = words, Box = box, Size = size > 2 ? size : Math.Round(box.Height * 2) / 2 };
    }

    /// <summary>Splits ligatures (ﬁ → fi) and drops characters that XML doesn't allow.</summary>
    public static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var o = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { o.Append(c).Append(s[++i]); continue; }
            if (c is >= '\uFB00' and <= '\uFB06') o.Append(c.ToString().Normalize(NormalizationForm.FormKC));
            else if (c is '\uF0B7' or '\uF0A7') o.Append('•'); // bullets of the Symbol and Wingdings fonts
            else if (c is '\t' or '\u00A0') o.Append(' ');
            else if (c >= ' ' && !char.IsSurrogate(c) && c is not ('\uFFFE' or '\uFFFF' or '\u00AD') && c != '\u007F') o.Append(c);
        }
        // PDFs often write accents as separate characters: ´ + ı, e + ́
        return o.ToString().Normalize(NormalizationForm.FormC);
    }

    // ---------- Figures ----------

    /// <summary>
    /// Areas that can't be told as text: photos, drawings and tables with ruled cells. Boxes and lines that only
    /// decorate text (a frame, a background, an underline) are left out.
    /// </summary>
    static List<Box> FindFigures(Page page, List<Letter> letters, double w, double h, out string? background)
    {
        background = null;
        var pieces = new List<(Box Box, bool Image, bool Curve)>();
        foreach (var img in page.GetImages())
        {
            var b = Box.From(img.BoundingBox).Clip(w, h);
            if (b.Width < 12 || b.Height < 12) { if (b.Width < 3 && b.Height < 3 || b.Area < 40) continue; }
            if (b.Area > w * h * .8) { background = $"{img.WidthInSamples}x{img.HeightInSamples}:{img.RawMemory.Length}"; continue; }
            pieces.Add((b, true, false));
        }
        foreach (var path in page.Paths)
        {
            if (path.IsClipping && !path.IsFilled && !path.IsStroked || !path.IsFilled && !path.IsStroked) continue;
            foreach (var sub in path)
            {
                if (sub.GetBoundingRectangle() is not { } r) continue;
                var b = Box.From(r).Clip(w, h);
                if (b.Area > w * h * .8 || b.Width <= 0 && b.Height <= 0) continue;
                var curve = sub.Commands.Any(c => c is PdfSubpath.CubicBezierCurve or PdfSubpath.QuadraticBezierCurve)
                    || sub.Commands.OfType<PdfSubpath.Line>().Any(s => Math.Abs(s.From.X - s.To.X) > 1.5 && Math.Abs(s.From.Y - s.To.Y) > 1.5);
                pieces.Add((b, false, curve));
            }
            if (pieces.Count > 20000) break; // a map or a very detailed drawing: enough to know where it is
        }

        // Pieces closer than a few points belong together
        var groups = new List<(Box Box, List<(Box Box, bool Image, bool Curve)> Items)>();
        foreach (var p in pieces.OrderByDescending(p => p.Box.Area))
        {
            var near = groups.Where(g => g.Box.Touches(p.Box.Grow(4))).ToList();
            if (near.Count == 0) { groups.Add((p.Box, [p])); continue; }
            var box = near.Aggregate(p.Box, (a, g) => a.Union(g.Box));
            var items = near.MaxBy(g => g.Items.Count).Items;
            foreach (var g in near) { if (g.Items != items) items.AddRange(g.Items); groups.Remove(g); }
            items.Add(p); groups.Add((box, items));
        }

        var result = new List<Box>();
        foreach (var (box, items) in groups)
        {
            if (!items.Any(i => i.Image))
            {
                if (box.Width < 30 || box.Height < 30) continue;                 // bullets, underlines, separators
                var curves = items.Count(i => i.Curve);
                var across = items.Where(i => i.Box.Height <= 3 && i.Box.Width > 20).Select(i => Math.Round(i.Box.Bottom / 3)).Distinct().Count();
                var down = items.Where(i => i.Box.Width <= 3 && i.Box.Height > 6).Select(i => Math.Round(i.Box.Left / 3)).Distinct().Count();
                var cells = items.Count(i => i.Box.Height > 6 && i.Box.Width > 6);
                var grid = across >= 3 && down >= 2 || cells >= 4 && items.Where(i => i.Box.Width > 6).Select(i => Math.Round(i.Box.Left / 3)).Distinct().Count() >= 2;
                if (curves == 0 && !grid) continue;
                if (IsFrame(items.Select(i => i.Box), box) && letters.Count(l => { var c = Center(l); return box.Holds(c.X, c.Y); }) >= 3) continue;
            }
            result.Add(box);
        }

        // Labels that stick out of a figure go with it, and figures that end up overlapping become one
        for (var again = true; again;)
        {
            again = false;
            for (var i = 0; i < result.Count && !again; i++)
                for (var j = i + 1; j < result.Count && !again; j++)
                    if (result[i].Touches(result[j])) { result[i] = result[i].Union(result[j]); result.RemoveAt(j); again = true; }
        }
        return result.Select(b => b.Grow(1.5).Clip(w, h)).ToList();
    }

    /// <summary>A box around text (maybe with round corners, a title band or a bar on one side): nothing is drawn in its middle.</summary>
    static bool IsFrame(IEnumerable<Box> pieces, Box box) => pieces.All(p => p.Width >= box.Width * .9
        || Math.Min(p.Left - box.Left, box.Right - p.Right) < 3 && (p.Width < 12 || p.Height >= box.Height * .9 && p.Width < box.Width * .1));

    /// <summary>When the area is exactly one upright JPEG photo in gray or RGB, its original bytes.</summary>
    static byte[]? SingleJpeg(Page page, Box area)
    {
        var images = page.GetImages().Where(i => Box.From(i.BoundingBox).Touches(area)).ToList();
        if (images.Count != 1 || page.Paths.Any(p => (p.IsFilled || p.IsStroked) && p.GetBoundingRectangle() is { } r && Box.From(r) is var pb && pb.Touches(area) && pb.Area > 0)) return null;
        var img = images[0]; var b = img.BoundingBox; var bx = Box.From(b);
        if (page.Letters.Any(l => l.RenderingMode is not (TextRenderingMode.Neither or TextRenderingMode.NeitherClip) && !string.IsNullOrWhiteSpace(l.Value) && Center(l) is var c && bx.Holds(c.X, c.Y))) return null;
        if (img.IsImageMask || img.MaskImage != null || page.Rotation.Value != 0) return null;
        if (b.TopLeft.Y <= b.BottomLeft.Y || b.BottomRight.X <= b.BottomLeft.X || Math.Abs(b.TopLeft.X - b.BottomLeft.X) > 1) return null; // flipped or turned
        if (bx.Left < -2 || bx.Bottom < -2 || bx.Right > page.Width + 2 || bx.Top > page.Height + 2) return null; // cropped by the page
        if (img.ImageDictionary.ContainsKey(UglyToad.PdfPig.Tokens.NameToken.Decode)) return null;
        var bytes = img.RawBytes.ToArray();
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes.Length > 6_000_000) return null;
        for (var i = 2; i + 9 < bytes.Length && bytes[i] == 0xFF; i += 2 + (bytes[i + 2] << 8 | bytes[i + 3]))
            if (bytes[i + 1] is 0xC0 or 0xC1 or 0xC2) return bytes[i + 9] is 1 or 3 ? bytes : null; // 4 = CMYK, which browsers show wrong
        return null;
    }

    [GeneratedRegex("bold|black|heavy|semibold|demi", RegexOptions.IgnoreCase)] private static partial Regex BoldFont();
    [GeneratedRegex("italic|oblique|slanted|-it$", RegexOptions.IgnoreCase)] private static partial Regex ItalicFont();
    [GeneratedRegex(@"(^|\+)(cmmi|cmmib|cmsy|cmbsy|cmex|msam|msbm|eufm|eusm|rsfs|stmary|wasy|lmmathit|lmmathsym|lmmathex|mtmi|mtsy|mtex|txsy|txmi|pxsy|pxmi|esint)\d*|math", RegexOptions.IgnoreCase)] private static partial Regex MathFont();
    [GeneratedRegex("mono|courier|consol|menlo|typewriter|cmtt|code|lettergothic|inconsolata", RegexOptions.IgnoreCase)] private static partial Regex MonoFont();
}
