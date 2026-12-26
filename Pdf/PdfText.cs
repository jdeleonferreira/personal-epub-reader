using System.Text;
using System.Text.RegularExpressions;

namespace Atril.Pdf;

public enum ItemKind { Paragraph, ListItem, Heading, Code, Figure, PageStart }

/// <summary>Piece of a paragraph: text with a style, or the point where a page of the PDF starts.</summary>
public sealed record Inline(Run? Run, int Page = 0);

/// <summary>Something the EPUB will show: a paragraph, a heading, a figure...</summary>
public sealed class Item
{
    public ItemKind Kind { get; set; }
    public int Page { get; init; }
    public List<Inline> Content { get; init; } = [];
    public double Size { get; init; }
    public bool Bold { get; init; }
    /// <summary>1 for chapters, 2 and 3 for what's inside.</summary>
    public int Level { get; set; }
    public Figure? Figure { get; init; }
    public string? Code { get; set; }
    public string? Id { get; set; }
    /// <summary>A footnote moved after a paragraph that continues on the next page.</summary>
    public bool Moved { get; set; }
    public string Text => Code ?? string.Concat(Content.Where(c => c.Run != null).Select(c => c.Run!.Text));
}

public sealed record TocEntry(string Title, Item Target, List<TocEntry> Children);

/// <summary>What was read from the PDF, ready to be written as an EPUB.</summary>
public sealed class BookText
{
    public required List<Item> Items { get; init; }
    /// <summary>Chapters in order. Each one starts at its target; the first starts the book.</summary>
    public required List<TocEntry> Chapters { get; init; }
    /// <summary>Where the chapters come from: "bookmarks", "headings" or "pages".</summary>
    public required string ChapterSource { get; init; }
    /// <summary>Page numbers and running headers left out, per page.</summary>
    public required Dictionary<int, string> Removed { get; init; }
    public required string Language { get; init; }
}

/// <summary>Turns the lines of the pages into paragraphs, headings and chapters.</summary>
public static partial class PdfText
{
    public static BookText Build(List<PageLayout> pages, List<Bookmark> bookmarks, string title)
    {
        var sizes = new Dictionary<double, int>();
        foreach (var l in pages.SelectMany(p => p.Blocks).SelectMany(b => b.Lines).Where(l => !l.Mono))
            sizes[l.Size] = sizes.GetValueOrDefault(l.Size) + l.Text.Length;
        var body = sizes.Count > 0 ? sizes.MaxBy(k => k.Value).Key : 10;

        var removed = RunningLines(pages, body);
        var hyphens = pages.SelectMany(p => p.Blocks).SelectMany(b => b.Lines).SelectMany(l => l.Words)
            .Select(w => w.Text.Trim('.', ',', ';', ':', '(', ')').ToLowerInvariant()).Where(t => t.IndexOf('-') is > 0 and var i && i < t.Length - 1).ToHashSet();

        var items = new List<Item>();
        foreach (var page in pages)
        {
            items.Add(new Item { Kind = ItemKind.PageStart, Page = page.Number });
            foreach (var block in Merge(page, removed))
            {
                if (block.Figure != null) items.Add(new Item { Kind = ItemKind.Figure, Page = page.Number, Figure = block.Figure });
                else items.AddRange(Paragraphs(block.Lines, page.Number, body, hyphens));
            }
        }
        DropCaps(items, body);
        MergeCode(items);
        // Section numbers drawn apart: "1." + "Introduction"
        for (var i = items.Count - 2; i >= 0; i--)
            if (items[i].Kind != ItemKind.PageStart && items[i + 1].Kind == ItemKind.Heading && SectionNumber().IsMatch(items[i].Text) && Math.Abs(items[i].Size - items[i + 1].Size) < 1)
            {
                var run = items[i + 1].Content[0].Run!;
                items[i + 1].Content[0] = new Inline(run with { Text = items[i].Text + " " + run.Text });
                items.RemoveAt(i);
            }

        var sample = string.Join(' ', items.Where(i => i.Kind == ItemKind.Paragraph).Take(400).Select(i => i.Text));
        var (chapters, source) = Chapters(items, bookmarks, pages.Count, body, title);
        // Everything before the first chapter (title page, credits, contents...)
        if (chapters.Count == 0 || chapters[0].Target != items[0])
        {
            if (chapters.Count > 0 && items.TakeWhile(i => i != chapters[0].Target).All(i => i.Kind == ItemKind.PageStart))
                chapters[0] = chapters[0] with { Target = items[0] };
            else chapters.Insert(0, new TocEntry(title, items[0], []));
        }
        Join(items, chapters.Select(c => c.Target).ToHashSet(), body, hyphens);
        return new BookText
        {
            Items = items, Chapters = chapters, ChapterSource = source, Language = TextStats.Language(sample),
            Removed = removed.GroupBy(r => r.Key.Page).ToDictionary(g => g.Key, g => string.Join('\n', g.Select(r => r.Key.Line.Text)))
        };
    }

    // ---------- Page numbers and running headers ----------

    /// <summary>Lines in the top or bottom margin whose text repeats on several pages (numbers count as equal).</summary>
    static Dictionary<(int Page, Line Line), bool> RunningLines(List<PageLayout> pages, double body)
    {
        var seen = new Dictionary<string, List<(int Page, Line Line, double Y)>>();
        foreach (var p in pages)
        {
            var lines = p.Blocks.SelectMany(b => b.Lines).ToList();
            foreach (var (zone, some) in new[] { ("top", lines.Where(l => l.Box.Bottom > p.Height * .88)), ("bottom", lines.Where(l => l.Box.Top < p.Height * .12)) })
                foreach (var l in some)
                {
                    if (l.Size > body * 1.3 || l.Text.Length > 100) continue;
                    // A header is apart from the text: a line at normal distance from the next one belongs to it
                    if (lines.Any(o => o != l && Math.Abs(o.Size - l.Size) < .6 && o.Box.Left < l.Box.Right && l.Box.Left < o.Box.Right
                        && (zone == "top" ? l.Box.Bottom - o.Box.Bottom : o.Box.Bottom - l.Box.Bottom) is var d && d > 0 && d < l.Size * 1.5)) continue;
                    var key = zone + DigitsOrRoman().Replace(l.Text.ToLowerInvariant(), "#").Trim(' ', '-', '–', '—', '|', '·', '.');
                    if (!seen.TryGetValue(key, out var list)) seen[key] = list = [];
                    list.Add((p.Number, l, zone == "top" ? p.Height - l.Box.Bottom : l.Box.Bottom));
                }
        }
        var result = new Dictionary<(int, Line), bool>();
        foreach (var list in seen.Values)
        {
            foreach (var (page, line, y) in list)
                if (list.Where(o => Math.Abs(o.Y - y) < 8).Select(o => o.Page).Distinct().Count() >= 3) result[(page, line)] = true;
        }
        return result;
    }

    // ---------- Blocks → paragraphs ----------

    /// <summary>Takes out the running lines and puts together blocks that are really one (e.g. double-spaced text).</summary>
    static List<Block> Merge(PageLayout page, Dictionary<(int, Line), bool> removed)
    {
        var blocks = page.Blocks.Select(b => b.Figure != null ? b : new Block { Lines = b.Lines.Where(l => !removed.ContainsKey((page.Number, l))).ToList(), Box = b.Box })
            .Where(b => b.Figure != null || b.Lines.Count > 0).ToList();
        var steps = blocks.SelectMany(b => b.Lines).ToList();
        var pitches = steps.Zip(steps.Skip(1), (a, b) => a.Box.Bottom - b.Box.Bottom).Where((d, i) => d > steps[i].Size * .5 && d < steps[i].Size * 4).Order().ToList();
        if (pitches.Count < 4) return blocks;
        var pitch = pitches[pitches.Count / 2];
        var result = new List<Block>();
        foreach (var b in blocks)
        {
            if (result.LastOrDefault() is { Figure: null } a && b.Figure is null && a.Lines[^1] is var up && b.Lines[0] is var down
                && Math.Abs(up.Size - down.Size) < .6 && up.Box.Left < down.Box.Right && down.Box.Left < up.Box.Right
                && up.Box.Bottom - down.Box.Bottom is var d && d > 0 && d <= pitch * 1.12)
                a.Lines.AddRange(b.Lines);
            else result.Add(new Block { Lines = [.. b.Lines], Box = b.Box, Figure = b.Figure });
        }
        return result;
    }

    static IEnumerable<Item> Paragraphs(List<Line> lines, int page, double body, HashSet<string> hyphens)
    {
        if (lines.All(l => l.Mono) && (lines.Count > 1 || lines[0].Text.Length > 3))
        {
            yield return new Item { Kind = ItemKind.Code, Page = page, Code = Code(lines), Size = lines[0].Size };
            yield break;
        }
        double left = lines.Min(l => l.Box.Left), right = lines.Max(l => l.Box.Right), width = right - left;
        var group = new List<Line>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (group.Count > 0 && StartsParagraph(lines, i, left, right, width, body)) { yield return Paragraph(group, page, body, hyphens); group = []; }
            group.Add(lines[i]);
        }
        yield return Paragraph(group, page, body, hyphens);
    }

    static bool StartsParagraph(List<Line> lines, int i, double left, double right, double width, double body)
    {
        Line prev = lines[i - 1], line = lines[i];
        if (Math.Abs(prev.Size - line.Size) > Math.Max(prev.Size, line.Size) * .1 || prev.Mono != line.Mono) return true;
        if (line.Size >= body * 1.15 && lines.Count <= 4) return false; // a title in several lines
        if (prev.Bold != line.Bold && (prev.Bold ? prev.Box.Right < right - width * .1 : EndsSentence(prev.Text))) return true;
        if (Leaders().IsMatch(prev.Text)) return true; // a line of a contents page
        string text = line.Text;
        var shortLine = prev.Box.Right < right - width * .15;
        if (Bullet().IsMatch(text)) return true;
        if (Numbered().IsMatch(text) && (shortLine || EndsSentence(prev.Text) || Numbered().IsMatch(prev.Text))) return true;
        var indent = line.Box.Left - left;
        // First line indent: this line goes in and the one after it comes back
        if (indent > line.Size * .8 && prev.Box.Left < line.Box.Left - line.Size * .6 && !Bullet().IsMatch(prev.Text) && !Numbered().IsMatch(prev.Text)
            && (i + 1 >= lines.Count || lines[i + 1].Box.Left < line.Box.Left - line.Size * .6 || EndsSentence(prev.Text))) return true;
        if (shortLine && (EndsSentence(prev.Text) || text.StartsWith('—') || prev.Bold)) return true;
        // More space than between the other lines
        if (i >= 2)
        {
            double gap = prev.Box.Bottom - line.Box.Bottom, usual = lines[i - 2].Box.Bottom - prev.Box.Bottom;
            if (usual > 0 && gap > usual * 1.35 && gap > line.Size * 1.5) return true;
        }
        return false;
    }

    static Item Paragraph(List<Line> lines, int page, double body, HashSet<string> hyphens)
    {
        var content = new List<Inline>();
        foreach (var line in lines) Append(content, line.Words.Select(w => new Run(w.Text, w.Bold, w.Italic, w.Mono)), hyphens);
        var size = lines.GroupBy(l => l.Size).MaxBy(g => g.Sum(l => l.Text.Length))!.Key;
        var item = new Item { Kind = ItemKind.Paragraph, Page = page, Content = content, Size = size, Bold = lines.All(l => l.Bold) };
        var text = item.Text;
        if (Bullet().IsMatch(text) || Numbered().IsMatch(text) && size < body * 1.12) item.Kind = ItemKind.ListItem;
        var letters = text.Count(char.IsLetter);
        var big = size >= body * 1.15 && lines.Count <= 4 && text.Length <= 200;
        var strong = item.Bold && lines.Count <= 2 && text.Length <= 100 && size >= body * .97 && !".,;:".Contains(text[^1]);
        var named = ChapterName().IsMatch(text) && text.Length <= 80 && lines.Count <= 2 && !EndsSentence(text) && !Leaders().IsMatch(text);
        if ((big || strong) && letters >= 2 || big && Digits().IsMatch(text) || named && size >= body) { item.Kind = ItemKind.Heading; item.Level = big ? 2 : 3; }
        return item;
    }

    /// <summary>Adds words to a paragraph, joining a word that was split by a hyphen at the end of the line.</summary>
    static void Append(List<Inline> content, IEnumerable<Run> words, HashSet<string> hyphens)
    {
        var first = true;
        foreach (var w in words)
        {
            var last = content.LastOrDefault(c => c.Run != null)?.Run;
            var text = w.Text;
            if (last != null)
            {
                var glue = false;
                if (first && last.Text.Length > 1 && last.Text[^1] is '-' or '\u2010' && first && last.Text.Length > 1 && char.IsLetter(last.Text[^2]) && char.IsLower(text[0]))
                {
                    var before = last.Text[(last.Text.LastIndexOf(' ') + 1)..];
                    var whole = (before + text).ToLowerInvariant().Trim('.', ',', ';', ':', '(', ')');
                    glue = true;
                    if (!hyphens.Contains(whole))
                    {
                        var at = content.FindLastIndex(c => c.Run != null);
                        content[at] = new Inline(last with { Text = last.Text[..^1] });
                        last = content[at].Run!;
                    }
                }
                if (!glue && !last.Text.EndsWith(' ')) text = " " + text;
                if (content[^1].Run is { } r && r.Bold == w.Bold && r.Italic == w.Italic && r.Mono == w.Mono) { content[^1] = new Inline(r with { Text = r.Text + text }); first = false; continue; }
            }
            content.Add(new Inline(w with { Text = text }));
            first = false;
        }
    }

    /// <summary>Program listings keep their line breaks and indentation.</summary>
    static string Code(List<Line> lines)
    {
        var widths = lines.SelectMany(l => l.Words).Where(w => w.Text.Length > 1).Select(w => (w.Right - w.Left) / w.Text.Length).Where(w => w > 0).Order().ToList();
        var cw = widths.Count > 0 ? widths[widths.Count / 2] : lines[0].Size * .6;
        var left = lines.Min(l => l.Box.Left);
        var s = new StringBuilder();
        foreach (var l in lines)
        {
            var row = new StringBuilder();
            foreach (var w in l.Words)
            {
                var col = Math.Min(200, (int)Math.Round((w.Left - left) / cw));
                if (row.Length > 0 && col <= row.Length) row.Append(' ');
                while (row.Length < col) row.Append(' ');
                row.Append(w.Text);
            }
            s.Append(row).Append('\n');
        }
        return s.ToString().TrimEnd('\n');
    }

    static void MergeCode(List<Item> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
            if (items[i].Kind == ItemKind.Code && items[i - 1].Kind == ItemKind.Code) { items[i - 1].Code += "\n\n" + items[i].Code; items.RemoveAt(i); }
    }

    /// <summary>A big first letter drawn apart ("E" + "n un lugar...") goes back to its word.</summary>
    static void DropCaps(List<Item> items, double body)
    {
        for (var i = items.Count - 2; i >= 0; i--)
        {
            var cap = items[i]; var next = items[i + 1];
            if (cap.Content.Count != 1 || cap.Size < body * 1.6 || cap.Text.Length != 1 || !char.IsUpper(cap.Text[0]) || next.Kind != ItemKind.Paragraph || next.Text.Length < 20) continue;
            var run = next.Content[0].Run!;
            next.Content[0] = new Inline(run with { Text = cap.Text + run.Text });
            items.RemoveAt(i);
        }
    }

    /// <summary>Joins a paragraph that continues in the next column or page; the page mark stays inside it.</summary>
    static void Join(List<Item> items, HashSet<Item> starts, double body, HashSet<string> hyphens)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var a = items[i];
            if (a.Kind is not (ItemKind.Paragraph or ItemKind.ListItem) || a.Text.Length < 2) continue;
            while (true)
            {
                if (EndsSentence(a.Text) || Leaders().IsMatch(a.Text)) break;
                // Between both halves there may be footnotes and the start of the next page
                var j = i + 1; var notes = 0; var mark = -1;
                while (j < items.Count && mark < 0 && items[j].Kind is ItemKind.Paragraph or ItemKind.ListItem && items[j].Size < a.Size * .93 && a.Size >= body * .95) { j++; notes++; }
                if (j < items.Count && items[j].Kind == ItemKind.PageStart) mark = j++;
                if (mark < 0 && notes > 0 || j >= items.Count || Enumerable.Range(i + 1, j - i).Any(k => starts.Contains(items[k]))) break;
                var b = items[j];
                if (b.Kind != ItemKind.Paragraph || Math.Abs(b.Size - a.Size) > a.Size * .08 || b.Text.Length == 0) break;
                var first = b.Text.TrimStart('«', '“', '"', '(', '¿', '¡');
                if (first.Length == 0 || !(char.IsLower(first[0]) || a.Text[^1] is ',' or '-' && char.IsLetterOrDigit(first[0]))) break;
                if (mark >= 0) a.Content.Add(new Inline(null, items[mark].Page));
                var at = a.Content.Count;
                Append(a.Content, b.Content.Where(c => c.Run != null).Select(c => c.Run!), hyphens);
                for (var k = i + 1; k <= i + notes; k++) items[k].Moved = true;
                items.RemoveAt(j); if (mark >= 0) items.RemoveAt(mark);
                if (at == a.Content.Count && mark < 0) continue;
            }
        }
    }

    // ---------- Chapters ----------

    static (List<TocEntry>, string) Chapters(List<Item> items, List<Bookmark> bookmarks, int pageCount, double body, string title)
    {
        var n = 0;
        foreach (var i in items.Where(i => i.Kind == ItemKind.Heading)) i.Id = $"h{++n}";
        var position = new Dictionary<Item, int>();
        for (var i = 0; i < items.Count; i++) position[items[i]] = i;

        // 1. The PDF's own bookmarks
        var roots = bookmarks;
        while (roots.Count == 1 && roots[0].Children.Count > 0) roots = roots[0].Children;
        if (roots.Count >= 2 || roots.Count == 1 && pageCount <= 30)
        {
            var byPage = items.GroupBy(i => i.Page).ToDictionary(g => g.Key, g => g.ToList());
            Item Find(Bookmark b)
            {
                var want = Key(b.Title);
                var hit = want.Length < 2 ? null : byPage[b.Page].Where(i => i.Kind is ItemKind.Heading or ItemKind.Paragraph or ItemKind.ListItem && i.Text.Length < 250)
                    .FirstOrDefault(i => Key(i.Text) is { Length: > 1 } k && (k == want || want.EndsWith(k) && k.Length > want.Length / 2 || k.StartsWith(want)));
                if (hit is null) return byPage[b.Page][0];
                // "Chapter 3" on the line above belongs to the title too
                var at = position[hit];
                while (at > 0 && items[at - 1].Kind == ItemKind.Heading && items[at - 1].Page == hit.Page) at--;
                if (at > 0 && items[at - 1].Kind == ItemKind.PageStart) return items[at - 1];
                hit.Kind = ItemKind.Heading; if (hit.Level == 0) hit.Level = 2;
                hit.Id ??= $"h{++n}";
                return items[at];
            }
            List<TocEntry> Map(List<Bookmark> list, int depth) => list.Select(b => new TocEntry(b.Title, Find(b), depth < 3 ? Map(b.Children, depth + 1) : [])).ToList();
            var entries = Map(roots, 1).OrderBy(e => position[e.Target]).ToList();
            var chapters = new List<TocEntry>();
            foreach (var e in entries)
                if (chapters.Count > 0 && chapters[^1].Target == e.Target) { chapters[^1].Children.Add(e with { Children = [] }); chapters[^1].Children.AddRange(e.Children); }
                else chapters.Add(e);
            if (chapters.Count >= 2 || pageCount <= 30) return (chapters, "bookmarks");
        }

        // 2. Headings: named ("Chapter 1", "Prólogo"...) or, if there aren't any, those with the biggest letter that repeats
        var headings = items.Where(i => i.Kind == ItemKind.Heading).ToList();
        var starts = headings.Where(h => ChapterName().IsMatch(h.Text)).ToList();
        if (starts.Count(h => h.Text.Any(char.IsDigit)) < 2)
        {
            // Numbered sections, in order: "1 Introduction", "2. Method"...
            var numbered = new List<Item>(); var next = 1;
            foreach (var h in headings)
                if (NumberedTitle().Match(h.Text) is { Success: true } m && int.Parse(m.Groups[1].Value) is var number && (number == next || numbered.Count > 0 && number == next + 1)) { numbered.Add(h); next = number + 1; }
            if (numbered.Count >= 3) starts = numbered.Union(starts).OrderBy(h => position[h]).ToList();
        }
        if (starts.Select(h => h.Page).Distinct().Count() < 2) starts = [];
        if (starts.Count == 0)
            starts = headings.Where(h => h.Size >= body * 1.15 && h.Text.Count(char.IsLetter) >= 2 && h.Page > (pageCount > 4 ? 1 : 0)).GroupBy(h => Math.Round(h.Size))
                .Where(g => g.Count() >= 2 && g.Count() <= Math.Max(6, pageCount)).MaxBy(g => g.Key)?.ToList() ?? [];
        if (starts.Count >= 2)
        {
            var chapters = new List<TocEntry>();
            foreach (var h in starts)
            {
                var at = position[h];
                if (chapters.Count > 0 && Enumerable.Range(position[chapters[^1].Target], at - position[chapters[^1].Target]).All(k => items[k].Kind is ItemKind.Heading or ItemKind.PageStart)) continue; // same title in two lines
                h.Level = 1;
                var name = h.Text;
                // "Chapter 1" + "The beginning"
                if (at + 1 < items.Count && items[at + 1].Kind == ItemKind.Heading && name.Length < 20) name += ". " + items[at + 1].Text;
                chapters.Add(new TocEntry(Short(name), at > 0 && items[at - 1].Kind == ItemKind.PageStart ? items[at - 1] : h, []));
            }
            for (var c = 0; c < chapters.Count; c++)
            {
                int from = position[chapters[c].Target], to = c + 1 < chapters.Count ? position[chapters[c + 1].Target] : items.Count;
                chapters[c].Children.AddRange(items.Take(to).Skip(from + 2).Where(i => i is { Kind: ItemKind.Heading, Level: 2 }).Where(i => !chapters[c].Title.EndsWith(i.Text)).Select(i => new TocEntry(Short(i.Text), i, [])));
            }
            if (chapters.Count >= 2) return (chapters, "headings");
        }

        // 3. No structure at all: groups of pages
        if (pageCount <= 30) return ([new TocEntry(title, items[0], [])], "pages");
        var marks = items.Where(i => i.Kind == ItemKind.PageStart).ToList();
        return (marks.Chunk(20).Select(g => new TocEntry($"{g[0].Page}–{g[^1].Page}", g[0], [])).ToList(), "pages");
    }

    static string Short(string s) => s.Length <= 120 ? s : s[..117].TrimEnd() + "…";
    static string Key(string s) => string.Concat(s.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Where(char.IsLetterOrDigit));
    static bool EndsSentence(string s) => s.TrimEnd(' ', '"', '”', '»', '’', ')', ']', '*') is { Length: > 0 } t && ".!?…:;".Contains(t[^1]) || s.EndsWith('”') || s.EndsWith('»');

    [GeneratedRegex(@"^\s*[•◦▪‣●○■□➢✓]\s*")] private static partial Regex Bullet();
    [GeneratedRegex(@"^\s*(\d{1,3}|[a-z])[.)]\s")] private static partial Regex Numbered();
    [GeneratedRegex(@"^(\d{1,2}(\.\d{1,2})*|[A-Z])\.?$")] private static partial Regex SectionNumber();
    [GeneratedRegex(@"^(\d{1,2})\.?\s+\p{Lu}")] private static partial Regex NumberedTitle();
    [GeneratedRegex(@"^\d{1,3}$")] private static partial Regex Digits();
    [GeneratedRegex(@"([.·…_]\s?){4,}\s*\S{1,6}$")] private static partial Regex Leaders();
    [GeneratedRegex(@"\d+|\b[ivxlc]+\b")] private static partial Regex DigitsOrRoman();
    [GeneratedRegex(@"^\s*((cap[ií]tulo|chapter|parte|part|secci[oó]n|unidad|lecci[oó]n|libro|book|ap[eé]ndice|appendix|anexo)\s+([\divxlc]+|[a-z]|un[oa]?|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez|primer[oa]?|segund[oa]|tercer[oa]?|one|two|three|four|five|six|seven|eight|nine|ten|first|second|third)\b|(pr[oó]logo|ep[ií]logo|prefacio|introducci[oó]n|conclusi[oó]n(es)?|agradecimientos|bibliograf[ií]a|glosario|prologue|epilogue|preface|foreword|introduction|conclusions?|acknowledge?ments|bibliography|glossary|references|referencias)\s*$)", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterName();
}
