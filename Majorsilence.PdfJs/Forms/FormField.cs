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
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Forms;

internal enum FieldKind { Unknown, Text, CheckBox, RadioButton, PushButton, ComboBox, ListBox, Signature }

/// <summary>A form field's place on a page, with what it inherits from the fields above it.</summary>
internal sealed class FormField
{
    [Flags]
    public enum Flags
    {
        ReadOnly = 1, Required = 2, Multiline = 1 << 12, Password = 1 << 13, NoToggleToOff = 1 << 14, Radio = 1 << 15, PushButton = 1 << 16,
        Combo = 1 << 17, Edit = 1 << 18, FileSelect = 1 << 20, MultiSelect = 1 << 21, Comb = 1 << 24, RadiosInUnison = 1 << 25
    }

    public FormField(XRef xref, Dict widget, Dict? acroForm)
    {
        XRef = xref;
        Widget = widget;
        AcroForm = acroForm ?? new Dict(xref);
        FieldFlags = Inherited("Ff") is int flags and >= 0 ? (Flags)flags : 0;
        Kind = (Inherited("FT") as Name)?.Value switch
        {
            "Tx" => FieldKind.Text,
            "Btn" when Has(Flags.PushButton) => FieldKind.PushButton,
            "Btn" when Has(Flags.Radio) => FieldKind.RadioButton,
            "Btn" => FieldKind.CheckBox,
            "Ch" => Has(Flags.Combo) ? FieldKind.ComboBox : FieldKind.ListBox,
            "Sig" => FieldKind.Signature,
            _ => FieldKind.Unknown
        };
    }

    public XRef XRef { get; }
    public Dict Widget { get; }
    public Dict AcroForm { get; }
    public FieldKind Kind { get; }
    public Flags FieldFlags { get; }
    public bool Has(Flags flag) => (FieldFlags & flag) != 0;

    /// <summary>The widget, then the fields it is part of.</summary>
    public static IEnumerable<Dict> Ancestors(Dict? dict)
    {
        var seen = new HashSet<Dict>(ReferenceEqualityComparer.Instance);
        for (; dict is not null && seen.Add(dict) && seen.Count < 100; dict = dict.GetDict("Parent")) yield return dict;
    }

    public object? Inherited(string key) => Ancestors(Widget).FirstOrDefault(d => d.Has(key))?.Get(key);

    /// <summary>The dictionary that the value belongs in: the nearest one with a name.</summary>
    public Dict Owner => Ancestors(Widget).FirstOrDefault(d => d.Has("T")) ?? Widget;

    /// <summary>The names of the field and those above it, with dots between.</summary>
    public string FullName => string.Join('.', Ancestors(Widget).Reverse().Select(d => d.Get("T")).OfType<string>().Select(PdfText.Decode).Where(n => n.Length > 0));

    public int MaxLength => Inherited("MaxLen") is int length and > 0 ? length : 0;

    /// <summary>Whether each character has a box of its own.</summary>
    public bool IsComb => Kind == FieldKind.Text && Has(Flags.Comb) && MaxLength > 0 && !Has(Flags.Multiline) && !Has(Flags.Password) && !Has(Flags.FileSelect);

    private static string? ToText(object? value) => value switch { Name name => name.Value, string text => PdfText.Decode(text), _ => null };

    private List<string> ToTexts(object? value) =>
        value is List<object?> list ? list.Select(item => ToText(XRef.FetchIfRef(item))).OfType<string>().ToList()
        : value is BaseStream stream ? [PdfText.Decode(ReadAll(stream))]
        : ToText(value) is { } one ? [one] : [];

    private static string ReadAll(BaseStream stream)
    {
        stream.Reset();
        return stream.GetString(int.MaxValue);
    }

    /// <summary>The values as they are in the file. A list can have several selected.</summary>
    public List<string> Values => Ancestors(Widget).Any(d => d.Has("V")) ? ToTexts(Inherited("V")) : Kind == FieldKind.Text ? [] : DefaultValues;

    public List<string> DefaultValues => ToTexts(Inherited("DV"));

    /// <summary>What can be chosen: the value and what is shown for it.</summary>
    public List<(string Value, string Label)> Options
    {
        get
        {
            var options = new List<(string, string)>();
            foreach (var raw in Inherited("Opt") as List<object?> ?? [])
            {
                var item = XRef.FetchIfRef(raw);
                var pair = item as List<object?>;
                string value = ToText(pair is { Count: > 0 } ? XRef.FetchIfRef(pair[0]) : item) ?? "";
                options.Add((value, (pair is { Count: > 1 } ? ToText(XRef.FetchIfRef(pair[1])) : null) ?? value));
            }

            return options;
        }
    }

    /// <summary>The numbers of the options that are chosen.</summary>
    public List<int> SelectedIndices
    {
        get
        {
            var options = Options;
            if (Inherited("I") is List<object?> { Count: > 0 } indices)
                return indices.Select(XRef.FetchIfRef).OfType<int>().Where(i => i >= 0 && i < options.Count).ToList();
            return Values.Select(v => options.FindIndex(o => o.Value == v)).Where(i => i >= 0).ToList();
        }
    }

    /// <summary>The name of the state in which a check box or radio button is on.</summary>
    public string OnState
    {
        get
        {
            if (Widget.GetDict("AP")?.Get("N") is Dict states && states.Keys.FirstOrDefault(k => k != "Off") is { } name) return name;
            if (Widget.GetDict("AP")?.Get("D") is Dict pressed && pressed.Keys.FirstOrDefault(k => k != "Off") is { } other) return other;
            return Kind == FieldKind.CheckBox && Values is [var value, ..] && value.Length > 0 && value != "Off" ? value : "Yes";
        }
    }

    /// <summary>Whether a check box or radio button is on.</summary>
    public bool IsOn
    {
        get
        {
            string on = OnState;
            if (Widget.GetName("AS") is { } state) return state == on;
            return Values is [var value, ..] && (value == on || value == ExportValue);
        }
    }

    /// <summary>What a check box or radio button stands for when it is on, which can differ from the state's name.</summary>
    public string ExportValue
    {
        get
        {
            string on = OnState;
            if (Inherited("Opt") is not List<object?> { Count: > 0 } options) return on;
            string? At(int index) => index >= 0 && index < options.Count ? ToText(XRef.FetchIfRef(options[index])) : null;
            if (Widget.GetDict("Parent")?.Get("Kids") is List<object?> kids)
            {
                int own = kids.FindIndex(k => ReferenceEquals(XRef.FetchIfRef(k), Widget));
                if (At(own) is { } value) return value;
            }
            else if (options.Count == 1 && At(0) is { } value)
            {
                return value;
            }

            return int.TryParse(on, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int index) && At(index) is { } text ? text : on;
        }
    }
}
