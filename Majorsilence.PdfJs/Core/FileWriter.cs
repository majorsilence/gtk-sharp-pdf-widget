/* Copyright 2020 Mozilla Foundation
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
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Majorsilence.PdfJs.Core;

/// <summary>Writes the objects that changed after the end of the original file, which itself is left as it is.</summary>
internal sealed class FileWriter
{
    private const int MinLengthToCompress = 256;

    private readonly XRef xref;
    private readonly MemoryStream output = new();
    private readonly List<(int Num, int Gen, int Kind, long Offset)> written = [];

    private FileWriter(XRef xref) => this.xref = xref;

    public static byte[] Write(XRef xref, byte[] original)
    {
        if (xref.Changes.Count == 0) return original;
        var writer = new FileWriter(xref);
        writer.output.Write(original);
        writer.WriteChanges();
        return writer.output.ToArray();
    }

    private long Position => output.Position - xref.Start;
    private void Put(string text) => output.Write(Encoding.Latin1.GetBytes(text));

    private void WriteChanges()
    {
        Put("\n");
        foreach (var (reference, value) in xref.Changes) WriteObject(reference, value, true);

        // A table that could not be read cannot be built on, so then everything is listed.
        bool isComplete = xref.StartXRef is null;
        if (isComplete)
        {
            var changed = xref.Changes.Select(c => c.Ref.Num).ToHashSet();
            written.AddRange(xref.Entries.Where(e => !changed.Contains(e.Num)).Select(e => (e.Num, e.Gen, e.Uncompressed ? 1 : 2, e.Offset)));
            written.Sort();
        }

        bool asStream = xref.UsesXRefStreams || written.Exists(e => e.Kind == 2);
        var trailer = new Dict(xref);
        int next = xref.NextNumber;
        trailer.Set("Size", asStream ? next + 1 : next);
        if (!isComplete) trailer.Set("Prev", xref.StartXRef);
        foreach (string key in new[] { "Root", "Info", "Encrypt" })
            if (xref.Trailer.GetRaw(key) is { } value) trailer.Set(key, value);
        string id = Encoding.Latin1.GetString(MD5.HashData(output.GetBuffer().AsSpan(0, (int)output.Length)));
        string first = xref.Trailer.GetArray("ID") is [string known, ..] ? known : id;
        trailer.Set("ID", new List<object?> { first, id });

        long start = Position;
        if (asStream) WriteXRefStream(trailer, next, start);
        else WriteXRefTable(trailer);
        Put($"\nstartxref\n{start}\n%%EOF\n");
    }

    private IEnumerable<List<(int Num, int Gen, int Kind, long Offset)>> GetRanges()
    {
        var range = new List<(int Num, int Gen, int Kind, long Offset)>();
        foreach (var entry in written)
        {
            if (range.Count > 0 && entry.Num != range[^1].Num + 1)
            {
                yield return range;
                range = [];
            }

            range.Add(entry);
        }

        if (range.Count > 0) yield return range;
    }

    private void WriteXRefTable(Dict trailer)
    {
        Put("xref\n");
        if (xref.StartXRef is null) Put("0 1\n0000000000 65535 f\r\n");
        foreach (var range in GetRanges())
        {
            Put($"{range[0].Num} {range.Count}\n");
            foreach (var entry in range) Put($"{entry.Offset:D10} {Math.Min(entry.Gen, 0xffff):D5} n\r\n");
        }

        Put("trailer\n");
        WriteDict(trailer, null);
    }

    private void WriteXRefStream(Dict trailer, int number, long start)
    {
        written.Add((number, 0, 1, start));
        var index = new List<object?>();
        foreach (var range in GetRanges())
        {
            index.Add(range[0].Num);
            index.Add(range.Count);
        }

        // One byte for the kind, eight for the offset and four for the generation or index.
        var data = new byte[written.Count * 13];
        for (int i = 0; i < written.Count; i++)
        {
            var row = data.AsSpan(i * 13);
            row[0] = (byte)written[i].Kind;
            BinaryPrimitives.WriteInt64BigEndian(row[1..], written[i].Offset);
            BinaryPrimitives.WriteInt32BigEndian(row[9..], written[i].Gen);
        }

        trailer.Set("Type", new Name("XRef"));
        trailer.Set("W", new List<object?> { 1, 8, 4 });
        trailer.Set("Index", index);
        WriteObject(new Ref(number, 0), new Stream(data, trailer), false);
    }

    private void WriteObject(Ref reference, object? value, bool encrypts)
    {
        if (encrypts) written.Add((reference.Num, reference.Gen, 1, Position));
        // The keys of the file itself stay readable.
        var cipher = encrypts && xref.Encryption is { } factory && xref.Trailer.GetRaw("Encrypt") is var own && !(own is Ref r && r.Num == reference.Num)
            ? new CipherTransform(factory, reference.Num, reference.Gen) : null;
        Put($"{reference.Num} {reference.Gen} obj\n");
        WriteValue(value, cipher);
        Put("\nendobj\n");
    }

    private void WriteValue(object? value, CipherTransform? cipher)
    {
        switch (value)
        {
            case null: Put("null"); break;
            case Name name: Put(PdfText.Name(name.Value)); break;
            case Ref reference: Put($"{reference.Num} {reference.Gen} R"); break;
            case string text: Put(PdfText.Literal(cipher is null ? text : cipher.EncryptString(text))); break;
            case bool flag: Put(flag ? "true" : "false"); break;
            case int number: Put(number.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            case double number: Put(PdfText.Number(number)); break;
            case Dict dict: WriteDict(dict, cipher); break;
            case BaseStream stream: WriteStream(stream, cipher); break;
            case List<object?> list:
                Put("[");
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) Put(" ");
                    WriteValue(list[i], cipher);
                }

                Put("]");
                break;
            default: throw new InvalidOperationException($"Cannot write a {value.GetType().Name}");
        }
    }

    private void WriteDict(Dict dict, CipherTransform? cipher)
    {
        Put("<<");
        foreach (var (key, value) in dict.RawEntries)
        {
            Put($" {PdfText.Name(key)} ");
            WriteValue(value, cipher);
        }

        Put(" >>");
    }

    // Only streams that were made here get written, and those are not compressed unless they say so.
    private void WriteStream(BaseStream stream, CipherTransform? cipher)
    {
        stream.Reset();
        var bytes = stream.GetBytes().ToArray();
        var dict = stream.Dict!.Clone();
        if (!dict.Has("Filter") && bytes.Length >= MinLengthToCompress)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZLibStream(buffer, CompressionLevel.Optimal, true)) zip.Write(bytes);
            bytes = buffer.ToArray();
            dict.Set("Filter", new Name("FlateDecode"));
        }

        if (cipher is not null) bytes = cipher.EncryptStream(bytes);
        dict.Set("Length", bytes.Length);
        WriteDict(dict, cipher);
        Put("\nstream\n");
        output.Write(bytes);
        Put("\nendstream");
    }
}
