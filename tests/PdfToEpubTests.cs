using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Atril.Local;
using Atril.Pdf;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Atril.Tests;

/// <summary>The converter deletes the user's PDF, so what matters most here is when it must NOT do it.</summary>
public sealed class PdfToEpubTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("atril-test-").FullName;
    string Library => Path.Combine(dir, "library");
    public void Dispose() => Directory.Delete(dir, true);

    static readonly string[] Sentences =
    [
        "The lighthouse keeper wrote the same letter every night and never sent it.", "Nobody in the village remembered the name of the captain.",
        "She had learned to read with the labels of the medicine bottles.", "When the rain stopped, the children ran after the last cart of the fair.",
        "It was the kind of morning in which all the clocks seem to be wrong.", "He put the photograph back in the drawer and closed the window."
    ];

    /// <summary>A small novel: title page, chapters of two pages, running header and page numbers.</summary>
    string Novel(string name = "novel.pdf", int chapters = 3)
    {
        var b = new PdfDocumentBuilder();
        var regular = b.AddStandard14Font(Standard14Font.TimesRoman); var bold = b.AddStandard14Font(Standard14Font.TimesBold);
        b.DocumentInformation.Title = "The keeper"; b.DocumentInformation.Author = "Ann Reed";
        var number = 1;
        var title = b.AddPage(PageSize.A5); title.AddText("The keeper", 26, new PdfPoint(100, 400), bold);
        for (var c = 1; c <= chapters; c++)
            for (var half = 0; half < 2; half++)
            {
                var p = b.AddPage(PageSize.A5); number++;
                p.AddText("The keeper", 8, new PdfPoint(180, 570), regular);
                p.AddText(number.ToString(), 8, new PdfPoint(205, 25), regular);
                var y = 530.0;
                if (half == 0) { p.AddText($"Chapter {c}", 18, new PdfPoint(50, y), bold); y -= 40; }
                else { p.AddText("tinued on the next page without a break.", 11, new PdfPoint(50, y), regular); y -= 14; }
                for (var i = 0; i < 8; i++)
                {
                    p.AddText(Sentences[(c + half + i) % 6], 11, new PdfPoint(62, y), regular); y -= 14;
                    p.AddText(Sentences[(c + half + i + 3) % 6], 11, new PdfPoint(50, y), regular); y -= 14;
                }
                if (half == 0) p.AddText($"This paragraph number {c} is long enough to reach the edge and con-", 11, new PdfPoint(62, y), regular);
            }
        return Save(name, b.Build());
    }

    string Save(string name, byte[] bytes) { var path = Path.Combine(dir, name); File.WriteAllBytes(path, bytes); return path; }

    static readonly byte[] Photo = Png.Encode(new RgbImage(200, 280, Enumerable.Range(0, 200 * 280 * 3).Select(i => (byte)(i * 7 % 251)).ToArray()));

    string Scan(int pages)
    {
        var b = new PdfDocumentBuilder();
        for (var i = 0; i < pages; i++) { var p = b.AddPage(PageSize.A5); p.AddPng(Photo, new PdfRectangle(0, 0, p.PageSize.Width, p.PageSize.Height)); }
        return Save("scan.pdf", b.Build());
    }

    (string Epub, List<Check> Checks) Convert(string pdf)
    {
        var epub = Path.Combine(dir, Path.GetFileNameWithoutExtension(pdf) + ".epub");
        return (epub, PdfConverter.Convert(pdf, epub, (_, _, _) => { }, default));
    }

    static string Read(string epub, string name)
    {
        using var z = ZipFile.OpenRead(epub);
        using var r = new StreamReader(z.GetEntry(name)!.Open()); return r.ReadToEnd();
    }

    static void Rewrite(string epub, string name, Func<string, string> change)
    {
        var text = change(Read(epub, name));
        using var z = ZipFile.Open(epub, ZipArchiveMode.Update);
        z.GetEntry(name)!.Delete();
        using var w = new StreamWriter(z.CreateEntry(name).Open(), new UTF8Encoding(false)); w.Write(text);
    }

    static string Problems(IEnumerable<Check> checks) => string.Join("; ", checks.Where(c => !c.Ok).Select(c => $"{c.Name}: {c.Detail}"));

    // ---------- Conversion ----------

    [Fact]
    public void A_novel_passes_with_its_chapters_and_metadata()
    {
        var (epub, checks) = Convert(Novel());
        Assert.Equal("", Problems(checks));
        var opf = Read(epub, "OEBPS/content.opf");
        Assert.Contains("The keeper</dc:title>", opf); Assert.Contains("Ann Reed", opf); Assert.Contains(">en</dc:language>", opf);
        var toc = Regex.Matches(Read(epub, "OEBPS/nav.xhtml"), "<a href=\"([^\"]+)\">([^<]+)").Select(m => m.Groups[2].Value);
        Assert.Equal(["The keeper", "Chapter 1", "Chapter 2", "Chapter 3"], toc);
    }

    [Fact]
    public void Running_headers_are_left_out_and_paragraphs_go_on_across_pages()
    {
        var (epub, _) = Convert(Novel());
        var text = Regex.Replace(Read(epub, "OEBPS/c002.xhtml"), "<head>.*</head>|<[^>]+>", "");
        Assert.DoesNotContain("The keeper", text);
        Assert.Contains("reach the edge and continued on the next page without a break.", text);
    }

    [Fact]
    public void A_text_file_with_pdf_extension_is_an_error() =>
        Assert.Throws<ConvertException>(() => Convert(Save("fake.pdf", "this is not a pdf"u8.ToArray())));

    [Fact]
    public void A_scan_is_rejected() => Assert.Contains(Convert(Scan(5)).Checks, c => c is { Name: "Not a scan", Ok: false });

    // ---------- The check finds damaged EPUBs ----------

    List<Check> Verify(string pdf, string epub)
    {
        using var p = new Pdfium(File.ReadAllBytes(pdf));
        return EpubVerifier.Verify(epub, p, new Dictionary<int, string>(), new(0, 0, 0), _ => { }, default);
    }

    [Theory]
    [InlineData("OEBPS/c003.xhtml", "(?<=<p>)[^<]+", "", "The text matches the PDF")]                       // a chapter without its text
    [InlineData("OEBPS/c003.xhtml", "<span[^>]*pagebreak[^>]*>", "", "Every page is there")]                  // missing pages
    [InlineData("OEBPS/c003.xhtml", "</body>", "", "The EPUB is valid")]                                      // broken XML
    [InlineData("OEBPS/nav.xhtml", "c003.xhtml", "c999.xhtml", "The EPUB is valid")]                          // a contents entry that leads nowhere
    [InlineData("OEBPS/content.opf", "href=\"c003.xhtml\"", "href=\"gone.xhtml\"", "The EPUB is valid")]
    public void Damage_is_found(string file, string pattern, string replacement, string check)
    {
        var pdf = Novel(); var (epub, _) = Convert(pdf);
        Rewrite(epub, file, t => Regex.Replace(t, pattern, replacement));
        Assert.Contains(Verify(pdf, epub), c => c.Name == check && !c.Ok);
    }

    [Fact]
    public void A_file_cut_short_is_found()
    {
        var pdf = Novel(); var (epub, _) = Convert(pdf);
        var bytes = File.ReadAllBytes(epub); File.WriteAllBytes(epub, bytes[..(bytes.Length / 2)]);
        Assert.Contains(Verify(pdf, epub), c => c is { Ok: false, Blocking: true });
    }

    // ---------- Deleting the PDF ----------

    async Task<(PdfConverter Converter, ConversionStatus Status)> Run(string pdf)
    {
        var c = new PdfConverter(LocalLibrary.At(Library));
        var s = c.Start(pdf);
        for (var i = 0; i < 600 && s.State == "running"; i++) { await Task.Delay(50); s = c.Status(s.Id); }
        return (c, s);
    }

    [Fact]
    public async Task The_pdf_is_deleted_when_everything_is_right()
    {
        var pdf = Novel(); var (c, s) = await Run(pdf);
        Assert.Equal("ready", s.State);
        Assert.True(File.Exists(pdf)); // converting alone deletes nothing
        var r = await c.FinishAsync(s.Id, opened: true, default);
        Assert.Null(r.KeptBecause); Assert.True(r.PdfDeleted); Assert.False(File.Exists(pdf));
        using (var z = ZipFile.OpenRead(Path.Combine(Library, r.File))) Assert.True(z.Entries.Count > 5);
        if (OperatingSystem.IsWindows()) Assert.True(r.Recycled);
    }

    [Fact]
    public async Task The_pdf_stays_when_the_reader_cannot_open_the_book()
    {
        var pdf = Novel(); var (c, s) = await Run(pdf);
        var r = await c.FinishAsync(s.Id, opened: false, default);
        Assert.False(r.PdfDeleted); Assert.True(File.Exists(pdf)); Assert.True(File.Exists(Path.Combine(Library, r.File)));
    }

    [Fact]
    public async Task The_pdf_stays_when_a_check_fails_even_if_the_book_is_added()
    {
        var pdf = Scan(5); var (c, s) = await Run(pdf);
        Assert.Equal("rejected", s.State);
        var r = await c.FinishAsync(s.Id, opened: true, default);
        Assert.False(r.PdfDeleted); Assert.True(File.Exists(pdf));
    }

    [Fact]
    public async Task The_pdf_stays_when_it_changed_meanwhile()
    {
        var pdf = Novel(); var (c, s) = await Run(pdf);
        File.AppendAllText(pdf, "% changed");
        var r = await c.FinishAsync(s.Id, opened: true, default);
        Assert.False(r.PdfDeleted); Assert.True(File.Exists(pdf));
    }

    [Fact]
    public async Task The_pdf_stays_when_the_conversion_is_canceled()
    {
        var pdf = Novel(); var (c, s) = await Run(pdf);
        c.Cancel(s.Id);
        await Assert.ThrowsAsync<ConvertException>(() => c.FinishAsync(s.Id, true, default));
        Assert.True(File.Exists(pdf)); Assert.False(Directory.Exists(Library));
    }

    [Fact]
    public async Task The_pdf_stays_when_another_program_has_it_open()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere open files can be deleted
        var pdf = Novel(); var (c, s) = await Run(pdf);
        await using var open = new FileStream(pdf, FileMode.Open, FileAccess.Read, FileShare.Read);
        var r = await c.FinishAsync(s.Id, opened: true, default);
        Assert.False(r.PdfDeleted); Assert.NotNull(r.KeptBecause); Assert.True(File.Exists(pdf)); Assert.True(File.Exists(Path.Combine(Library, r.File)));
    }
}
