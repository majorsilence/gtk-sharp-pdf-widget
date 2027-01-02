/* Copyright 2012 Mozilla Foundation
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 *
 * Ported from JavaScript to C# and modified; see NOTICE.md.
 */
using System.Globalization;

namespace Majorsilence.PdfJs.Core;

/// <summary>Reads what a document says about itself as a whole: its outline, links, page labels and attachments.</summary>
internal sealed class Catalog
{
    private const int MaxOutlineItems = 100_000;

    private readonly XRef xref;
    private readonly PdfDocument document;
    private readonly Dictionary<string, int> pageNumbers = new();
    private readonly int pageCount;
    private Dictionary<string, object?>? destinations;

    public Catalog(PdfDocument document, XRef xref, IReadOnlyList<Dict> pages)
    {
        this.document = document;
        this.xref = xref;
        pageCount = pages.Count;
        for (int i = 0; i < pages.Count; i++)
            if (pages[i].ObjId is { } id) pageNumbers.TryAdd(id, i);
    }

    private Dict Root => xref.Root;

    // Damaged parts are left out, so that the rest can still be used.
    private static T Try<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (XRef.IsRecoverable(ex) || ex is ArgumentException or InvalidCastException)
        {
            return fallback;
        }
    }

    private static string? Text(Dict? dict, string key) => dict?.Get(key) is string value ? PdfText.Decode(value) : null;

    public PdfDocumentInfo ReadInfo() => Try(() =>
    {
        var info = Try(() => xref.Trailer.Get("Info") as Dict, null);
        var custom = new Dictionary<string, string>();
        foreach (string key in info?.Keys ?? [])
        {
            if (key is "Title" or "Author" or "Subject" or "Keywords" or "Creator" or "Producer" or "CreationDate" or "ModDate" or "Trapped") continue;
            string? value = Try(() => info!.Get(key), null) switch
            {
                string text => PdfText.Decode(text),
                Name name => name.Value,
                bool flag => flag ? "true" : "false",
                int number => PdfText.Number(number),
                double number => PdfText.Number(number),
                _ => null
            };
            if (value is not null) custom[key] = value;
        }

        string? T(string key) => Try(() => Text(info, key), null);
        string? version = Try(() => Root.GetName("Version"), null);
        return new PdfDocumentInfo
        {
            Title = T("Title"), Author = T("Author"), Subject = T("Subject"), Keywords = T("Keywords"), Creator = T("Creator"), Producer = T("Producer"),
            CreationDate = ParseDate(T("CreationDate")), ModificationDate = ParseDate(T("ModDate")), Custom = custom,
            Version = version is { Length: 3 } && version[1] == '.' ? version : xref.HeaderVersion, Language = Try(() => Text(Root, "Lang"), null),
            IsEncrypted = xref.Trailer.Has("Encrypt"), Permissions = Try(ReadPermissions, PdfPermissions.All),
            Metadata = Try(() => Root.Get("Metadata") is BaseStream stream ? ReadXml(stream) : null, null)
        };
    }, new PdfDocumentInfo());

    private PdfPermissions ReadPermissions() =>
        xref.Trailer.Get("Encrypt") is Dict encrypt && encrypt.Has("P") ? (PdfPermissions)(unchecked((int)(long)encrypt.GetNumber("P")) & (int)PdfPermissions.All) : PdfPermissions.All;

    private static string ReadXml(BaseStream stream)
    {
        stream.Reset();
        using var reader = new StreamReader(new MemoryStream(stream.GetBytes().ToArray()));
        return reader.ReadToEnd();
    }

    /// <summary>Reads a date such as D:20270101120000+01'00'.</summary>
    internal static DateTimeOffset? ParseDate(string? text)
    {
        if (text is null) return null;
        if (text.StartsWith("D:", StringComparison.Ordinal)) text = text[2..];
        int digits = 0;
        while (digits < text.Length && digits < 14 && char.IsAsciiDigit(text[digits])) digits++;
        if (digits < 4) return null;
        int Part(int start, int length, int fallback, int low, int high) =>
            digits >= start + length && int.Parse(text.AsSpan(start, length), CultureInfo.InvariantCulture) is var value && value >= low && value <= high ? value : fallback;
        int year = Part(0, 4, 1, 1, 9999), month = Part(4, 2, 1, 1, 12), day = Part(6, 2, 1, 1, DateTime.DaysInMonth(year, month));
        var offset = TimeSpan.Zero;
        var zone = text.AsSpan(digits);
        if (zone.Length >= 3 && zone[0] is '+' or '-' && int.TryParse(zone.Slice(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int hours) && hours <= 13)
        {
            var rest = zone[3..].TrimStart('\'');
            int minutes = rest.Length >= 2 && int.TryParse(rest[..2], NumberStyles.None, CultureInfo.InvariantCulture, out int m) && m < 60 ? m : 0;
            offset = new TimeSpan(hours, minutes, 0) * (zone[0] == '-' ? -1 : 1);
        }

        var date = new DateTime(year, month, day, Part(8, 2, 0, 0, 23), Part(10, 2, 0, 0, 59), Part(12, 2, 0, 0, 59), DateTimeKind.Unspecified);
        // Near the first and last year, the offset can lead out of range.
        return year is 1 or 9999 ? new DateTimeOffset(date, TimeSpan.Zero) : new DateTimeOffset(date, offset);
    }

    public List<PdfOutlineItem> ReadOutline()
    {
        var items = new List<PdfOutlineItem>();
        var seen = new HashSet<Ref>();
        var queue = new Queue<(Ref Item, List<PdfOutlineItem> Siblings)>();
        void Add(object? raw, List<PdfOutlineItem> siblings)
        {
            if (raw is Ref reference && seen.Count < MaxOutlineItems && seen.Add(reference)) queue.Enqueue((reference, siblings));
        }

        Add(Try(() => Root.GetDict("Outlines")?.GetRaw("First"), null), items);
        while (queue.TryDequeue(out var entry))
        {
            if (Try(() => xref.Fetch(entry.Item) as Dict, null) is not { } dict) continue;
            var children = new List<PdfOutlineItem>();
            int flags = Try(() => dict.GetInt("F"), 0);
            entry.Siblings.Add(new PdfOutlineItem
            {
                Title = Try(() => Text(dict, "Title"), null) ?? "", Target = Try(() => ReadTarget(dict), null), Children = children,
                IsItalic = (flags & 1) != 0, IsBold = (flags & 2) != 0, IsOpen = Try(() => dict.GetInt("Count"), 0) > 0
            });
            Add(dict.GetRaw("First"), children);
            Add(dict.GetRaw("Next"), entry.Siblings);
        }

        return items;
    }

    /// <summary>Finds where an outline item, link or button leads, or returns null if that is nowhere known.</summary>
    public PdfLinkTarget? ReadTarget(Dict dict)
    {
        object? action = dict.Get("A") as Dict;
        object? destination = null;
        if (action is null)
        {
            // Some files have an action where there should be a destination.
            if (dict.Has("Dest")) (action, destination) = (dict.Get("Dest") as Dict, dict.Get("Dest"));
            else if (dict.GetDict("AA") is { } triggers) action = triggers.Get("D") ?? triggers.Get("U");
        }

        if (action is Dict { } steps)
        {
            switch (steps.GetName("S"))
            {
                case "URI":
                    return (steps.Get("URI") switch { string text => text, Name name => "/" + name.Value, _ => null }) is { } uri ? new PdfLinkTarget { Uri = ResolveUri(uri) } : null;
                case "GoTo":
                    destination = steps.Get("D");
                    break;
                case "GoToR" or "Launch":
                    string? file = steps.Get("F") switch { Dict spec => GetFileName(spec), string name => PdfText.Decode(name), _ => null };
                    return string.IsNullOrEmpty(file) ? null : new PdfLinkTarget { File = file };
                case "GoToE":
                    return steps.GetDict("T") is { } target && target.GetName("R") == "C" && Text(target, "N") is { } attachment ? new PdfLinkTarget { Attachment = attachment } : null;
                case "Named":
                    return steps.GetName("N") is { } command ? new PdfLinkTarget { NamedAction = command } : null;
                default:
                    return null;
            }
        }

        return ReadDestination(destination) is { } place ? new PdfLinkTarget { Destination = place } : null;
    }

    private string ResolveUri(string uri)
    {
        // Addresses are ASCII, but some files have UTF-8 in them.
        if (uri.Any(c => c > '~'))
        {
            var bytes = System.Text.Encoding.Latin1.GetBytes(uri);
            uri = uri.StartsWith('\u00fe') || uri.StartsWith('\u00ff') ? PdfText.Decode(uri) : System.Text.Encoding.UTF8.GetString(bytes);
        }

        uri = uri.Trim();
        if (uri.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) return "http://" + uri;
        if (Root.GetDict("URI")?.Get("Base") is string address && Uri.TryCreate(address, UriKind.Absolute, out var root) &&
            !Uri.TryCreate(uri, UriKind.Absolute, out _) && Uri.TryCreate(root, uri, out var full)) return full.AbsoluteUri;
        return uri;
    }

    private Dictionary<string, object?> ReadDestinations()
    {
        var result = new Dictionary<string, object?>();
        foreach (var (key, value) in Try(() => NameTree.ReadNames(xref, Root.GetDict("Names")?.GetRaw("Dests")), [])) result.TryAdd(PdfText.Decode(key), value);
        foreach (var (key, value) in Try(() => Root.GetDict("Dests"), null)?.RawEntries ?? []) result.TryAdd(PdfText.Decode(key), value);
        return result;
    }

    /// <summary>Finds a place by its name, or reads an explicit one.</summary>
    public PdfDestination? ReadDestination(object? value)
    {
        value = xref.FetchIfRef(value);
        string? name = value switch { Name n => PdfText.Decode(n.Value), string s => PdfText.Decode(s), _ => null };
        if (name is not null)
        {
            destinations ??= ReadDestinations();
            value = xref.FetchIfRef(destinations.GetValueOrDefault(name));
        }

        if (value is Dict dict) value = dict.Get("D");
        if (value is not List<object?> { Count: >= 1 } list) return null;
        int page;
        if (list[0] is Ref reference)
        {
            if (!pageNumbers.TryGetValue(reference.ToString(), out page)) return null;
        }
        else if (xref.FetchIfRef(list[0]) is int number)
        {
            page = number;
        }
        else
        {
            return null;
        }

        if (page < 0 || page >= pageCount) return null;
        double? N(int index) => index < list.Count && Primitives.IsNumber(xref.FetchIfRef(list[index])) ? Primitives.ToNumber(xref.FetchIfRef(list[index])) : null;
        string view = list.Count > 1 && xref.FetchIfRef(list[1]) is Name mode ? mode.Value : "XYZ";
        var (fit, x, y, right, bottom, zoom) = view switch
        {
            "Fit" or "FitB" => (PdfDestinationFit.Page, (double?)null, (double?)null, (double?)null, (double?)null, (double?)null),
            "FitH" or "FitBH" => (PdfDestinationFit.Width, null, N(2), null, null, null),
            "FitV" or "FitBV" => (PdfDestinationFit.Height, N(2), null, null, null, null),
            "FitR" => (PdfDestinationFit.Rectangle, N(2), N(5), N(4), N(3), null),
            _ => (PdfDestinationFit.None, N(2), N(3), null, null, N(4) is > 0 and var z ? z : null)
        };
        return document.GetPage(page).CreateDestination(page, fit, x, y, right, bottom, zoom);
    }

    public string[]? ReadPageLabels()
    {
        var ranges = new Dictionary<int, Dict>();
        foreach (var (key, value) in Try(() => NameTree.ReadNumbers(xref, Root.GetRaw("PageLabels")), []))
            if (Try(() => xref.FetchIfRef(value) as Dict, null) is { } range) ranges[key] = range;
        if (ranges.Count == 0) return null;

        var labels = new string[pageCount];
        string? style = null;
        string prefix = "";
        int number = 1;
        for (int i = 0; i < pageCount; i++)
        {
            if (ranges.TryGetValue(i, out var range))
            {
                style = Try(() => range.GetName("S"), null);
                prefix = Try(() => Text(range, "P"), null) ?? "";
                number = Math.Max(1, Try(() => range.GetInt("St", 1), 1));
            }

            labels[i] = prefix + style switch
            {
                "D" => number.ToString(CultureInfo.InvariantCulture),
                "R" => ToRoman(number),
                "r" => ToRoman(number).ToLowerInvariant(),
                "A" or "a" => new string((char)(style[0] + (number - 1) % 26), Math.Min(1000, (number - 1) / 26 + 1)),
                _ => ""
            };
            number++;
        }

        return labels;
    }

    private static string ToRoman(int number)
    {
        ReadOnlySpan<int> values = [900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1];
        string[] digits = ["CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I"];
        var result = new System.Text.StringBuilder(new string('M', Math.Min(1000, number / 1000)));
        number %= 1000;
        for (int i = 0; i < values.Length; i++)
            for (; number >= values[i]; number -= values[i]) result.Append(digits[i]);
        return result.ToString();
    }

    // The names are for different systems. All but the first are the same in practice.
    private static object? PickFile(Dict? dict) =>
        new[] { "UF", "F", "Unix", "Mac", "DOS" }.Where(key => dict?.Has(key) == true).Select(key => dict!.Get(key)).FirstOrDefault();

    private static string GetFileName(Dict spec) =>
        PickFile(spec) is string name ? PdfText.Decode(name).Replace("\\\\", "\\").Replace("\\/", "/").Replace('\\', '/') : "";

    /// <summary>Gets a file that is inside the document, or null if the specification only names one.</summary>
    private PdfAttachment? ReadAttachment(Dict? spec, string? key)
    {
        if (spec is null || PickFile(spec.GetDict("EF")) is not BaseStream) return null;
        string path = GetFileName(spec), name = path[(path.LastIndexOf('/') + 1)..];
        return new PdfAttachment(document, () =>
        {
            var stream = PickFile(spec.GetDict("EF")) as BaseStream ?? throw new PdfFormatException("The attachment is missing");
            stream.Reset();
            return stream.GetBytes().ToArray();
        })
        {
            Name = name.Length > 0 ? name : string.IsNullOrEmpty(key) ? "unnamed" : key, Key = key ?? "", Description = Text(spec, "Desc") ?? ""
        };
    }

    public List<PdfAttachment> ReadAttachments()
    {
        var result = new List<PdfAttachment>();
        foreach (var (key, value) in Try(() => NameTree.ReadNames(xref, Root.GetDict("Names")?.GetRaw("EmbeddedFiles")), []))
            if (Try(() => ReadAttachment(xref.FetchIfRef(value) as Dict, PdfText.Decode(key)), null) is { } found) result.Add(found);
        return result;
    }

    /// <summary>Gets the file that an annotation holds, or null.</summary>
    public PdfAttachment? ReadAttachment(Dict annotation) =>
        annotation.GetName("Subtype") == "FileAttachment" ? Try(() => ReadAttachment(annotation.GetDict("FS"), null), null) : null;
}
