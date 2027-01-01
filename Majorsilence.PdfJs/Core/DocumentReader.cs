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

namespace Majorsilence.PdfJs.Core;

/// <summary>Opens a PDF and finds its pages.</summary>
internal sealed class DocumentReader
{
    private static readonly string[] Inheritable = ["Resources", "MediaBox", "CropBox", "Rotate"];

    public DocumentReader(byte[] data, string? password = null)
    {
        if (data.Length == 0) throw new PdfFormatException("The PDF file is empty, i.e. its size is zero bytes.");

        var stream = new Stream(data);
        // Anything before the header is skipped, and offsets count from there.
        int header = data.AsSpan(0, Math.Min(data.Length, 1024)).IndexOf("%PDF-"u8);
        if (header > 0)
        {
            stream.Pos = header;
            stream.MoveStart();
        }

        XRef = new XRef(stream, password);
        XRef.Parse(FindStartXRef(stream));
        Pages = ReadPages();
    }

    public XRef XRef { get; }

    /// <summary>The page dictionaries in order, with inherited entries filled in.</summary>
    public IReadOnlyList<Dict> Pages { get; }

    private static int FindStartXRef(Stream stream)
    {
        var data = stream.GetByteRange(stream.Start, stream.End);
        int found = data.LastIndexOf("startxref"u8);
        if (found < 0) return 0;

        int value = 0;
        found += 9;
        while (found < data.Length && Lexer.IsWhiteSpace(data[found])) found++;
        for (; found < data.Length && data[found] is >= (byte)'0' and <= (byte)'9' && value < int.MaxValue / 10 - 1; found++)
            value = value * 10 + (data[found] - '0');
        return value;
    }

    private List<Dict> ReadPages()
    {
        var pages = new List<Dict>();
        var visited = new HashSet<Ref>();
        var stack = new Stack<(object? Node, Dict Inherited)>();
        stack.Push((XRef.Root.GetRaw("Pages"), new Dict(XRef)));

        while (stack.TryPop(out var item))
        {
            if (item.Node is Ref reference && !visited.Add(reference)) continue;
            Dict? node;
            List<object?>? kids;
            try
            {
                node = XRef.FetchIfRef(item.Node) as Dict;
                if (node is null) continue;
                kids = node.Get("Kids") as List<object?>;
            }
            catch (Exception ex) when (XRef.IsRecoverable(ex))
            {
                // A damaged page stays as a blank one, so that the others keep their numbers.
                pages.Add(item.Inherited.Clone());
                continue;
            }

            var inherited = new Dict(XRef);
            foreach (string key in Inheritable)
            {
                if (node.Has(key)) inherited.Set(key, node.GetRaw(key));
                else if (item.Inherited.Has(key)) inherited.Set(key, item.Inherited.GetRaw(key));
            }

            // Type is missing or wrong in some files, so go by whether there are children.
            if (kids is null || (Primitives.IsName(node.GetRaw("Type"), "Page") && node.Has("Contents")))
            {
                var page = node.Clone();
                foreach (var (key, value) in inherited.RawEntries) page.SetIfNotExists(key, value);
                pages.Add(page);
                continue;
            }

            for (int i = kids.Count - 1; i >= 0; i--) stack.Push((kids[i], inherited));
        }

        return pages;
    }
}
