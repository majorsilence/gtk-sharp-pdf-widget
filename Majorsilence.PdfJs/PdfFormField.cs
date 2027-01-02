/* This file is part of Majorsilence.PdfJs, which is licensed under the Apache License, Version 2.0. */
using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Forms;

namespace Majorsilence.PdfJs;

/// <summary>The kinds of form fields.</summary>
public enum PdfFormFieldType
{
    /// <summary>Not known.</summary>
    Unknown,
    /// <summary>Text that can be typed.</summary>
    Text,
    /// <summary>A box that can be checked.</summary>
    CheckBox,
    /// <summary>A group of buttons, of which one can be on.</summary>
    RadioButton,
    /// <summary>A button that does something.</summary>
    PushButton,
    /// <summary>A list that drops down.</summary>
    ComboBox,
    /// <summary>A list.</summary>
    ListBox,
    /// <summary>A place to sign.</summary>
    Signature
}

/// <summary>Something that can be chosen in a list.</summary>
/// <param name="Value">What the field's value is then.</param>
/// <param name="Label">What is shown.</param>
public sealed record PdfFormOption(string Value, string Label);

/// <summary>A place on a page where a field is shown.</summary>
public sealed class PdfFormWidget
{
    internal PdfFormWidget(PdfFormField field, FormField source, int pageIndex, PdfRectangle bounds) =>
        (Field, Source, PageIndex, Bounds) = (field, source, pageIndex, bounds);

    internal FormField Source { get; set; }

    /// <summary>The field.</summary>
    public PdfFormField Field { get; }
    /// <summary>The number of the page, starting from zero.</summary>
    public int PageIndex { get; }
    /// <summary>The area, in points from the top left of the page as it is displayed.</summary>
    public PdfRectangle Bounds { get; }
    /// <summary>For check boxes and radio buttons, the value that the field has when this one is on.</summary>
    public string OnValue => Field.Document.Read(() => Source.ExportValue);
    /// <summary>Whether this check box or radio button is on.</summary>
    public bool IsOn => Field.Document.Read(() => Source.Kind is FieldKind.CheckBox or FieldKind.RadioButton && Source.IsOn);

    /// <summary>Does what a click does: changes a check box, or turns a radio button on. Does nothing for other fields and ones that are read-only.</summary>
    public void Click()
    {
        if (Field.IsReadOnly || Field.Type is not (PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton)) return;
        bool isOn = IsOn;
        if (isOn && Field.Type == PdfFormFieldType.RadioButton) return;
        Field.SetState(isOn ? null : this);
    }
}

/// <summary>A field of a form. Changes show on the page at once, and are kept by <see cref="PdfDocument.Save"/>.</summary>
public sealed class PdfFormField
{
    private readonly List<PdfFormWidget> widgets = [];

    internal PdfFormField(PdfDocument document, string name) => (Document, Name) = (document, name);

    internal PdfDocument Document { get; }
    internal FormField Source => widgets[0].Source;
    private List<int> Pages => widgets.Select(w => w.PageIndex).Distinct().ToList();
    internal void Add(PdfFormWidget widget) => widgets.Add(widget);

    /// <summary>The name, with the names of the fields it is part of before it and dots between.</summary>
    public string Name { get; }
    /// <summary>The places where it is shown.</summary>
    public IReadOnlyList<PdfFormWidget> Widgets => widgets;
    /// <summary>What kind it is.</summary>
    public PdfFormFieldType Type => Source.Kind switch
    {
        FieldKind.Text => PdfFormFieldType.Text, FieldKind.CheckBox => PdfFormFieldType.CheckBox, FieldKind.RadioButton => PdfFormFieldType.RadioButton,
        FieldKind.PushButton => PdfFormFieldType.PushButton, FieldKind.ComboBox => PdfFormFieldType.ComboBox, FieldKind.ListBox => PdfFormFieldType.ListBox,
        FieldKind.Signature => PdfFormFieldType.Signature, _ => PdfFormFieldType.Unknown
    };

    /// <summary>What to tell people about it. Empty if the document does not say.</summary>
    public string Description => Document.Read(() => Source.Inherited("TU") is string text ? PdfText.Decode(text) : "");
    /// <summary>Whether people are not to change it. Programs still can.</summary>
    public bool IsReadOnly => Source.Has(FormField.Flags.ReadOnly);
    /// <summary>Whether the form is not complete without it.</summary>
    public bool IsRequired => Source.Has(FormField.Flags.Required);
    /// <summary>Whether text can have more than one line.</summary>
    public bool IsMultiline => Type == PdfFormFieldType.Text && Source.Has(FormField.Flags.Multiline);
    /// <summary>Whether text is not to be shown.</summary>
    public bool IsPassword => Type == PdfFormFieldType.Text && Source.Has(FormField.Flags.Password);
    /// <summary>Whether a list that drops down also takes other text.</summary>
    public bool IsEditable => Type == PdfFormFieldType.ComboBox && Source.Has(FormField.Flags.Edit);
    /// <summary>Whether several can be chosen from a list.</summary>
    public bool AllowsMultiple => Type == PdfFormFieldType.ListBox && Source.Has(FormField.Flags.MultiSelect);
    /// <summary>The most characters that the text can have, or zero if there is no limit.</summary>
    public int MaxLength => Document.Read(() => Source.MaxLength);
    /// <summary>What can be chosen.</summary>
    public IReadOnlyList<PdfFormOption> Options => Document.Read(() =>
        Type is PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton
            ? widgets.Select(w => w.Source.ExportValue).Distinct().Select(v => new PdfFormOption(v, v)).ToList()
            : Source.Options.ConvertAll(o => new PdfFormOption(o.Value, o.Label)));

    /// <summary>
    /// The value: the text, what is chosen, or for check boxes and radio buttons the <see cref="PdfFormWidget.OnValue"/> of the one that is on.
    /// This is empty if there is none.
    /// </summary>
    /// <exception cref="ArgumentException">The field does not have that option.</exception>
    /// <exception cref="InvalidOperationException">The field is of a kind that has no value to set.</exception>
    public string Value
    {
        get => Document.Read(() => Type is PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton
            ? widgets.Find(w => w.Source.IsOn)?.Source.ExportValue ?? "" : Source.Values.FirstOrDefault() ?? "");
        set => SetValues([value]);
    }

    /// <summary>All the values that are chosen, as there can be several in a list.</summary>
    public IReadOnlyList<string> Values => Type is PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton
        ? Value is { Length: > 0 } one ? [one] : []
        : Document.Read(() => Source.Values);

    /// <summary>Changes the values that are chosen. With none, the field becomes empty.</summary>
    /// <exception cref="ArgumentException">The field does not have one of the options, or cannot have several.</exception>
    /// <exception cref="InvalidOperationException">The field is of a kind that has no value to set.</exception>
    public void SetValues(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Contains(null!)) throw new ArgumentNullException(nameof(values));
        if (values is [""] && Type != PdfFormFieldType.ListBox) values = [];
        if (values.Count > 1 && !AllowsMultiple) throw new ArgumentException("The field cannot have several values.", nameof(values));
        switch (Type)
        {
            case PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton:
                var widget = values.Count == 0 || values[0] == "Off" ? null
                    : Document.Read(() => widgets.Find(w => w.Source.ExportValue == values[0]) ?? widgets.Find(w => w.Source.OnState == values[0]))
                        ?? throw new ArgumentException($"The field has no option {values[0]}.", nameof(values));
                SetState(widget);
                return;
            case PdfFormFieldType.Text:
                if (MaxLength is > 0 and var limit && values is [var text] && text.Length > limit) values = [text[..limit]];
                break;
            case PdfFormFieldType.ComboBox or PdfFormFieldType.ListBox:
                if (!IsEditable && values.FirstOrDefault(v => Options.All(o => o.Value != v)) is { } unknown)
                    throw new ArgumentException($"The field has no option {unknown}.", nameof(values));
                break;
            default:
                throw new InvalidOperationException("The field has no value that can be set.");
        }

        Document.Change(Pages, () =>
        {
            var encoded = values.Select(PdfText.Encode).ToList<object?>();
            object? value = encoded.Count == 0 ? null : encoded.Count == 1 ? encoded[0] : encoded;
            List<int>? indices = null;
            if (Source.Kind == FieldKind.ListBox)
            {
                var options = Source.Options;
                indices = values.Select(v => options.FindIndex(o => o.Value == v)).Where(i => i >= 0).Order().ToList();
            }

            SetValue(value, indices);
            foreach (var place in widgets) UpdateAppearance(place);
        });
    }

    /// <summary>Goes back to the value that the document gives the field at first.</summary>
    public void Reset()
    {
        if (Type is PdfFormFieldType.Unknown or PdfFormFieldType.PushButton or PdfFormFieldType.Signature) return;
        var values = Document.Read(() => Source.DefaultValues);
        if (Type is PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton)
        {
            SetState(Document.Read(() => widgets.Find(w => values.Contains(w.Source.OnState))));
            return;
        }

        if (Type != PdfFormFieldType.Text && !IsEditable) values = values.FindAll(v => Options.Any(o => o.Value == v));
        SetValues(values.Count > 1 && !AllowsMultiple ? [values[0]] : values);
    }

    // The widget turned on, or null for none. Others that have the same state go along with it.
    internal void SetState(PdfFormWidget? on) => Document.Change(Pages, () =>
    {
        string state = on?.Source.OnState ?? "Off";
        bool together = Source.Kind == FieldKind.CheckBox || Source.Has(FormField.Flags.RadiosInUnison);
        // This has to be known before the old value goes away, as the names can depend on it.
        var states = widgets.ConvertAll(w => w.Source.OnState);
        SetValue(new Name(state), null);
        for (int i = 0; i < widgets.Count; i++)
        {
            var source = widgets[i].Source;
            bool isOn = on is not null && (ReferenceEquals(widgets[i], on) || (together && states[i] == state));
            source.Widget.Set("AS", new Name(isOn ? states[i] : "Off"));
            Document.MarkChanged(source.Widget, widgets[i].PageIndex);
            if (source.Widget.GetDict("AP")?.Get("N") is not Dict) CreateStates(widgets[i], states[i]);
        }
    });

    private void SetValue(object? value, List<int>? indices)
    {
        foreach (var owner in widgets.Select(w => (w.Source, w.PageIndex)).DistinctBy(w => w.Source.Owner, ReferenceEqualityComparer.Instance as IEqualityComparer<Dict>))
        {
            foreach (var dict in FormField.Ancestors(owner.Source.Widget))
            {
                bool isOwner = ReferenceEquals(dict, owner.Source.Owner);
                if (isOwner)
                {
                    if (value is null) dict.Remove("V");
                    else dict.Set("V", value);
                    if (indices is { Count: > 0 }) dict.Set("I", indices.ConvertAll(i => (object?)i));
                    else dict.Remove("I");
                }
                else
                {
                    // Otherwise this would hide the new value.
                    dict.Remove("V");
                    dict.Remove("I");
                }

                // Formatted text would still be the old one.
                dict.Remove("RV");
                Document.MarkChanged(dict, owner.PageIndex);
                if (isOwner) break;
            }

            // An empty value, if a field above this one has another.
            if (value is null && FormField.Ancestors(owner.Source.Widget).Any(d => d.Has("V"))) owner.Source.Owner.Set("V", "");
        }
    }

    private void CreateStates(PdfFormWidget widget, string name)
    {
        var states = new Dict(Document.Context.XRef);
        foreach (bool isOn in new[] { true, false })
            if (FieldAppearance.Create(Document.Context, widget.Source, isOn, out _) is { } form) states.Set(isOn ? name : "Off", Document.Context.XRef.AddObject(form));
        var appearance = new Dict(Document.Context.XRef);
        appearance.Set("N", states);
        widget.Source.Widget.Set("AP", appearance);
    }

    private void UpdateAppearance(PdfFormWidget widget)
    {
        var dict = widget.Source.Widget;
        var xref = Document.Context.XRef;
        var form = FieldAppearance.Create(Document.Context, widget.Source, false, out bool isPortable);
        var previous = dict.GetDict("AP")?.GetRaw("N") as Ref;
        Document.MarkChanged(dict, widget.PageIndex);
        if (form is null || !isPortable)
        {
            // The file has no font for it, so each viewer has to draw it with its own.
            dict.Remove("AP");
            Document.RequireAppearances();
            return;
        }

        var appearance = new Dict(xref);
        if (previous is not null && Document.OwnObjects.Contains(previous))
        {
            xref.SetObject(previous, form);
            appearance.Set("N", previous);
        }
        else
        {
            var reference = xref.AddObject(form);
            Document.OwnObjects.Add(reference);
            appearance.Set("N", reference);
        }

        dict.Set("AP", appearance);
    }
}
