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
using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Rendering;

namespace Majorsilence.PdfJs;

/// <summary>A part of a document that says what it is, such as a heading, a paragraph or a table. This is for screen readers and the like.</summary>
public sealed class PdfStructureElement
{
    internal PdfStructureElement()
    {
    }

    /// <summary>What it is. Standard ones include Document, H1, P, L, LI, Table, TR, TH, TD, Figure and Link.</summary>
    public string Role { get; internal init; } = "";
    /// <summary>What stands for it where it cannot be seen, such as the description of an image. Empty if the document does not say.</summary>
    public string AlternateText { get; internal init; } = "";
    /// <summary>Its language, or null if the document does not say.</summary>
    public string? Language { get; internal init; }
    /// <summary>The text that belongs to it directly rather than to one of its parts.</summary>
    public string Text { get; internal init; } = "";
    /// <summary>The number of columns that a table cell takes up.</summary>
    public int ColumnSpan { get; internal init; } = 1;
    /// <summary>The number of rows that a table cell takes up.</summary>
    public int RowSpan { get; internal init; } = 1;
    /// <summary>Its parts, in the order to read them.</summary>
    public IReadOnlyList<PdfStructureElement> Children { get; internal init; } = [];
}

public sealed partial class PdfPage
{
    private const int MaxStructureDepth = 40, MaxStructureElements = 1_000_000;

    /// <summary>Gets what the document says its parts are, for those on this page. Empty if it does not say.</summary>
    public IReadOnlyList<PdfStructureElement> GetStructure() => document.Read(() =>
    {
        if (XRef.Root.Get("StructTreeRoot") is not Dict root || Ref.Parse(dict.ObjId) is not { } own) return [];
        var texts = GetCharacters().Where(c => c.Content is not null).ToLookup(c => c.Content!.Value);
        var roles = root.GetDict("RoleMap");
        var path = new HashSet<Dict>(ReferenceEqualityComparer.Instance);
        int count = 0;

        // Returns null for what is not on this page.
        PdfStructureElement? Read(Dict element, Ref? page, int depth)
        {
            if (depth > MaxStructureDepth || ++count > MaxStructureElements || !path.Add(element)) return null;
            try
            {
                page = element.GetRaw("Pg") as Ref ?? page;
                var characters = new List<TextCharacter>();
                var children = new List<PdfStructureElement>();
                bool isHere = false;
                var kids = element.Get("K");
                foreach (var item in kids as List<object?> ?? [kids])
                {
                    var kid = XRef.FetchIfRef(item);
                    if (kid is int id)
                    {
                        if (!own.Equals(page)) continue;
                        isHere = true;
                        characters.AddRange(texts[(null, id)]);
                    }
                    else if (kid is Dict part)
                    {
                        string? type = part.GetName("Type");
                        if (type is not ("MCR" or "OBJR"))
                        {
                            if (Read(part, page, depth + 1) is { } child) children.Add(child);
                            continue;
                        }

                        if (!own.Equals(part.GetRaw("Pg") as Ref ?? page)) continue;
                        isHere = true;
                        if (type == "MCR" && part.Get("MCID") is int number) characters.AddRange(texts[((part.GetRaw("Stm") as Ref)?.ToString(), number)]);
                    }
                }

                // Empty cells belong to the rows of their table.
                string role = element.GetName("S") ?? "";
                for (int i = 0; i < 10 && roles?.GetName(role) is { } known && known != role; i++) role = known;
                if (!isHere && children.Count == 0 && !(role is "TD" or "TH" && (page is null || own.Equals(page)))) return null;

                var (columns, rows) = (1, 1);
                var attributes = element.Get("A");
                foreach (var set in (attributes as List<object?> ?? [attributes]).Select(XRef.FetchIfRef).OfType<Dict>().Where(a => a.GetName("O") == "Table"))
                    (columns, rows) = (set.Get("ColSpan") is int c and > 1 ? c : columns, set.Get("RowSpan") is int r and > 1 ? r : rows);
                string? Text(string key) => element.Get(key) is string text ? PdfText.Decode(text) : null;
                return new PdfStructureElement
                {
                    Role = role, AlternateText = Text("Alt") ?? Text("ActualText") ?? "", Language = Text("Lang"), Text = TextExtractor.Join(characters),
                    ColumnSpan = columns, RowSpan = rows, Children = children
                };
            }
            catch (Exception ex) when (Renderer.IsContentError(ex))
            {
                return null;
            }
            finally
            {
                path.Remove(element);
            }
        }

        var top = root.Get("K");
        var found = (top as List<object?> ?? [top]).Select(XRef.FetchIfRef).OfType<Dict>().Select(e => Read(e, null, 0)).OfType<PdfStructureElement>().ToList();
        // A table row with nothing but empty cells can be anywhere, so it takes something else to be on this page.
        static bool HasContent(PdfStructureElement e) => e.Text.Length > 0 || e.AlternateText.Length > 0 || e.Children.Count == 0 && e.Role is not ("TD" or "TH") || e.Children.Any(HasContent);
        return found.Where(HasContent).ToList();
    });
}
