using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Atril.Local;
using UglyToad.PdfPig;

namespace Atril.Pdf;

public sealed record PdfItem(string Name, string Path, long Size);

/// <summary>What the page sees of a conversion.</summary>
public sealed record ConversionStatus(string Id, string State, string Stage, int Page, int Pages, IReadOnlyList<Check> Checks, string? Error, bool CanAdd);

public sealed record ConversionResult(string File, bool PdfDeleted, bool Recycled, string? KeptBecause);

/// <summary>
/// Converts PDF files of this computer to EPUB, one at a time, in three steps:
///   1. Start: reads the PDF, writes the EPUB in a temporary folder and checks it (EpubVerifier).
///   2. The page opens the EPUB in Atril's own reader, which is the last check.
///   3. Finish: copies the EPUB to the books folder and, only if every check passed, deletes the PDF.
/// Nothing is deleted if the page is closed or something fails halfway.
/// </summary>
public sealed partial class PdfConverter(LocalLibrary library)
{
    sealed class Job
    {
        public required string Id, Path, Epub, Name;
        public required long Length; public required DateTime Modified;
        public volatile string State = "running", Stage = "Reading the PDF";
        public volatile int Page, Pages;
        public volatile IReadOnlyList<Check> Checks = [];
        public volatile string? Error;
        public readonly CancellationTokenSource Cancel = new();
    }

    static readonly string TempDir = Path.Combine(Path.GetTempPath(), "Atril", "converting");
    readonly object gate = new();
    // Conversions being made or waiting for the page to finish or discard them
    readonly Dictionary<string, Job> jobs = [];

    public ConversionStatus Start(string path)
    {
        if (!path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(path)) throw new ConvertException("Only .pdf files can be converted.");
        var info = new FileInfo(Path.GetFullPath(path));
        if (!info.Exists) throw new FileNotFoundException();
        if (info.Length > 1L << 30) throw new ConvertException("The PDF is too big (more than 1 GB).");
        lock (gate)
        {
            if (jobs.Values.Any(j => j.State == "running")) throw new ConvertException("Another PDF is being converted. Wait for it to finish.");
            Directory.CreateDirectory(TempDir);
            foreach (var old in new DirectoryInfo(TempDir).EnumerateFiles("*.epub").Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1) && !jobs.ContainsKey(Path.GetFileNameWithoutExtension(f.Name))))
                try { old.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var id = Guid.NewGuid().ToString("N");
            var j = jobs[id] = new Job { Id = id, Path = info.FullName, Name = Path.GetFileNameWithoutExtension(info.Name), Epub = Path.Combine(TempDir, id + ".epub"), Length = info.Length, Modified = info.LastWriteTimeUtc };
            _ = Task.Factory.StartNew(() => Run(j), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return StatusOf(j);
        }
    }

    public ConversionStatus Status(string id) => StatusOf(Find(id));

    public string EpubPath(string id) => Find(id) is { State: "ready" or "rejected" } j ? j.Epub : throw new ConvertException("The EPUB isn't ready.");

    public void Cancel(string id)
    {
        lock (gate)
        {
            if (!jobs.TryGetValue(id, out var j)) return;
            j.Cancel.Cancel(); // if it's running, it deletes its own file when it stops
            if (j.State != "running") { Discard(j); jobs.Remove(id); }
        }
    }

    /// <summary>Adds the EPUB to the library and deletes the PDF if everything was right.</summary>
    /// <param name="opened">The page opened the EPUB with Atril's reader without problems.</param>
    public async Task<ConversionResult> FinishAsync(string id, bool opened, CancellationToken ct)
    {
        var j = Find(id);
        if (j.State is not ("ready" or "rejected") || j.Checks.Any(c => c is { Ok: false, Blocking: true })) throw new ConvertException("The EPUB isn't ready.");
        string file; byte[] hash;
        await using (var f = File.OpenRead(j.Epub))
        {
            hash = await SHA256.HashDataAsync(f, ct); f.Position = 0;
            file = await library.SaveAsync(f, j.Name + ".epub", null, ct);
        }

        string? kept = null; var recycled = false;
        if (j.State != "ready" || j.Checks.Count == 0 || j.Checks.Any(c => !c.Ok)) kept = "the check found problems";
        else if (!opened) kept = "the book couldn't be opened in Atril's reader";
        else
        {
            // The last looks before deleting: the copy in the library is the one that was checked, and the PDF is the one that was read
            await using (var saved = File.OpenRead(library.PathOf(file)))
                if (!(await SHA256.HashDataAsync(saved, ct)).AsSpan().SequenceEqual(hash)) kept = "the copy in the books folder isn't right";
            var pdf = new FileInfo(j.Path);
            if (kept is null && !pdf.Exists) kept = "it's no longer there";
            else if (kept is null && (pdf.Length != j.Length || pdf.LastWriteTimeUtc != j.Modified)) kept = "it changed while it was being converted";
            if (kept is null)
                try { recycled = Trash.Delete(j.Path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { kept = e is UnauthorizedAccessException ? "there's no permission to delete it" : e.Message; }
        }
        lock (gate) { Discard(j); jobs.Remove(id); }
        return new(file, kept is null, recycled, kept);
    }

    /// <summary>PDF files of a folder, for the page's file browser.</summary>
    public static List<PdfItem> List(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) return [];
        return new DirectoryInfo(folder).EnumerateFiles("*.pdf", new EnumerationOptions { IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive })
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).Select(f => new PdfItem(f.Name, f.FullName, f.Length)).ToList();
    }

    Job Find(string id) { lock (gate) return jobs.TryGetValue(id, out var j) ? j : throw new ConvertException("That conversion no longer exists."); }

    static ConversionStatus StatusOf(Job j) => new(j.Id, j.State, j.Stage, j.Page, j.Pages, j.Checks, j.Error, j.State is "ready" or "rejected" && !j.Checks.Any(c => c is { Ok: false, Blocking: true }));

    static void Discard(Job j) { try { File.Delete(j.Epub); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    static void Run(Job j)
    {
        try
        {
            j.Checks = Convert(j.Path, j.Epub, (stage, page, pages) => { j.Stage = stage; j.Pages = pages; j.Page = page; }, j.Cancel.Token);
            j.Cancel.Token.ThrowIfCancellationRequested();
            j.State = j.Checks.All(c => c.Ok) ? "ready" : "rejected";
        }
        catch (OperationCanceledException) { Discard(j); j.Error = "Canceled."; j.State = "failed"; }
        catch (ConvertException e) { Discard(j); j.Error = e.Message; j.State = "failed"; }
        catch (Exception e) { Discard(j); j.Error = "The PDF couldn't be converted: " + e.GetBaseException().Message; j.State = "failed"; }
    }

    /// <summary>Converts a PDF and checks the result. Doesn't touch the PDF.</summary>
    public static List<Check> Convert(string pdfPath, string epubPath, Action<string, int, int> progress, CancellationToken ct)
    {
        BookText book; Dictionary<int, PageLayout> pages;
        {
            var bytes = File.ReadAllBytes(pdfPath);
            using var pdfium = new Pdfium(bytes); // first: it tells apart damaged files and files with a password
            PdfDocument doc;
            try { doc = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true }); }
            catch (Exception e) when (e is not OutOfMemoryException) { throw new ConvertException("The PDF can't be read: " + e.Message); }
            using (doc)
            {
                var n = doc.NumberOfPages;
                if (n == 0) throw new ConvertException("The PDF has no pages.");
                pages = PdfLayout.ReadAll(doc, p => progress("Reading the PDF", p, n), ct).ToDictionary(p => p.Number);
                // A picture that fills a page behind its text is kept too, unless it's a decoration repeated on several pages
                foreach (var g in pages.Values.Where(p => p is { Background: not null, Ocr: false, ImageOnly: false }).GroupBy(p => p.Background).Where(g => g.Count() < 3))
                    foreach (var p in g)
                    {
                        var whole = new Box(0, 0, p.Width, p.Height);
                        p.Blocks.Insert(0, new Block { Box = whole, Figure = new Figure(whole, "", null) });
                    }
                var title = PdfLayout.Clean(doc.Information.Title).Trim();
                if (title.Length < 3 || NotATitle().IsMatch(title)) title = Path.GetFileNameWithoutExtension(pdfPath).Replace('_', ' ').Trim();
                var author = PdfLayout.Clean(doc.Information.Author).Trim();
                if (author.Length < 3 || NotAnAuthor().IsMatch(author)) author = "";
                book = PdfText.Build([.. pages.OrderBy(p => p.Key).Select(p => p.Value)], PdfLayout.Bookmarks(doc), title);
                progress("Writing the EPUB", 0, n);
                EpubWriter.Write(epubPath, book, title, author, pdfium, pages, p => progress("Writing the EPUB", p, n), ct);
            }
        }
        // From here on, everything is read again from disk
        using var original = new Pdfium(File.ReadAllBytes(pdfPath));
        return EpubVerifier.Verify(epubPath, original, book.Removed, new(pages.Values.Count(p => p.ImageOnly), pages.Values.Count(p => p.Ocr), pages.Values.Sum(p => p.Math)),
            p => progress("Checking the EPUB", p, original.PageCount), ct);
    }

    [GeneratedRegex(@"^(untitled|sin t[ií]tulo|document\d*|documento\d*|microsoft word.*|.*\.(docx?|html?|indd|pdf|qxd|tex|rtf|odt|pmd))$", RegexOptions.IgnoreCase)] private static partial Regex NotATitle();
    [GeneratedRegex(@"^(user|usuario|admin(istrator|istrador)?|owner|unknown|anonymous|.*@.*|https?:.*|www\..*)$", RegexOptions.IgnoreCase)] private static partial Regex NotAnAuthor();
}
