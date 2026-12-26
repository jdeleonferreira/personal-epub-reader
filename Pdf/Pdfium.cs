using System.Runtime.InteropServices;
using System.Text;

namespace Atril.Pdf;

/// <summary>An image without transparency: 3 bytes per pixel (R, G, B), rows from top to bottom.</summary>
public sealed record RgbImage(int Width, int Height, byte[] Pixels);

/// <summary>
/// The part of PDFium (the PDF engine of Chrome, BSD license) that Atril needs: drawing a page area as an image
/// and reading a page's text. The converter takes its text from another library (PdfPig), so the text read
/// here is a second opinion used to check the finished EPUB.
/// </summary>
public sealed class Pdfium : IDisposable
{
    // PDFium isn't thread safe: every call goes through this lock
    static readonly object Gate = new();
    static bool started;

    IntPtr doc;
    readonly GCHandle data;
    public int PageCount { get; }

    public Pdfium(byte[] pdf)
    {
        data = GCHandle.Alloc(pdf, GCHandleType.Pinned);
        lock (Gate)
        {
            if (!started) { FPDF_InitLibrary(); started = true; }
            doc = FPDF_LoadMemDocument64(data.AddrOfPinnedObject(), (nuint)pdf.LongLength, null);
            var error = doc == IntPtr.Zero ? FPDF_GetLastError() : 0;
            if (doc == IntPtr.Zero)
            {
                data.Free();
                throw new ConvertException(error == 4 ? "This PDF is protected with a password." : "The PDF is damaged or isn't really a PDF.");
            }
            PageCount = FPDF_GetPageCount(doc);
        }
    }

    T WithPage<T>(int number, Func<IntPtr, T> action)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(doc == IntPtr.Zero, this);
            var page = FPDF_LoadPage(doc, number - 1);
            if (page == IntPtr.Zero) throw new ConvertException($"Page {number} of the PDF can't be read.");
            try { return action(page); }
            finally { FPDF_ClosePage(page); }
        }
    }

    /// <summary>Page size in points, as displayed (rotation and crop applied).</summary>
    public (double Width, double Height) PageSize(int number) =>
        WithPage(number, p => ((double)FPDF_GetPageWidthF(p), (double)FPDF_GetPageHeightF(p)));

    /// <summary>Text of a page, only what falls inside the visible page. Words split by a hyphen at the end of a line are joined.</summary>
    public string PageText(int number) => WithPage(number, page =>
    {
        double w = FPDF_GetPageWidthF(page), h = FPDF_GetPageHeightF(page);
        var text = FPDFText_LoadPage(page);
        if (text == IntPtr.Zero) return "";
        try
        {
            var n = FPDFText_CountChars(text);
            var s = new StringBuilder(n);
            for (var i = 0; i < n; i++)
            {
                var c = FPDFText_GetUnicode(text, i);
                if (c is 2 or 0xFFFE) // how PDFium marks a hyphen that splits a word
                {
                    while (i + 1 < n && FPDFText_GetUnicode(text, i + 1) is 13 or 10) i++;
                    continue;
                }
                if (c == 0 || c > 0x10FFFF) continue;
                if (c > 32 && FPDFText_GetCharBox(text, i, out var l, out var r, out var b, out var t) != 0 && r > l)
                {
                    // Box in page space → displayed space, to leave out text outside the visible page
                    FPDF_PageToDevice(page, 0, 0, 10000, 10000, 0, (l + r) / 2, (b + t) / 2, out var x, out var y);
                    if (x < 0 || y < 0 || x > 10000 || y > 10000) continue;
                }
                if (c is >= 0xD800 and <= 0xDFFF) s.Append((char)c); // PDFium may return surrogates one by one
                else s.Append(char.ConvertFromUtf32((int)c));
            }
            return s.ToString();
        }
        finally { FPDFText_ClosePage(text); }
    });

    /// <summary>Draws an area of the page. Coordinates in points from the top left corner of the displayed page.</summary>
    public RgbImage Render(int number, double left, double top, double width, double height, double scale) => WithPage(number, page =>
    {
        double pw = FPDF_GetPageWidthF(page), ph = FPDF_GetPageHeightF(page);
        int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
        var bmp = FPDFBitmap_Create(w, h, 0);
        if (bmp == IntPtr.Zero) throw new ConvertException($"Not enough memory to draw page {number}.");
        try
        {
            FPDFBitmap_FillRect(bmp, 0, 0, w, h, 0xFFFFFFFF);
            const int annotations = 1;
            FPDF_RenderPageBitmap(bmp, page, (int)Math.Round(-left * scale), (int)Math.Round(-top * scale),
                (int)Math.Round(pw * scale), (int)Math.Round(ph * scale), 0, annotations);
            var stride = FPDFBitmap_GetStride(bmp);
            var buffer = FPDFBitmap_GetBuffer(bmp);
            var row = new byte[stride];
            var rgb = new byte[w * h * 3];
            for (int y = 0, o = 0; y < h; y++)
            {
                Marshal.Copy(buffer + y * stride, row, 0, stride);
                for (var x = 0; x < w; x++) { rgb[o++] = row[x * 4 + 2]; rgb[o++] = row[x * 4 + 1]; rgb[o++] = row[x * 4]; }
            }
            return new RgbImage(w, h, rgb);
        }
        finally { FPDFBitmap_Destroy(bmp); }
    });

    public void Dispose()
    {
        lock (Gate)
        {
            if (doc == IntPtr.Zero) return;
            FPDF_CloseDocument(doc); doc = IntPtr.Zero;
            data.Free();
        }
    }

    const string Lib = "pdfium";
    [DllImport(Lib)] static extern void FPDF_InitLibrary();
    [DllImport(Lib)] static extern IntPtr FPDF_LoadMemDocument64(IntPtr data, nuint size, [MarshalAs(UnmanagedType.LPStr)] string? password);
    [DllImport(Lib)] static extern void FPDF_CloseDocument(IntPtr doc);
    // C "unsigned long": 32 bits on Windows, 64 on the others; the values fit in 32 bits
    [DllImport(Lib)] static extern uint FPDF_GetLastError();
    [DllImport(Lib)] static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport(Lib)] static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
    [DllImport(Lib)] static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(Lib)] static extern float FPDF_GetPageWidthF(IntPtr page);
    [DllImport(Lib)] static extern float FPDF_GetPageHeightF(IntPtr page);
    [DllImport(Lib)] static extern int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, out int x, out int y);
    [DllImport(Lib)] static extern IntPtr FPDFBitmap_Create(int width, int height, int alpha);
    [DllImport(Lib)] static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Lib)] static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);
    [DllImport(Lib)] static extern int FPDFBitmap_GetStride(IntPtr bitmap);
    [DllImport(Lib)] static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport(Lib)] static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [DllImport(Lib)] static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport(Lib)] static extern void FPDFText_ClosePage(IntPtr text);
    [DllImport(Lib)] static extern int FPDFText_CountChars(IntPtr text);
    [DllImport(Lib)] static extern uint FPDFText_GetUnicode(IntPtr text, int index);
    [DllImport(Lib)] static extern int FPDFText_GetCharBox(IntPtr text, int index, out double left, out double right, out double bottom, out double top);
}
