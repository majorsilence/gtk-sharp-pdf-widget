using System.Text;
using Majorsilence.PdfJs.Images;
using Xunit;

namespace Majorsilence.PdfJs.Tests;

public class PdfDocumentTests
{
    // Builds a file of 200 by 100 points from objects numbered from 4. Pages share the resources.
    private static byte[] CreatePdf(string resources, string extra, params string[] contents)
    {
        var objects = new SortedDictionary<int, string>
        {
            [1] = "<</Type/Catalog/Pages 2 0 R>>",
            [3] = $"<<{resources}>>"
        };
        var kids = new StringBuilder();
        for (int i = 0; i < contents.Length; i++)
        {
            objects[20 + 2 * i] = $"<</Type/Page/Parent 2 0 R/Resources 3 0 R/Contents {21 + 2 * i} 0 R{extra}>>";
            objects[21 + 2 * i] = $"<</Length {contents[i].Length}>>\nstream\n{contents[i]}\nendstream";
            kids.Append($"{20 + 2 * i} 0 R ");
        }

        objects[2] = $"<</Type/Pages/Kids[{kids}]/Count {contents.Length}/MediaBox[0 0 200 100]>>";
        var file = new StringBuilder("%PDF-1.7\n");
        var offsets = new Dictionary<int, int>();
        foreach (var (number, body) in objects)
        {
            offsets[number] = file.Length;
            file.Append($"{number} 0 obj\n{body}\nendobj\n");
        }

        int start = file.Length;
        file.Append("xref\n0 1\n0000000000 65535 f \n");
        foreach (var (number, offset) in offsets) file.Append($"{number} 1\n{offset:D10} 00000 n \n");
        file.Append($"trailer\n<</Size 100/Root 1 0 R>>\nstartxref\n{start}\n%%EOF");
        return Encoding.Latin1.GetBytes(file.ToString());
    }

    private const string Font = "/Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>>>";

    private static (int R, int G, int B) Pixel(PdfBitmap bitmap, int x, int y)
    {
        int i = y * bitmap.Stride + x * 4;
        return (bitmap.Pixels[i + 2], bitmap.Pixels[i + 1], bitmap.Pixels[i]);
    }

    [Fact]
    public void ReadsPageCountAndSize()
    {
        using var document = PdfDocument.Load(CreatePdf("", "", "", "", ""));
        Assert.Equal(3, document.PageCount);
        Assert.Equal((200, 100), (document.GetPage(2).Width, document.GetPage(2).Height));
    }

    [Fact]
    public void RecoversWithoutCrossReferences()
    {
        // Objects have to be found by looking for them when only the trailer is left.
        string text = Encoding.Latin1.GetString(CreatePdf("", "", "1 0 0 rg 0 0 200 100 re f"));
        int table = text.IndexOf("xref\n", StringComparison.Ordinal), trailer = text.IndexOf("trailer", StringComparison.Ordinal);
        using var document = PdfDocument.Load(Encoding.Latin1.GetBytes(text.Remove(table, trailer - table)));
        Assert.Equal((255, 0, 0), Pixel(document.GetPage(0).Render(), 50, 50));
    }

    [Fact]
    public void DrawsFromTheBottomLeft()
    {
        using var document = PdfDocument.Load(CreatePdf("", "", "0 0 1 rg 0 0 50 50 re f"));
        var bitmap = document.GetPage(0).Render(2);
        Assert.Equal((400, 200), (bitmap.Width, bitmap.Height));
        Assert.Equal((0, 0, 255), Pixel(bitmap, 20, 180));
        Assert.Equal((255, 255, 255), Pixel(bitmap, 20, 20));
    }

    [Fact]
    public void TurnsPages()
    {
        using var document = PdfDocument.Load(CreatePdf("", "/Rotate 90", "0 0 1 rg 0 0 50 50 re f"));
        var bitmap = document.GetPage(0).Render();
        Assert.Equal((100, 200), (bitmap.Width, bitmap.Height));
        Assert.Equal((0, 0, 255), Pixel(bitmap, 20, 20));
    }

    [Fact]
    public void BlendsWithOpacity()
    {
        using var document = PdfDocument.Load(CreatePdf("/ExtGState<</G<</ca 0.5>>>>", "", "/G gs 0 g 0 0 200 100 re f"));
        Assert.InRange(Pixel(document.GetPage(0).Render(), 50, 50).R, 126, 129);
    }

    [Fact]
    public void PlacesShadingsThatHaveABox()
    {
        const string shading = "/Shading<</S<</ShadingType 2/ColorSpace/DeviceRGB/BBox[100 0 200 100]/Coords[0 0 200 0]" +
            "/Function<</FunctionType 2/Domain[0 1]/N 1/C0[0 1 0]/C1[0 1 0]>>>>>>";
        using var document = PdfDocument.Load(CreatePdf(shading, "", "/S sh"));
        var bitmap = document.GetPage(0).Render();
        Assert.Equal((255, 255, 255), Pixel(bitmap, 50, 50));
        Assert.Equal((0, 255, 0), Pixel(bitmap, 150, 50));
    }

    [Fact]
    public void StopsAtFormsThatDrawThemselves()
    {
        const string form = "/Xf Do /Xf Do 1 0 0 rg 0 0 10 10 re f";
        var pdf = CreatePdf("/XObject<</Xf 21 0 R>>", "", "/Xf Do");
        string text = Encoding.Latin1.GetString(pdf).Replace("<</Length 6>>\nstream\n/Xf Do\n",
            $"<</Type/XObject/Subtype/Form/BBox[0 0 200 100]/Length {form.Length}>>\nstream\n{form}\n");
        using var document = PdfDocument.Load(Encoding.Latin1.GetBytes(text));
        Assert.Equal((255, 0, 0), Pixel(document.GetPage(0).Render(), 5, 95));
    }

    [Fact]
    public void ExtractsText()
    {
        using var document = PdfDocument.Load(CreatePdf(Font, "", "BT /F1 12 Tf 10 70 Td (Hello world) Tj 0 -50 Td (Below) Tj ET"));
        var page = document.GetPage(0);
        Assert.Equal("Hello world\nBelow", page.GetText());
        Assert.Equal("Below", page.GetText(0, 10, 200, 30));
        Assert.Contains(page.Render().Pixels, p => p < 100);
    }

    [Fact]
    public void TextNeverHasHalfACharacter()
    {
        // The codes are UTF-16 here: half a character on its own, and then both halves of one.
        const string font = "/Font<</F1<</Type/Font/Subtype/Type0/BaseFont/Helvetica/Encoding/Identity-H/ToUnicode/Identity-H" +
            "/DescendantFonts[<</Type/Font/Subtype/CIDFontType2/BaseFont/Helvetica/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>>>]>>>>";
        using var document = PdfDocument.Load(CreatePdf(font, "", "BT /F1 12 Tf 0 70 Td <D83DD83DDE00> Tj ET"));
        Assert.Equal("\ufffd\U0001F600", document.GetPage(0).GetText());
    }

    [Fact]
    public void FindsWordsAndLines()
    {
        using var document = PdfDocument.Load(CreatePdf(Font, "", "BT /F1 12 Tf 10 70 Td (Hello wide world) Tj 0 -50 Td (Below) Tj ET"));
        var layout = document.GetPage(0).GetLayout();
        Assert.Equal(21, layout.Length);
        // The baseline is 30 points from the top.
        Assert.True(layout.IsText(20, 26));
        Assert.False(layout.IsText(20, 50));
        var (start, end) = layout.GetWord(50, 26);
        Assert.Equal("wide", layout.GetText(start, end));
        (start, end) = layout.GetLine(50, 26);
        Assert.Equal("Hello wide world", layout.GetText(start, end));
    }

    [Fact]
    public void FindsTheNearestPosition()
    {
        using var document = PdfDocument.Load(CreatePdf(Font, "", "BT /F1 12 Tf 10 70 Td (Hello) Tj 0 -14 Td (A longer line of text) Tj ET"));
        var layout = document.GetPage(0).GetLayout();
        Assert.Equal(0, layout.GetPosition(0, 0));
        Assert.Equal(5, layout.GetPosition(90, 26));
        Assert.Equal(layout.Length, layout.GetPosition(190, 90));
        Assert.Equal(5, layout.GetPosition(0, 42));
    }

    [Fact]
    public void HighlightsEachLineOnce()
    {
        using var document = PdfDocument.Load(CreatePdf(Font, "", "BT /F1 12 Tf 10 70 Td (Hello world) Tj 0 -50 Td (Below) Tj ET"));
        var layout = document.GetPage(0).GetLayout();
        var areas = layout.GetRectangles(6, 13);
        Assert.Equal(2, areas.Count);
        Assert.InRange(areas[0].X, 35, 45);
        Assert.InRange(areas[0].Y, 18, 22);
        Assert.InRange(areas[1].Y, 68, 72);
        Assert.Equal("world\nBe", layout.GetText(6, 13));
    }

    [Theory]
    // The matrix places a red pixel to the left of a blue one.
    [InlineData("", "40 0 0 20 30 50", 30, 30, 40, 20, 2, 1, true)]
    [InlineData("", "-40 0 0 20 70 50", 30, 30, 40, 20, 2, 1, false)]
    [InlineData("", "0 40 -20 0 50 30", 30, 30, 20, 40, 1, 2, false)]
    [InlineData("/Rotate 90", "40 0 0 20 30 50", 50, 30, 20, 40, 1, 2, true)]
    public void FindsImages(string extra, string matrix, double x, double y, double w, double h, int width, int height, bool redFirst)
    {
        using var document = PdfDocument.Load(CreatePdf("", extra, $"q {matrix} cm BI /W 2 /H 1 /CS /RGB /BPC 8 /F /AHx ID FF00000000FF> EI Q"));
        var page = document.GetPage(0);
        var image = page.GetLayout().GetImage(x + 5, y + 5)!;
        Assert.Null(page.GetLayout().GetImage(x - 5, y + 5));
        Assert.Equal(new PdfRectangle(x, y, w, h), image.Bounds);
        var bitmap = image.GetBitmap();
        Assert.Equal((width, height), (bitmap.Width, bitmap.Height));
        var (first, last) = (Pixel(bitmap, 0, 0), Pixel(bitmap, width - 1, height - 1));
        Assert.Equal(redFirst ? (255, 0, 0) : (0, 0, 255), first);
        Assert.Equal(redFirst ? (0, 0, 255) : (255, 0, 0), last);
        // It looks the same on the page.
        Assert.Equal(first, Pixel(page.Render(), (int)x + 3, (int)y + 3));
    }

    [Fact]
    public void SavesACopy()
    {
        var bytes = CreatePdf("", "", "");
        string path = Path.GetTempFileName();
        try
        {
            using (var document = PdfDocument.Load(bytes)) document.Save(path);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RejectsWhatIsNotAPdf() => Assert.ThrowsAny<Exception>(() => PdfDocument.Load("not a PDF"u8.ToArray()));

    [Fact]
    public void DecodesGroup4Fax()
    {
        // A line of four white, four black and four white pixels: horizontal mode, the two lengths, then no change from
        // the line above. The end of block follows.
        string bits = "001" + "1011" + "011" + "1" + "000000000001000000000001";
        bits = bits.PadRight((bits.Length + 7) / 8 * 8, '0');
        var data = Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2)).ToArray();
        var result = CcittDecoder.Decode(data, new CcittOptions { K = -1, Columns = 12, Rows = 1 }, 2);
        Assert.Equal(new byte[] { 0xf0, 0xf0 }, result);
    }
}
