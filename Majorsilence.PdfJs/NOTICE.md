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

## Distributing an application

An application that includes this library has to come with a copy of these licenses and this notice.

This project is not affiliated with or endorsed by Mozilla.
