# Majorsilence.PdfJs

Majorsilence.PdfJs is licensed under the Apache License, Version 2.0. The full text is in `LICENSE-pdfjs.txt`.
The MIT license of the rest of the repository does not apply to it.

## pdf.js

This library is a derivative work: a C# port of parts of [pdf.js](https://github.com/mozilla/pdf.js),
Copyright Mozilla Foundation and the pdf.js contributors, licensed under the Apache License, Version 2.0.
It was ported from these versions:

- Commit `b9c0951e2d3077092c032c47caa17a8227714a4c`, for everything not listed below.
- Release v3.11.174, for the JPEG 2000, JBIG2, CCITT and arithmetic decoders, which later versions no longer have in JavaScript.

Changes: every source file with a Mozilla copyright notice was translated from JavaScript to C# and modified.
Asynchronous loading was removed, files were merged or reorganised to suit .NET, drawing was written for SkiaSharp, and support for
more kinds of JBIG2 segments was added. The tables in `Fonts/Data/*.txt` were generated from tables in pdf.js.
ICC profiles are read by code written for this library, where pdf.js uses qcms.

Parts of pdf.js come from other projects, also under the Apache License, Version 2.0:

- The CCITT decoder is derived from XPDF's, Copyright 1996-2003 Glyph & Cog, LLC.
- The JPEG decoder was forked from [jpgjs](https://github.com/notmasteryet/jpgjs).

## Fonts and character maps

These files come with pdf.js and are part of the compiled library. They keep their own licenses, which are included:

| Files | Copyright | License | In the repository | In the NuGet package |
| --- | --- | --- | --- | --- |
| Character maps (compressed) | 1990-2009 Adobe Systems Incorporated | BSD 3-Clause | `Fonts/Data/CMaps/LICENSE` | `licenses/cmaps/LICENSE` |
| Foxit fonts (unchanged) | 2014 PDFium Authors | BSD 3-Clause | `Fonts/Data/Standard/LICENSE_FOXIT` | `licenses/fonts/LICENSE_FOXIT` |
| Liberation Sans (unchanged) | 2010 Google Corporation, 2012 Red Hat, Inc. | SIL Open Font License 1.1 | `Fonts/Data/Standard/LICENSE_LIBERATION` | `licenses/fonts/LICENSE_LIBERATION` |

The fonts are from pdf.js release v4.10.38.

## Unicode data

`Fonts/Data/decompositions.txt` was generated from the Unicode Character Database, and `Fonts/Data/bidi.txt` from tables in pdf.js that come
from it as well. Copyright Unicode, Inc., under the Unicode License v3. The text is in `Fonts/Data/LICENSE_UNICODE`, which is
`licenses/unicode/LICENSE_UNICODE` in the NuGet package.

## Color profile

`Graphics/Data/CGATS001Compat-v2-micro.icc` is part of the compiled library, unchanged. It converts CMYK colors, as in pdf.js. It comes from
[Compact-ICC-Profiles](https://github.com/saucecontrol/Compact-ICC-Profiles), commit `bdd84663061bc4ae95ca70decff54f581e27f702`, and is
dedicated to the public domain under CC0 1.0. The text is in `Graphics/Data/LICENSE_CGATS001`, which is `licenses/icc/LICENSE_CGATS001` in
the NuGet package.

## Distributing an application

An application that includes this library has to come with a copy of these licenses and this notice.

This project is not affiliated with or endorsed by Mozilla.
