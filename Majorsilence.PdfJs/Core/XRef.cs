/* Copyright 2021 Mozilla Foundation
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

using System.Text;
using System.Text.RegularExpressions;

namespace Majorsilence.PdfJs.Core;

/// <summary>Finds and caches the objects of a document.</summary>
internal sealed partial class XRef(Stream stream, string? password) : IObjectSource
{
    private sealed class Entry
    {
        public long Offset;
        public int Gen;
        public bool Free;
        public bool Uncompressed;
    }

    // Object numbers above this only occur in damaged files.
    private const int MaxObjectNumber = 1 << 23;

    private readonly Dictionary<int, Entry> entries = new();
    private readonly Dictionary<int, object?> cache = new();
    private readonly HashSet<Ref> pending = new();
    private readonly HashSet<int> xrefStreams = new();
    private readonly Queue<int> startXRefs = new();
    private CipherFactory? encryption;
    private Dict? topDict;
    private bool generationFallback;

    public Dict Trailer { get; private set; } = new();
    public Dict Root { get; private set; } = new();

    /// <summary>The version of the format that the file begins with.</summary>
    public string? HeaderVersion
    {
        get
        {
            var start = stream.GetByteRange(stream.Start, stream.Start + 8);
            return start.Length == 8 && start.StartsWith("%PDF-"u8) && start[5] is >= (byte)'1' and <= (byte)'9' ? System.Text.Encoding.Latin1.GetString(start[5..]) : null;
        }
    }

    [GeneratedRegex(@"\b(endobj|[0-9]+\s+[0-9]+\s+obj|xref|trailer\s*<<)\b")]
    private static partial Regex EndOfObject();

    [GeneratedRegex(@"\b(startxref|[0-9]+\s+[0-9]+\s+obj)\b")]
    private static partial Regex EndOfTrailer();

    [GeneratedRegex(@"^([0-9]{1,9})\s+([0-9]{1,9})\s+obj\b")]
    private static partial Regex ObjectHeader();

    /// <summary>Reads the document structure, rebuilding it by scanning the file if it is damaged.</summary>
    public void Parse(int startXRef)
    {
        try
        {
            startXRefs.Enqueue(startXRef);
            if (TrySetTrailer(ReadXRef()))
            {
                StartXRef = startXRef;
                return;
            }
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            // Fall through to rebuilding it.
        }

        encryption = null;
        if (!TrySetTrailer(IndexObjects())) throw new PdfFormatException("Invalid PDF structure.");
    }

    /// <summary>Where the last cross-reference section is, or null if it was of no use.</summary>
    public int? StartXRef { get; private set; }

    public CipherFactory? Encryption => encryption;

    /// <summary>Whether the file keeps its cross-references in streams.</summary>
    public bool UsesXRefStreams => Primitives.IsName(topDict?.GetRaw("Type"), "XRef");

    /// <summary>Where the PDF starts in the file, which offsets count from.</summary>
    public int Start => stream.Start;

    private readonly SortedDictionary<int, (Ref Ref, object? Value)> changes = new();

    /// <summary>The objects that were changed or added.</summary>
    public IReadOnlyCollection<(Ref Ref, object? Value)> Changes => changes.Values;

    /// <summary>The objects of the file as it was opened: the number, whether it is by itself, and where it is.</summary>
    public IEnumerable<(int Num, int Gen, bool Uncompressed, long Offset)> Entries =>
        entries.Where(e => e.Key > 0 && GetEntry(e.Key) is not null).OrderBy(e => e.Key).Select(e => (e.Key, e.Value.Gen, e.Value.Uncompressed, e.Value.Offset));

    /// <summary>The first number that no object has.</summary>
    public int NextNumber => Math.Max(Math.Max(Trailer.GetInt("Size"), entries.Count == 0 ? 1 : entries.Keys.Max() + 1), changes.Count == 0 ? 1 : changes.Keys.Last() + 1);

    /// <summary>Replaces an object.</summary>
    public void SetObject(Ref reference, object? value)
    {
        if ((value as Dict ?? (value as BaseStream)?.Dict) is { } dict) dict.ObjId = reference.ToString();
        changes[reference.Num] = (reference, value);
    }

    /// <summary>Adds an object.</summary>
    public Ref AddObject(object? value)
    {
        var reference = new Ref(NextNumber, 0);
        SetObject(reference, value);
        return reference;
    }

    /// <summary>Notes that an object is to be saved. Returns false if it is not one by itself.</summary>
    public bool MarkChanged(Dict dict)
    {
        if (Ref.Parse(dict.ObjId) is not { } reference) return false;
        // What belongs to the file is this object, even if the one given is a copy.
        if (!changes.ContainsKey(reference.Num)) SetObject(reference, Fetch(reference));
        return true;
    }

    public static bool IsRecoverable(Exception ex) =>
        ex is PdfFormatException or InsufficientExecutionStackException or System.Security.Cryptography.CryptographicException;

    private bool TrySetTrailer(Dict? trailer)
    {
        if (trailer is null) return false;
        trailer.Xref = this;
        Trailer = trailer;

        object? encrypt = null;
        try
        {
            encrypt = trailer.Get("Encrypt");
        }
        catch (PdfFormatException)
        {
            // Treat it as not encrypted.
        }

        if (encrypt is Dict encryptDict)
        {
            // Its own strings are never encrypted.
            encryptDict.SuppressEncryption = true;
            string id = trailer.GetArray("ID") is { Count: > 0 } ids && ids[0] is string s ? s : "";
            encryption = new CipherFactory(encryptDict, id, password);
            // Anything read so far has not been decrypted.
            cache.Clear();
        }

        try
        {
            if (trailer.Get("Root") is Dict root && root.Get("Pages") is Dict)
            {
                Root = root;
                return true;
            }
        }
        catch (PdfFormatException)
        {
            // Not usable.
        }

        return false;
    }

    private Parser CreateParser(BaseStream source, bool recoveryMode = false) =>
        new(new Lexer(source), this, allowStreams: true, recoveryMode);

    private Dict? ReadXRef()
    {
        // Damaged files can have sections that refer to each other in a circle.
        var seen = new HashSet<int>();
        while (startXRefs.TryDequeue(out int start))
        {
            if (!seen.Add(start)) continue;
            try
            {
                stream.Pos = (int)Math.Min((long)start + stream.Start, int.MaxValue);
                var parser = CreateParser(stream);
                var obj = parser.GetObj();
                Dict dict;
                if (Primitives.IsCmd(obj, "xref"))
                {
                    dict = ReadTable(parser);
                    topDict ??= dict;
                    if (dict.Get("XRefStm") is int hybrid && xrefStreams.Add(hybrid)) startXRefs.Enqueue(hybrid);
                }
                else if (obj is int && parser.GetObj() is int && Primitives.IsCmd(parser.GetObj(), "obj") &&
                         parser.GetObj() is BaseStream { Dict: not null } xrefStream)
                {
                    dict = xrefStream.Dict;
                    ReadXRefStream(xrefStream, dict);
                    topDict ??= dict;
                }
                else
                {
                    throw new PdfFormatException("Invalid XRef section");
                }

                // It should not be a reference, but some files have one.
                if (dict.GetRaw("Prev") is Ref reference) startXRefs.Enqueue(reference.Num);
                else if (dict.Get("Prev") is int previous) startXRefs.Enqueue(previous);
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                // Carry on with the other sections.
            }
        }

        return topDict;
    }

    private Dict ReadTable(Parser parser)
    {
        while (true)
        {
            var header = parser.GetObj();
            if (Primitives.IsCmd(header, "trailer")) break;
            if (header is not int first || parser.GetObj() is not int count)
                throw new PdfFormatException("Invalid XRef table: wrong types in subsection header");

            for (int i = 0; i < count; i++)
            {
                var offset = parser.GetObj();
                var gen = parser.GetObj();
                var type = parser.GetObj();
                bool free = Primitives.IsCmd(type, "f");
                if (!Primitives.IsNumber(offset) || gen is not int generation || !(free || Primitives.IsCmd(type, "n")))
                    throw new PdfFormatException($"Invalid entry in XRef subsection: {first}, {count}");

                // Object 0 should be the first free one; some tables are numbered from 1 instead.
                if (i == 0 && free && first == 1) first = 0;
                AddEntry((long)first + i, new Entry
                {
                    Offset = (long)Primitives.ToNumber(offset), Gen = generation, Free = free, Uncompressed = !free
                });
            }
        }

        if (entries.TryGetValue(0, out var zero) && !zero.Free)
            throw new PdfFormatException("Invalid XRef table: unexpected first object");

        return parser.GetObj() switch
        {
            Dict dict => dict,
            BaseStream { Dict: { } dict } => dict, // pdflib can write a nested trailer.
            _ => throw new PdfFormatException("Invalid XRef table: could not parse trailer dictionary")
        };
    }

    private void AddEntry(long num, Entry entry)
    {
        if (num is >= 0 and <= MaxObjectNumber) entries.TryAdd((int)num, entry);
    }

    private void ReadXRefStream(BaseStream source, Dict dict)
    {
        var widths = dict.GetArray("W");
        if (widths is null || widths.Count < 3 || widths.Take(3).Any(w => w is not >= 0))
            throw new PdfFormatException("Invalid XRef entry fields length");
        int typeWidth = (int)widths[0]!, offsetWidth = (int)widths[1]!, genWidth = (int)widths[2]!;
        if (typeWidth + offsetWidth + genWidth == 0) return;

        long ReadField(int width)
        {
            long value = 0;
            for (int i = 0; i < width; i++)
            {
                int b = source.GetByte();
                if (b == -1) throw new PdfFormatException("Invalid XRef stream: too short");
                value = (value << 8) | (uint)b;
            }

            return value;
        }

        var ranges = dict.GetArray("Index") ?? [0, dict.Get("Size")];
        for (int r = 0; r + 1 < ranges.Count; r += 2)
        {
            if (ranges[r] is not int first || ranges[r + 1] is not int count)
                throw new PdfFormatException("Invalid XRef range fields");
            for (int i = 0; i < count; i++)
            {
                long type = typeWidth == 0 ? 1 : ReadField(typeWidth);
                var entry = new Entry { Offset = ReadField(offsetWidth), Gen = (int)ReadField(genWidth) };
                switch (type)
                {
                    case 0: entry.Free = true; break;
                    case 1: entry.Uncompressed = true; break;
                    case 2: break;
                    default: throw new PdfFormatException($"Invalid XRef entry type: {type}");
                }

                AddEntry((long)first + i, entry);
            }
        }
    }

    /// <summary>Scans the whole file for objects and trailers.</summary>
    private Dict? IndexObjects()
    {
        entries.Clear();
        cache.Clear();
        startXRefs.Clear();

        var buffer = stream.Bytes;
        int length = stream.End;
        string text = Encoding.Latin1.GetString(buffer, 0, length);
        var trailers = new List<int>();
        var xrefStms = new List<int>();

        int SkipTo(int from, string what)
        {
            int index = text.IndexOf(what, Math.Min(from, length), StringComparison.Ordinal);
            return index < 0 ? length : index;
        }

        int position = stream.Start;
        while (position < length)
        {
            byte ch = buffer[position];
            if (Lexer.IsWhiteSpace(ch))
            {
                position++;
                continue;
            }

            int lineEnd = text.AsSpan(position).IndexOfAny(ch == '%' ? "\n\r" : "\n\r<");
            lineEnd = lineEnd < 0 ? length : position + lineEnd;
            if (ch == '%')
            {
                position = lineEnd;
                continue;
            }

            string token = text[position..lineEnd];
            if (token.StartsWith("xref", StringComparison.Ordinal) && (token.Length == 4 || char.IsWhiteSpace(token[4])))
            {
                position = SkipTo(position, "trailer");
                trailers.Add(position);
                position = SkipTo(position, "startxref");
            }
            else if (ObjectHeader().Match(token) is { Success: true } header)
            {
                int num = int.Parse(header.Groups[1].Value), gen = int.Parse(header.Groups[2].Value);
                if (num <= MaxObjectNumber && ShouldIndex(num, gen, position + header.Length))
                    entries[num] = new Entry { Offset = position - stream.Start, Gen = gen, Uncompressed = true };

                // Stopping at the next object as well copes with a missing endobj.
                var match = EndOfObject().Match(text, Math.Min(lineEnd, length));
                int end = !match.Success ? length :
                    match.Groups[1].Value == "endobj" ? Math.Min(length, match.Index + match.Length + 1) : match.Index;

                int tag = text.IndexOf("/XRef", position, end - position, StringComparison.Ordinal);
                if (tag >= 0 && tag + 5 < length && buffer[tag + 5] < 64)
                {
                    xrefStms.Add(position - stream.Start);
                    xrefStreams.Add(position - stream.Start);
                }

                position = Math.Max(end, position + 1);
            }
            else if (token.StartsWith("trailer", StringComparison.Ordinal) && (token.Length == 7 || char.IsWhiteSpace(token[7])))
            {
                trailers.Add(position);
                var match = EndOfTrailer().Match(text, Math.Min(lineEnd, length));
                int end = !match.Success ? length :
                    match.Groups[1].Value == "startxref" ? Math.Min(length, match.Index + match.Length + 1) : match.Index;
                position = Math.Max(end, position + 1);
            }
            else
            {
                position = lineEnd + 1;
            }
        }

        foreach (int start in xrefStms)
        {
            startXRefs.Enqueue(start);
            ReadXRef();
        }

        return FindTrailer(trailers);
    }

    // A later copy of an object replaces an earlier one, unless it is cut short.
    private bool ShouldIndex(int num, int gen, int contentStart)
    {
        if (!entries.TryGetValue(num, out var existing)) return true;
        if (existing.Gen != gen) return false;
        try
        {
            new Parser(new Lexer(stream.MakeSubStream(contentStart, int.MaxValue))).GetObj();
        }
        catch (ParserEofException)
        {
            return false;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            // Expected, as there is no table to look references up in yet.
        }

        return true;
    }

    private Dict? FindTrailer(List<int> positions)
    {
        var candidates = new List<Dict>();
        foreach (int position in positions)
        {
            try
            {
                stream.Pos = position;
                var parser = CreateParser(stream, recoveryMode: true);
                if (Primitives.IsCmd(parser.GetObj(), "trailer") && parser.GetObj() is Dict dict) candidates.Add(dict);
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                // Not a usable trailer.
            }
        }

        bool encrypted = candidates.Exists(d => d.Has("Encrypt"));
        Dict? best = null;
        for (int pass = 0; pass < 2; pass++)
        {
            bool failed = false;
            foreach (var dict in candidates)
            {
                try
                {
                    if (dict.Get("Root") is not Dict root || root.Get("Pages") is not Dict pages) continue;
                    if (pages.Get("Count") is int && (!encrypted || dict.Has("Encrypt")) && dict.Has("ID")) return dict;
                    best = dict;
                }
                catch (Exception ex) when (IsRecoverable(ex))
                {
                    failed = true;
                }
            }

            if (!failed) break;
            generationFallback = true; // Accept objects from an earlier generation on the second try.
        }

        if (best is not null) return best;
        if (topDict is not null) return topDict;
        if (candidates.Count > 0) return null;

        foreach (var (num, entry) in entries.OrderBy(e => e.Key).ToList())
        {
            try
            {
                var obj = Fetch(new Ref(num, entry.Gen));
                if ((obj as Dict ?? (obj as BaseStream)?.Dict) is { } dict && dict.Has("Root")) return dict;
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                // Try the next one.
            }
        }

        return null;
    }

    private Entry? GetEntry(int num) =>
        entries.TryGetValue(num, out var entry) && !entry.Free && entry.Offset != 0 ? entry : null;

    /// <summary>Gets an object. Missing objects and circular references give null.</summary>
    public object? Fetch(Ref reference, bool suppressEncryption = false)
    {
        if (changes.TryGetValue(reference.Num, out var changed))
        {
            (changed.Value as BaseStream)?.Reset();
            return changed.Value;
        }

        var entry = GetEntry(reference.Num);
        // Only objects outside object streams have strings that are encrypted one by one.
        if (cache.TryGetValue(reference.Num, out var cached) && !(suppressEncryption && entry?.Uncompressed == true))
        {
            if (cached is Dict d) d.ObjId ??= reference.ToString();
            return cached;
        }

        if (entry is null || !pending.Add(reference)) return null;
        try
        {
            var obj = entry.Uncompressed
                ? FetchUncompressed(reference, entry, suppressEncryption)
                : FetchCompressed(reference, entry);
            if ((obj as Dict ?? (obj as BaseStream)?.Dict) is { } dict) dict.ObjId = reference.ToString();
            return obj;
        }
        finally
        {
            pending.Remove(reference);
        }
    }

    private object? FetchUncompressed(Ref reference, Entry entry, bool suppressEncryption)
    {
        var (num, gen) = reference;
        if (entry.Gen != gen)
        {
            if (!generationFallback || entry.Gen > gen)
                throw new PdfFormatException($"Inconsistent generation in XRef: {reference}");
            gen = entry.Gen;
        }

        int start = (int)Math.Min(entry.Offset + stream.Start, int.MaxValue);
        var parser = CreateParser(stream.MakeSubStream(start, int.MaxValue));
        if (parser.GetObj() is not int actualNum || actualNum != num ||
            parser.GetObj() is not int actualGen || actualGen != gen ||
            parser.GetObj() is not Cmd cmd || !cmd.Value.StartsWith("obj", StringComparison.Ordinal))
        {
            throw new PdfFormatException($"Bad (uncompressed) XRef entry: {reference}");
        }

        if (cmd.Value != "obj")
        {
            // Some files have "obj1234" where they mean "obj 1234".
            if (int.TryParse(cmd.Value.AsSpan(3), out int value)) return value;
            throw new PdfFormatException($"Bad (uncompressed) XRef entry: {reference}");
        }

        var obj = parser.GetObj(encryption is null || suppressEncryption ? null : new CipherTransform(encryption, num, gen));
        // Streams keep a position, so each caller gets its own.
        if (!suppressEncryption && obj is not BaseStream) cache[num] = obj;
        return obj;
    }

    private object? FetchCompressed(Ref reference, Entry entry)
    {
        long container = entry.Offset;
        if (container > int.MaxValue || Fetch(new Ref((int)container, 0)) is not BaseStream { Dict: { } dict } source)
            throw new PdfFormatException("Bad ObjStm stream");
        if (dict.Get("First") is not int first || dict.Get("N") is not >= 0)
            throw new PdfFormatException("Invalid First and N parameters for ObjStm stream");

        int start = ((source as Stream)?.Start ?? 0) + first;
        int count = dict.GetInt("N");
        var parser = CreateParser(source);
        var objects = new List<(int Num, int Offset)>();
        for (int i = 0; i < count; i++)
        {
            if (parser.GetObj() is not int num || parser.GetObj() is not int offset)
                throw new PdfFormatException("Invalid object number or offset in the ObjStm stream");
            // The index in the table can be wrong, and the stream is what counts.
            if (GetEntry(num) is { Uncompressed: false } other && other.Offset == container) other.Gen = i;
            objects.Add((num, offset));
        }

        object? result = null;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            int length = i < count - 1 ? objects[i + 1].Offset - objects[i].Offset : int.MaxValue;
            if (length < 0) throw new PdfFormatException("Invalid offset in the ObjStm stream.");
            var obj = CreateParser(source.MakeSubStream(start + objects[i].Offset, length, dict)).GetObj();
            if (ReferenceEquals(obj, Primitives.Eof)) obj = null;
            if (i == entry.Gen)
            {
                result = obj;
                found = true;
            }

            if (obj is not BaseStream && entries.TryGetValue(objects[i].Num, out var other) &&
                !other.Uncompressed && other.Offset == container && other.Gen == i)
            {
                cache[objects[i].Num] = obj;
            }
        }

        return found ? result : throw new PdfFormatException($"Bad (compressed) XRef entry: {reference}");
    }
}
