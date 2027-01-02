using System.Text;
using Majorsilence.PdfJs.Core;
using SkiaSharp;
using Xunit;

namespace Majorsilence.PdfJs.Tests;

public class PdfEditingTests
{
    // Builds a file of 200 by 100 points whose first objects are the catalog, the page tree and the page.
    private static byte[] CreatePdf(string catalog, string page, params string[] others)
    {
        string[] objects = [$"<</Type/Catalog/Pages 2 0 R{catalog}>>", "<</Type/Pages/Kids[3 0 R]/Count 1/MediaBox[0 0 200 100]>>", $"<</Type/Page/Parent 2 0 R{page}>>", .. others];
        var file = new StringBuilder("%PDF-1.7\n");
        var table = new StringBuilder($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        for (int i = 0; i < objects.Length; i++)
        {
            table.Append($"{file.Length:D10} 00000 n \n");
            file.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        int start = file.Length;
        file.Append(table).Append($"trailer\n<</Size {objects.Length + 1}/Root 1 0 R/Info<</Title(Plan \\(A\\))/CreationDate(D:20240305101112+02'00')/Team(Blue)>>>>\nstartxref\n{start}\n%%EOF");
        return Encoding.Latin1.GetBytes(file.ToString());
    }

    private static string Stream(string content) => $"<</Length {content.Length}>>\nstream\n{content}\nendstream";

    private static (int R, int G, int B) Pixel(PdfDocument document, int x, int y)
    {
        var bitmap = document.GetPage(0).Render();
        int i = y * bitmap.Stride + x * 4;
        return (bitmap.Pixels[i + 2], bitmap.Pixels[i + 1], bitmap.Pixels[i]);
    }

    private static int CountDark(PdfDocument document, PdfRectangle area)
    {
        var bitmap = document.GetPage(0).Render();
        int count = 0;
        for (int y = (int)area.Y + 2; y < area.Y + area.Height - 2; y++)
            for (int x = (int)area.X + 2; x < area.X + area.Width - 2; x++)
                if (bitmap.Pixels[y * bitmap.Stride + x * 4 + 1] < 128) count++;
        return count;
    }

    private static PdfDocument Reopen(PdfDocument document) => PdfDocument.Load(document.ToArray());

    private static byte[] CreateForm() => CreatePdf("/AcroForm<</Fields[4 0 R 5 0 R 6 0 R 9 0 R 10 0 R]/DA(/Helv 0 Tf 0 g)>>", "/Annots[4 0 R 5 0 R 7 0 R 8 0 R 9 0 R 10 0 R]",
        "<</Subtype/Widget/FT/Tx/T(name)/Rect[10 70 110 90]/V(Old)/DV(First)/TU(Your name)>>",
        "<</Subtype/Widget/FT/Btn/T(agree)/Rect[120 70 140 90]/AS/Off/MK<</CA(4)>>/AP<</N<</Yes 11 0 R/Off 12 0 R>>>>>>",
        "<</FT/Btn/Ff 49152/T(size)/Kids[7 0 R 8 0 R]/V/S>>",
        "<</Subtype/Widget/Parent 6 0 R/Rect[10 40 30 60]/AS/S/AP<</N<</S 11 0 R/Off 12 0 R>>>>>>",
        "<</Subtype/Widget/Parent 6 0 R/Rect[40 40 60 60]/AS/Off/AP<</N<</L 11 0 R/Off 12 0 R>>>>>>",
        "<</Subtype/Widget/FT/Ch/Ff 131072/T(color)/Rect[70 40 130 60]/Opt[[(r)(Red)][(g)(Green)]]/V(r)>>",
        "<</Subtype/Widget/FT/Ch/Ff 2097152/T(days)/Rect[140 10 190 60]/Opt[(Mon)(Tue)(Wed)]>>",
        "<</Type/XObject/Subtype/Form/BBox[0 0 20 20]/Length 26>>\nstream\n0 0 1 rg 0 0 20 20 re f   \nendstream",
        "<</Type/XObject/Subtype/Form/BBox[0 0 20 20]/Length 0>>\nstream\n\nendstream");

    [Fact]
    public void ReadsFormFields()
    {
        using var document = PdfDocument.Load(CreateForm());
        Assert.Equal(["name", "agree", "size", "color", "days"], document.FormFields.Select(f => f.Name));
        Assert.Equal([PdfFormFieldType.Text, PdfFormFieldType.CheckBox, PdfFormFieldType.RadioButton, PdfFormFieldType.ComboBox, PdfFormFieldType.ListBox], document.FormFields.Select(f => f.Type));
        Assert.Equal(["Old", "", "S", "r", ""], document.FormFields.Select(f => f.Value));
        var name = document.FindFormField("name")!;
        Assert.Equal(("Your name", new PdfRectangle(10, 10, 100, 20)), (name.Description, name.Widgets[0].Bounds));
        Assert.Equal(new PdfFormOption("g", "Green"), document.FindFormField("color")!.Options[1]);
        Assert.False(document.HasChanges);
    }

    [Fact]
    public void FillsInAndSavesForms()
    {
        using var document = PdfDocument.Load(CreateForm());
        var changed = new List<int>();
        document.Changed += (_, e) => changed.AddRange(e.Pages);
        document.FindFormField("name")!.Value = "WWWW (é)";
        document.FindFormField("agree")!.Widgets[0].Click();
        document.FindFormField("size")!.Value = "L";
        document.FindFormField("color")!.Value = "g";
        document.FindFormField("days")!.SetValues(["Mon", "Wed"]);
        Assert.Equal([0, 0, 0, 0, 0], changed);

        using var saved = Reopen(document);
        foreach (var each in new[] { document, saved })
        {
            Assert.Equal(["WWWW (é)", "Yes", "L", "g", "Mon"], each.FormFields.Select(f => f.Value));
            Assert.Equal(["Mon", "Wed"], each.FindFormField("days")!.Values);
            Assert.True(CountDark(each, each.FindFormField("name")!.Widgets[0].Bounds) > 50);
            Assert.Equal((0, 0, 255), Pixel(each, 130, 20));
            Assert.Equal((255, 255, 255), Pixel(each, 20, 50));
            Assert.Equal((0, 0, 255), Pixel(each, 50, 50));
        }

        // The old contents are still there, before what was added.
        Assert.True(document.ToArray().AsSpan().StartsWith(CreateForm()));
    }

    [Fact]
    public void ResetsAndEmptiesFields()
    {
        using var document = PdfDocument.Load(CreateForm());
        var name = document.FindFormField("name")!;
        name.Value = "";
        Assert.Equal("", name.Value);
        using (var saved = Reopen(document)) Assert.Equal("", saved.FindFormField("name")!.Value);
        name.Reset();
        Assert.Equal("First", name.Value);
        var agree = document.FindFormField("agree")!;
        agree.Widgets[0].Click();
        agree.Widgets[0].Click();
        Assert.False(agree.Widgets[0].IsOn);
        Assert.Throws<ArgumentException>(() => document.FindFormField("color")!.Value = "blue");
        Assert.Throws<ArgumentException>(() => document.FindFormField("color")!.SetValues(["r", "g"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/Rotate 90")]
    [InlineData("/Rotate 180/CropBox[20 10 180 90]")]
    [InlineData("/Rotate 270/UserUnit 2")]
    public void AddsAnnotationsWhereTheyAreSeen(string page)
    {
        using var image = new SKBitmap(4, 2);
        image.Erase(SKColors.Red);
        image.SetPixel(0, 0, SKColors.Blue);
        image.SetPixel(0, 1, SKColors.Blue);
        using var document = PdfDocument.Load(CreatePdf("", page));
        var first = document.GetPage(0);
        first.AddHighlight([new PdfRectangle(5, 5, 20, 10)], new PdfColor(255, 255, 0), contents: "Look");
        first.AddInk([[(40, 10), (60, 10)]], new PdfColor(0, 128, 0), 6, author: "Zoë");
        first.AddImage(new PdfRectangle(5, 30, 40, 20), image.Encode(SKEncodedImageFormat.Png, 100).ToArray());
        first.AddText(new PdfRectangle(5, 55, 70, 20), "HHHH", new PdfColor(0, 0, 0), 12);

        using var saved = Reopen(document);
        foreach (var each in new[] { document, saved })
        {
            Assert.Equal((255, 255, 0), Pixel(each, 15, 10));
            Assert.Equal((0, 128, 0), Pixel(each, 50, 10));
            // The image is upright: blue on its left.
            Assert.Equal((0, 0, 255), Pixel(each, 8, 40));
            Assert.Equal((255, 0, 0), Pixel(each, 40, 40));
            Assert.True(CountDark(each, new PdfRectangle(5, 53, 40, 20)) > 50);
            var all = each.GetPage(0).GetAnnotations();
            Assert.Equal(["Highlight", "Ink", "Stamp", "FreeText"], all.Select(a => a.Type));
            Assert.Equal(("Look", "Zoë", "HHHH"), (all[0].Contents, all[1].Author, all[3].Contents));
            Assert.Equal(5, all[0].Bounds.X, 2);
            Assert.Equal(20, all[0].Bounds.Width, 2);
        }

        saved.GetPage(0).GetAnnotations()[0].Remove();
        using var again = Reopen(saved);
        Assert.Equal(3, again.GetPage(0).GetAnnotations().Count);
        Assert.Equal((255, 255, 255), Pixel(again, 15, 10));
    }

    [Fact]
    public void ReadsInformation()
    {
        using var document = PdfDocument.Load(CreatePdf(
            "/Lang(en-CA)/Outlines 4 0 R/PageLabels<</Nums[0<</S/r/St 4/P(x-)>>]>>/Names<</Dests<</Names[(there)[3 0 R/XYZ 10 80 null]]>>/EmbeddedFiles<</Names[(a)6 0 R]>>>>",
            "/Annots[<</Subtype/Link/Rect[10 10 50 20]/A<</S/URI/URI(https://example.com/)>>>><</Subtype/Link/Rect[60 10 90 20]/Dest(there)>>]",
            "<</First 5 0 R/Last 5 0 R>>", "<</Title(Start)/Parent 4 0 R/Dest[3 0 R/Fit]/F 2>>", "<</Type/Filespec/F(a.txt)/EF<</F 7 0 R>>>>", Stream("Hello")));
        var info = document.Info;
        Assert.Equal(("Plan (A)", "Blue", "1.7", "en-CA", false), (info.Title, info.Custom["Team"], info.Version, info.Language, info.IsEncrypted));
        Assert.Equal(new DateTimeOffset(2024, 3, 5, 10, 11, 12, TimeSpan.FromHours(2)), info.CreationDate);
        var item = Assert.Single(document.Outline);
        Assert.Equal(("Start", true, 0), (item.Title, item.IsBold, item.Target!.Destination!.PageIndex));
        Assert.Equal("x-iv", document.GetPageLabel(0));
        var place = document.FindDestination("there")!;
        Assert.Equal((0, 10.0, 20.0), (place.PageIndex, place.X, place.Y));
        var file = Assert.Single(document.Attachments);
        Assert.Equal(("a.txt", "Hello"), (file.Name, Encoding.UTF8.GetString(file.GetContent())));
        var links = document.GetPage(0).GetLinks();
        Assert.Equal(("https://example.com/", new PdfRectangle(10, 80, 40, 10)), (links[0].Target.Uri, links[0].Bounds));
        Assert.Equal(place, links[1].Target.Destination);
    }

    [Fact]
    public void ReadsStructure()
    {
        using var document = PdfDocument.Load(CreatePdf("/StructTreeRoot<</RoleMap<</Title/H1>>/K[5 0 R]>>",
            "/Contents 4 0 R/Resources<</Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>>>>>",
            Stream("BT /F1 10 Tf 10 80 Td /H1 <</MCID 0>> BDC (Big) Tj EMC 0 -20 Td /P <</MCID 1>> BDC (Body) Tj EMC ET"),
            "<</S/Document/Lang(en)/K[6 0 R 7 0 R 8 0 R]>>", "<</S/Title/Pg 3 0 R/K 0>>", "<</S/P/Pg 3 0 R/K[1 <</S/Figure/Alt(A cat)/K<</Type/OBJR/Obj 4 0 R>>>>]>>",
            "<</S/P/Pg 1 0 R/K 0>>"));
        var top = Assert.Single(document.GetPage(0).GetStructure());
        Assert.Equal(("Document", "en"), (top.Role, top.Language));
        Assert.Equal([("H1", "Big"), ("P", "Body")], top.Children.Select(c => (c.Role, c.Text)));
        Assert.Equal(("Figure", "A cat"), (top.Children[1].Children[0].Role, top.Children[1].Children[0].AlternateText));
    }

    private static PdfPageLayout Layout(string content, out PdfDocument document)
    {
        document = PdfDocument.Load(CreatePdf("", "/Contents 4 0 R/Resources<</Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>>>>>", Stream(content)));
        return document.GetPage(0).GetLayout();
    }

    [Fact]
    public void FindsText()
    {
        var layout = Layout("BT /F1 10 Tf 10 80 Td (The Caf\\351 is a hyphen-) Tj 0 -15 Td (ated cafeteria, as) Tj 0 -15 Td (is the cafe) Tj ET", out var document);
        using var _ = document;
        string[] Find(string text, PdfFindOptions options = PdfFindOptions.None) => layout.Find(text, options).Select(f => layout.GetText(f.Start, f.End)).ToArray();
        Assert.Equal(["Café", "cafe", "cafe"], Find("CAFE"));
        Assert.Equal(["Café", "cafe"], Find("cafe", PdfFindOptions.WholeWords));
        Assert.Equal(["cafe", "cafe"], Find("cafe", PdfFindOptions.MatchDiacritics));
        Assert.Equal(["Caf"], Find("Caf", PdfFindOptions.MatchCase));
        Assert.Single(Find("hyphenated"));
        Assert.Single(Find("as is"));
        Assert.Empty(Find("nothing"));
        Assert.Empty(Find(" "));
    }

    [Fact]
    public void PutsRightToLeftTextInReadingOrder()
    {
        string Read(string seen) => string.Concat(Bidi.Reorder(seen.Select(c => c.ToString()).ToList()).Select(c => c.Text));
        Assert.Equal("\u05d0\u05d1 (12) \u05d2", Read("\u05d2 (12) \u05d1\u05d0"));
        Assert.Equal("abc \u05d0\u05d1 def", Read("abc \u05d1\u05d0 def"));
    }

    [Fact]
    public void JoinsArabicLetters()
    {
        // Beh, yeh and teh: at the start, in the middle and at the end.
        Assert.Equal("\ufe91\ufef4\ufe96", ArabicForms.Shape("\u0628\u064a\u062a"));
        // Lam and alef are one, also after another letter; dal does not join to what follows.
        Assert.Equal("\ufefb \ufeb3\ufefc \ufea9\ufe8f", ArabicForms.Shape("\u0644\u0627 \u0633\u0644\u0627 \u062f\u0628"));
    }

    [Fact]
    public void ReadsTextDrawnTwiceOnce()
    {
        var layout = Layout("BT /F1 10 Tf 10 80 Td (Bold) Tj ET BT /F1 10 Tf 10.3 80 Td (Bold) Tj ET", out var document);
        using var _ = document;
        Assert.Equal("Bold", layout.GetText(0, layout.Length));
    }

    [Fact]
    public void ScalesByTheUserUnit()
    {
        using var document = PdfDocument.Load(CreatePdf("", "/UserUnit 2/Contents 4 0 R", Stream("1 0 0 rg 0 0 50 50 re f")));
        Assert.Equal((400, 200), (document.GetPage(0).Width, document.GetPage(0).Height));
        Assert.Equal((255, 0, 0), Pixel(document, 90, 110));
        Assert.Equal((255, 255, 255), Pixel(document, 110, 110));
    }

    [Theory]
    [InlineData("true", 255, 128, 128)]
    [InlineData("false", 191, 128, 64)]
    public void KnocksOutWhatIsBelowInAGroup(string knockout, int red, int green, int blue)
    {
        // Red at a half over green at a half, over the white page.
        const string group = "/GS gs 0 1 0 rg 0 0 200 100 re f 1 0 0 rg 0 0 200 100 re f";
        using var document = PdfDocument.Load(CreatePdf("", "/Contents 4 0 R/Resources<</XObject<</X 5 0 R>>>>", Stream("/X Do"),
            $"<</Type/XObject/Subtype/Form/BBox[0 0 200 100]/Group<</S/Transparency/K {knockout}>>/Resources<</ExtGState<</GS<</ca .5>>>>>>/Length {group.Length}>>\nstream\n{group}\nendstream"));
        var (r, g, b) = Pixel(document, 50, 50);
        Assert.InRange(r, red - 2, red + 2);
        Assert.InRange(g, green - 2, green + 2);
        Assert.InRange(b, blue - 2, blue + 2);
    }
}
