# Majorsilence.PdfJs

This library is a C# port of parts of [pdf.js](https://github.com/mozilla/pdf.js),
Copyright Mozilla Foundation and contributors, licensed under the Apache License 2.0
(see `LICENSE-pdfjs.txt`). It was ported from commit `b9c0951e2d3077092c032c47caa17a8227714a4c`.

The JPEG 2000, JBIG2, CCITT and arithmetic decoders were ported from release v3.11.174, the last line
in which they were written in JavaScript. The CCITT decoder is itself derived from XPDF's,
Copyright 1996-2003 Glyph & Cog, LLC. Support for more kinds of JBIG2 segments was added.

Every source file with a Mozilla copyright header was translated from JavaScript to C# and
modified: asynchronous loading was removed, and files were merged or reorganised to suit .NET.

The library also contains these files from pdf.js. The fonts are unchanged, and the character maps are compressed.
The license paths are those in the NuGet package; in the repository they are under `Fonts/Data`:

- Character maps by Adobe, under the license in `licenses/cmaps/LICENSE`.
- The Foxit fonts from PDFium, under the license in `licenses/fonts/LICENSE_FOXIT` (from release v4.10.38).
- Liberation Sans, under the license in `licenses/fonts/LICENSE_LIBERATION` (from release v4.10.38).

It is not affiliated with or endorsed by Mozilla.
