using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Documents;

namespace Rashidi.Accountant.Windows.Services
{
    /// <summary>
    /// Writes WPF drawings as PDF vector paths and adds an invisible, Unicode-mapped
    /// Type3 text layer. Arabic shaping is performed by WPF before outlines are written;
    /// the ToUnicode layer maps the visually ordered searchable text back to Unicode.
    /// The only raster XObject allowed is the shop logo, never a rendered report page.
    /// Compatible with .NET Framework 4.8 / x86.
    /// </summary>
    internal static class VectorPdfDocumentWriter
    {
        private const double PointsPerDip = 0.75;
        private const double A4Width = 595.0;
        private const double A4Height = 842.0;

        internal sealed class TextFragment
        {
            public string Text;
            public double X;
            public double BaselineY;
            public double FontSize;

            public TextFragment(string text, double x, double baselineY, double fontSize)
            {
                Text = text ?? String.Empty;
                X = x;
                BaselineY = baselineY;
                FontSize = fontSize;
            }
        }

        internal sealed class Page
        {
            public DrawingGroup Drawing;
            public IList<TextFragment> TextFragments;

            public Page(DrawingGroup drawing, IList<TextFragment> textFragments)
            {
                Drawing = drawing ?? throw new ArgumentNullException("drawing");
                TextFragments = textFragments ?? new List<TextFragment>();
            }
        }

        private sealed class ImageAsset
        {
            public string Name;
            public int Width;
            public int Height;
            public byte[] Jpeg;
        }

        private sealed class CharacterCode
        {
            public int FontIndex;
            public int Code;
        }

        private sealed class TextRun
        {
            public int FontIndex;
            public byte[] Bytes;
        }

        private sealed class TextFontRegistry
        {
            private readonly Dictionary<string, CharacterCode> _codes = new Dictionary<string, CharacterCode>(StringComparer.Ordinal);
            private readonly List<List<string>> _subsets = new List<List<string>>();

            public TextFontRegistry(IEnumerable<string> sourceTexts)
            {
                foreach (var text in sourceTexts ?? Enumerable.Empty<string>())
                {
                    if (String.IsNullOrEmpty(text)) continue;
                    var enumerator = StringInfo.GetTextElementEnumerator(text);
                    while (enumerator.MoveNext()) AddTextElement(enumerator.GetTextElement());
                }
                if (_subsets.Count == 0) _subsets.Add(new List<string> { " " });
            }

            private void AddTextElement(string element)
            {
                if (String.IsNullOrEmpty(element) || _codes.ContainsKey(element)) return;
                if (_subsets.Count == 0 || _subsets[_subsets.Count - 1].Count >= 255)
                    _subsets.Add(new List<string>());
                var fontIndex = _subsets.Count - 1;
                var code = _subsets[fontIndex].Count + 1;
                _subsets[fontIndex].Add(element);
                _codes[element] = new CharacterCode { FontIndex = fontIndex, Code = code };
            }

            public int Count { get { return _subsets.Count; } }

            public IList<TextRun> Encode(string text)
            {
                var runs = new List<TextRun>();
                if (String.IsNullOrEmpty(text)) return runs;
                int activeFont = -1;
                var activeBytes = new List<byte>();
                // PDF readers generally extract Arabic in the order in which glyph codes
                // are written. WPF lays out the source string right-to-left, so store the
                // searchable layer in visual order while ToUnicode maps every code back
                // to its original Unicode grapheme. LTR runs (numbers, Latin references,
                // dates and amounts) are restored after reversing the RTL grapheme order.
                var visualElements = GetVisualOrderElements(text);
                foreach (var element in visualElements)
                {
                    CharacterCode mapped;
                    if (!_codes.TryGetValue(element, out mapped))
                        throw new InvalidDataException("محرف غير موجود في خريطة نص PDF: " + element);
                    if (activeFont != mapped.FontIndex)
                    {
                        if (activeBytes.Count > 0) runs.Add(new TextRun { FontIndex = activeFont, Bytes = activeBytes.ToArray() });
                        activeFont = mapped.FontIndex;
                        activeBytes = new List<byte>();
                    }
                    activeBytes.Add((byte)mapped.Code);
                }
                if (activeBytes.Count > 0) runs.Add(new TextRun { FontIndex = activeFont, Bytes = activeBytes.ToArray() });
                return runs;
            }

            private static IList<string> GetVisualOrderElements(string text)
            {
                var elements = new List<string>();
                var enumerator = StringInfo.GetTextElementEnumerator(text ?? String.Empty);
                while (enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
                if (!elements.Any(IsRightToLeftElement)) return elements;

                elements.Reverse();
                var start = 0;
                while (start < elements.Count)
                {
                    if (!IsLeftToRightElement(elements[start]))
                    {
                        start++;
                        continue;
                    }
                    var end = start + 1;
                    while (end < elements.Count && IsLeftToRightElement(elements[end])) end++;
                    elements.Reverse(start, end - start);
                    start = end;
                }
                return elements;
            }

            private static bool IsRightToLeftElement(string element)
            {
                if (String.IsNullOrEmpty(element)) return false;
                foreach (var ch in element)
                {
                    if ((ch >= '\u0590' && ch <= '\u08FF') || (ch >= '\uFB1D' && ch <= '\uFEFC'))
                        return true;
                }
                return false;
            }

            private static bool IsLeftToRightElement(string element)
            {
                if (String.IsNullOrEmpty(element)) return false;
                foreach (var ch in element)
                {
                    if (Char.IsDigit(ch)) return true;
                    if (Char.IsLetter(ch) && !IsRightToLeftElement(ch.ToString())) return true;
                }
                // Keep common separators attached to adjacent Latin/digit runs so dates,
                // decimal values, percentages and references preserve their reading order.
                return element.All(ch => ".,-/:%+()[]_".IndexOf(ch) >= 0);
            }

            public IList<int> WriteFonts(PdfObjectWriter writer)
            {
                var result = new List<int>();
                for (var subsetIndex = 0; subsetIndex < _subsets.Count; subsetIndex++)
                {
                    var subset = _subsets[subsetIndex];
                    var charProcObject = writer.ReserveObject();
                    writer.WriteStreamObject(charProcObject, "", Encoding.ASCII.GetBytes("500 0 0 -200 500 800 d1\n"), false);

                    var cmapObject = writer.ReserveObject();
                    var cmap = BuildToUnicodeCMap(subset);
                    writer.WriteStreamObject(cmapObject, "", Encoding.ASCII.GetBytes(cmap), false);

                    var fontObject = writer.ReserveObject();
                    var glyphNames = new StringBuilder();
                    var differences = new StringBuilder("1 ");
                    var widths = new StringBuilder("[");
                    for (var i = 0; i < subset.Count; i++)
                    {
                        var glyphName = "/g" + (i + 1).ToString("000", CultureInfo.InvariantCulture);
                        glyphNames.Append(glyphName).Append(' ').Append(charProcObject).Append(" 0 R ");
                        differences.Append(glyphName).Append(' ');
                        widths.Append("500 ");
                    }
                    widths.Append(']');
                    var fontBody = "<< /Type /Font /Subtype /Type3 /Name /FT" + subsetIndex.ToString(CultureInfo.InvariantCulture) +
                        " /FontBBox [0 -200 500 800] /FontMatrix [0.001 0 0 0.001 0 0]" +
                        " /CharProcs << /.notdef " + charProcObject.ToString(CultureInfo.InvariantCulture) + " 0 R " + glyphNames + ">>" +
                        " /Encoding << /Type /Encoding /Differences [" + differences + "] >>" +
                        " /FirstChar 1 /LastChar " + subset.Count.ToString(CultureInfo.InvariantCulture) +
                        " /Widths " + widths + " /Resources << >> /ToUnicode " + cmapObject.ToString(CultureInfo.InvariantCulture) + " 0 R >>";
                    writer.WriteObject(fontObject, fontBody);
                    result.Add(fontObject);
                }
                return result;
            }

            private static string BuildToUnicodeCMap(IList<string> subset)
            {
                var builder = new StringBuilder();
                builder.Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n");
                builder.Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n");
                builder.Append("/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n");
                builder.Append("1 begincodespacerange\n<00> <FF>\nendcodespacerange\n");
                for (var start = 0; start < subset.Count; start += 100)
                {
                    var count = Math.Min(100, subset.Count - start);
                    builder.Append(count.ToString(CultureInfo.InvariantCulture)).Append(" beginbfchar\n");
                    for (var i = start; i < start + count; i++)
                    {
                        var destination = BitConverter.ToString(Encoding.BigEndianUnicode.GetBytes(subset[i])).Replace("-", String.Empty);
                        builder.Append('<').Append((i + 1).ToString("X2", CultureInfo.InvariantCulture)).Append("> <")
                            .Append(destination).Append(">\n");
                    }
                    builder.Append("endbfchar\n");
                }
                builder.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
                return builder.ToString();
            }
        }

        private sealed class PdfObjectWriter : IDisposable
        {
            private readonly FileStream _stream;
            private readonly List<long> _offsets = new List<long> { 0 };

            public PdfObjectWriter(string path)
            {
                var fullPath = Path.GetFullPath(path);
                var directory = Path.GetDirectoryName(fullPath);
                if (!String.IsNullOrEmpty(directory) && !Directory.Exists(directory)) Directory.CreateDirectory(directory);
                _stream = new FileStream(fullPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                WriteAscii("%PDF-1.5\n");
                var binaryMarker = new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A };
                _stream.Write(binaryMarker, 0, binaryMarker.Length);
            }

            public int ReserveObject()
            {
                _offsets.Add(-1);
                return _offsets.Count - 1;
            }

            public void WriteObject(int objectNumber, string body)
            {
                BeginObject(objectNumber);
                WriteAscii(body + "\nendobj\n");
            }

            public void WriteStreamObject(int objectNumber, string extraDictionary, byte[] data, bool compress)
            {
                var payload = compress ? CompressZlib(data) : data;
                BeginObject(objectNumber);
                var dictionary = "<< /Length " + payload.Length.ToString(CultureInfo.InvariantCulture) +
                    (String.IsNullOrWhiteSpace(extraDictionary) ? String.Empty : " " + extraDictionary) + " >>\nstream\n";
                WriteAscii(dictionary);
                _stream.Write(payload, 0, payload.Length);
                WriteAscii("\nendstream\nendobj\n");
            }

            public void Finish(int catalogObject, int pagesObject, int infoObject)
            {
                var xrefOffset = _stream.Position;
                WriteAscii("xref\n0 " + _offsets.Count.ToString(CultureInfo.InvariantCulture) + "\n");
                WriteAscii("0000000000 65535 f \n");
                for (var i = 1; i < _offsets.Count; i++)
                {
                    if (_offsets[i] < 0) throw new InvalidDataException("كائن PDF غير مكتمل: " + i.ToString(CultureInfo.InvariantCulture));
                    WriteAscii(_offsets[i].ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n \n");
                }
                WriteAscii("trailer\n<< /Size " + _offsets.Count.ToString(CultureInfo.InvariantCulture) +
                    " /Root " + catalogObject.ToString(CultureInfo.InvariantCulture) + " 0 R /Info " + infoObject.ToString(CultureInfo.InvariantCulture) + " 0 R >>\nstartxref\n" +
                    xrefOffset.ToString(CultureInfo.InvariantCulture) + "\n%%EOF\n");
                _stream.Flush();
            }

            private void BeginObject(int objectNumber)
            {
                if (objectNumber <= 0 || objectNumber >= _offsets.Count) throw new ArgumentOutOfRangeException("objectNumber");
                if (_offsets[objectNumber] >= 0) throw new InvalidOperationException("كائن PDF تمت كتابته مسبقاً.");
                _offsets[objectNumber] = _stream.Position;
                WriteAscii(objectNumber.ToString(CultureInfo.InvariantCulture) + " 0 obj\n");
            }

            private void WriteAscii(string text)
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                _stream.Write(bytes, 0, bytes.Length);
            }

            private static byte[] CompressZlib(byte[] input)
            {
                using (var deflated = new MemoryStream())
                {
                    using (var compressor = new DeflateStream(deflated, CompressionMode.Compress, true))
                        compressor.Write(input, 0, input.Length);
                    var raw = deflated.ToArray();
                    using (var result = new MemoryStream())
                    {
                        result.WriteByte(0x78);
                        result.WriteByte(0x9C);
                        result.Write(raw, 0, raw.Length);
                        uint a = 1, b = 0;
                        for (var i = 0; i < input.Length; i++)
                        {
                            a = (a + input[i]) % 65521;
                            b = (b + a) % 65521;
                        }
                        var adler = (b << 16) | a;
                        result.WriteByte((byte)((adler >> 24) & 0xFF));
                        result.WriteByte((byte)((adler >> 16) & 0xFF));
                        result.WriteByte((byte)((adler >> 8) & 0xFF));
                        result.WriteByte((byte)(adler & 0xFF));
                        return result.ToArray();
                    }
                }
            }

            public void Dispose() { _stream.Dispose(); }
        }

        public static void Write(string path, int pageCount, Func<int, Page> renderPage,
            IEnumerable<string> allText, string documentTitle)
        {
            if (pageCount < 1) throw new InvalidOperationException("لا توجد صفحات لتصديرها.");
            if (renderPage == null) throw new ArgumentNullException("renderPage");
            var registry = new TextFontRegistry(allText);

            using (var writer = new PdfObjectWriter(path))
            {
                var catalogObject = writer.ReserveObject();
                var pagesObject = writer.ReserveObject();
                var infoObject = writer.ReserveObject();
                var pageObjects = new int[pageCount];
                for (var i = 0; i < pageCount; i++) pageObjects[i] = writer.ReserveObject();
                var fontObjects = registry.WriteFonts(writer);
                var fontResources = new StringBuilder();
                for (var i = 0; i < fontObjects.Count; i++)
                    fontResources.Append("/F").Append(i.ToString(CultureInfo.InvariantCulture)).Append(' ')
                        .Append(fontObjects[i].ToString(CultureInfo.InvariantCulture)).Append(" 0 R ");

                var pageReferences = new StringBuilder();
                var sharedImageObjects = new Dictionary<string, int>(StringComparer.Ordinal);
                var logoCache = new Dictionary<BitmapSource, ImageAsset>();
                using (var sha256 = SHA256.Create())
                {
                for (var pageIndex = 0; pageIndex < pageCount; pageIndex++)
                {
                    var page = renderPage(pageIndex);
                    if (page == null || page.Drawing == null)
                        throw new InvalidDataException("تعذر إعداد صفحة PDF رقم " + (pageIndex + 1).ToString(CultureInfo.InvariantCulture));

                    var images = new List<ImageAsset>();
                    var content = new StringBuilder(32768);
                    content.Append("q\n0.75 0 0 -0.75 0 842 cm\n");
                    WriteDrawing(page.Drawing, content, images, logoCache);
                    WriteSearchableText(page.TextFragments, registry, content);
                    content.Append("Q\n");
                    var contentBytes = Encoding.ASCII.GetBytes(content.ToString());

                    var xObjectResources = new StringBuilder();
                    foreach (var image in images)
                    {
                        var imageKey = BitConverter.ToString(sha256.ComputeHash(image.Jpeg)).Replace("-", String.Empty);
                        int imageObject;
                        if (!sharedImageObjects.TryGetValue(imageKey, out imageObject))
                        {
                            imageObject = writer.ReserveObject();
                            writer.WriteStreamObject(imageObject,
                                "/Type /XObject /Subtype /Image /Width " + image.Width.ToString(CultureInfo.InvariantCulture) +
                                " /Height " + image.Height.ToString(CultureInfo.InvariantCulture) +
                                " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
                                image.Jpeg, false);
                            sharedImageObjects.Add(imageKey, imageObject);
                        }
                        xObjectResources.Append('/').Append(image.Name).Append(' ')
                            .Append(imageObject.ToString(CultureInfo.InvariantCulture)).Append(" 0 R ");
                    }

                    var contentObject = writer.ReserveObject();
                    writer.WriteStreamObject(contentObject, "/Filter /FlateDecode", contentBytes, true);
                    var resources = "<< /ProcSet [/PDF /Text /ImageC] /Font << " + fontResources + " >>" +
                        (images.Count == 0 ? String.Empty : " /XObject << " + xObjectResources + " >>") + " >>";
                    var pageBody = "<< /Type /Page /Parent " + pagesObject.ToString(CultureInfo.InvariantCulture) + " 0 R" +
                        " /MediaBox [0 0 " + PdfNumber(A4Width) + " " + PdfNumber(A4Height) + "]" +
                        " /Resources " + resources + " /Contents " + contentObject.ToString(CultureInfo.InvariantCulture) + " 0 R >>";
                    writer.WriteObject(pageObjects[pageIndex], pageBody);
                    pageReferences.Append(pageObjects[pageIndex].ToString(CultureInfo.InvariantCulture)).Append(" 0 R ");
                }

                writer.WriteObject(pagesObject, "<< /Type /Pages /Kids [" + pageReferences + "] /Count " +
                    pageCount.ToString(CultureInfo.InvariantCulture) + " >>");
                var titleHex = BitConverter.ToString(Encoding.BigEndianUnicode.GetBytes(documentTitle ?? "محاسب الراشدي"))
                    .Replace("-", String.Empty);
                var creatorHex = BitConverter.ToString(Encoding.BigEndianUnicode.GetBytes("محاسب الراشدي - Windows"))
                    .Replace("-", String.Empty);
                writer.WriteObject(infoObject, "<< /Title <FEFF" + titleHex + "> /Creator <FEFF" + creatorHex +
                    "> /Producer (Rashidi Accountant Windows) >>");
                writer.WriteObject(catalogObject, "<< /Type /Catalog /Pages " + pagesObject.ToString(CultureInfo.InvariantCulture) +
                    " 0 R /PageLayout /SinglePage /ViewerPreferences << /Direction /R2L /DisplayDocTitle true >> /Lang (ar-YE) >>");
                writer.Finish(catalogObject, pagesObject, infoObject);
                }
            }
        }

        private static void WriteSearchableText(IList<TextFragment> fragments, TextFontRegistry registry, StringBuilder output)
        {
            if (fragments == null) return;
            foreach (var fragment in fragments)
            {
                // ActualText preserves the original logical Unicode string for copy/search
                // even though the glyph codes are emitted in visual RTL order. This is the
                // PDF-standard replacement text mechanism (PDF 1.4), not a page screenshot.
                var actualTextHex = BitConverter.ToString(Encoding.BigEndianUnicode.GetBytes(fragment.Text ?? String.Empty))
                    .Replace("-", String.Empty);
                output.Append("/Span << /ActualText <FEFF").Append(actualTextHex).Append("> >> BDC\n");
                var encodedRuns = registry.Encode(fragment.Text);
                if (encodedRuns == null || encodedRuns.Count == 0)
                {
                    output.Append("EMC\n");
                    continue;
                }
                output.Append("BT 3 Tr 1 0 0 -1 ").Append(PdfNumber(fragment.X)).Append(' ')
                    .Append(PdfNumber(fragment.BaselineY)).Append(" Tm\n");
                foreach (var run in encodedRuns)
                {
                    output.Append("/F").Append(run.FontIndex.ToString(CultureInfo.InvariantCulture)).Append(' ')
                        .Append(PdfNumber(fragment.FontSize)).Append(" Tf <")
                        .Append(BitConverter.ToString(run.Bytes).Replace("-", String.Empty)).Append("> Tj\n");
                }
                output.Append("ET\n");
                output.Append("EMC\n");
            }
        }

        private static void WriteDrawing(Drawing drawing, StringBuilder output, IList<ImageAsset> images, IDictionary<BitmapSource, ImageAsset> logoCache)
        {
            if (drawing == null) return;
            var group = drawing as DrawingGroup;
            if (group != null)
            {
                output.Append("q\n");
                WriteTransform(group.Transform, output);
                if (group.ClipGeometry != null)
                {
                    WriteGeometryPath(group.ClipGeometry, output);
                    output.Append(UsesEvenOddFill(group.ClipGeometry) ? "W* n\n" : "W n\n");
                }
                foreach (var child in group.Children) WriteDrawing(child, output, images, logoCache);
                output.Append("Q\n");
                return;
            }

            var geometryDrawing = drawing as GeometryDrawing;
            if (geometryDrawing != null)
            {
                output.Append("q\n");
                WriteTransform(geometryDrawing.Geometry == null ? null : geometryDrawing.Geometry.Transform, output);
                WriteGeometryPath(geometryDrawing.Geometry, output);
                var hasFill = geometryDrawing.Brush != null;
                var hasStroke = geometryDrawing.Pen != null;
                if (hasFill) WriteColor(geometryDrawing.Brush, false, output);
                if (hasStroke)
                {
                    WriteColor(geometryDrawing.Pen.Brush, true, output);
                    output.Append(PdfNumber(Math.Max(0.1, geometryDrawing.Pen.Thickness))).Append(" w\n");
                    output.Append(geometryDrawing.Pen.StartLineCap == PenLineCap.Round ? "1 J\n" : geometryDrawing.Pen.StartLineCap == PenLineCap.Square ? "2 J\n" : "0 J\n");
                    output.Append(geometryDrawing.Pen.LineJoin == PenLineJoin.Round ? "1 j\n" : geometryDrawing.Pen.LineJoin == PenLineJoin.Bevel ? "2 j\n" : "0 j\n");
                }
                if (hasFill && hasStroke) output.Append(UsesEvenOddFill(geometryDrawing.Geometry) ? "B*\n" : "B\n");
                else if (hasFill) output.Append(geometryDrawing.Geometry != null && geometryDrawing.Geometry.FillRule == FillRule.EvenOdd ? "f*\n" : "f\n");
                else if (hasStroke) output.Append("S\n");
                output.Append("Q\n");
                return;
            }

            var imageDrawing = drawing as ImageDrawing;
            if (imageDrawing != null)
            {
                var bitmap = imageDrawing.ImageSource as BitmapSource;
                if (bitmap == null || imageDrawing.Rect.IsEmpty) return;
                ImageAsset asset;
                if (!logoCache.TryGetValue(bitmap, out asset))
                {
                    asset = CreateLogoImage(bitmap, "Im" + logoCache.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (asset == null) return;
                    logoCache[bitmap] = asset;
                }
                images.Add(asset);
                output.Append("q\n");
                // ImageDrawing has no independent transform; its containing DrawingGroup transform is applied above.
                var rect = imageDrawing.Rect;
                output.Append(PdfNumber(rect.Width)).Append(" 0 0 -").Append(PdfNumber(rect.Height)).Append(' ')
                    .Append(PdfNumber(rect.X)).Append(' ').Append(PdfNumber(rect.Y + rect.Height)).Append(" cm\n/")
                    .Append(asset.Name).Append(" Do\nQ\n");
            }
        }

        private static bool UsesEvenOddFill(Geometry geometry)
        {
            var path = geometry as PathGeometry;
            if (path != null) return path.FillRule == FillRule.EvenOdd;
            var group = geometry as GeometryGroup;
            return group != null && group.FillRule == FillRule.EvenOdd;
        }

        private static void WriteTransform(Transform transform, StringBuilder output)
        {
            if (transform == null || transform.Value.IsIdentity) return;
            var matrix = transform.Value;
            output.Append(PdfNumber(matrix.M11)).Append(' ').Append(PdfNumber(matrix.M12)).Append(' ')
                .Append(PdfNumber(matrix.M21)).Append(' ').Append(PdfNumber(matrix.M22)).Append(' ')
                .Append(PdfNumber(matrix.OffsetX)).Append(' ').Append(PdfNumber(matrix.OffsetY)).Append(" cm\n");
        }

        private static void WriteGeometryPath(Geometry geometry, StringBuilder output)
        {
            if (geometry == null) return;
            var flattened = geometry.GetFlattenedPathGeometry(0.45, ToleranceType.Absolute);
            var path = flattened as PathGeometry;
            if (path == null) return;
            foreach (var figure in path.Figures)
            {
                output.Append(PdfNumber(figure.StartPoint.X)).Append(' ').Append(PdfNumber(figure.StartPoint.Y)).Append(" m\n");
                var current = figure.StartPoint;
                foreach (var segment in figure.Segments)
                {
                    var line = segment as LineSegment;
                    if (line != null)
                    {
                        output.Append(PdfNumber(line.Point.X)).Append(' ').Append(PdfNumber(line.Point.Y)).Append(" l\n");
                        current = line.Point;
                        continue;
                    }
                    var polyLine = segment as PolyLineSegment;
                    if (polyLine != null)
                    {
                        foreach (var point in polyLine.Points)
                        {
                            output.Append(PdfNumber(point.X)).Append(' ').Append(PdfNumber(point.Y)).Append(" l\n");
                            current = point;
                        }
                        continue;
                    }
                    var bezier = segment as BezierSegment;
                    if (bezier != null)
                    {
                        output.Append(PdfNumber(bezier.Point1.X)).Append(' ').Append(PdfNumber(bezier.Point1.Y)).Append(' ')
                            .Append(PdfNumber(bezier.Point2.X)).Append(' ').Append(PdfNumber(bezier.Point2.Y)).Append(' ')
                            .Append(PdfNumber(bezier.Point3.X)).Append(' ').Append(PdfNumber(bezier.Point3.Y)).Append(" c\n");
                        current = bezier.Point3;
                        continue;
                    }
                    var polyBezier = segment as PolyBezierSegment;
                    if (polyBezier != null)
                    {
                        for (var i = 0; i + 2 < polyBezier.Points.Count; i += 3)
                        {
                            var p1 = polyBezier.Points[i]; var p2 = polyBezier.Points[i + 1]; var p3 = polyBezier.Points[i + 2];
                            output.Append(PdfNumber(p1.X)).Append(' ').Append(PdfNumber(p1.Y)).Append(' ')
                                .Append(PdfNumber(p2.X)).Append(' ').Append(PdfNumber(p2.Y)).Append(' ')
                                .Append(PdfNumber(p3.X)).Append(' ').Append(PdfNumber(p3.Y)).Append(" c\n");
                            current = p3;
                        }
                        continue;
                    }
                    var quadratic = segment as QuadraticBezierSegment;
                    if (quadratic != null)
                    {
                        var c1 = new Point(current.X + (2.0 / 3.0) * (quadratic.Point1.X - current.X), current.Y + (2.0 / 3.0) * (quadratic.Point1.Y - current.Y));
                        var c2 = new Point(quadratic.Point2.X + (2.0 / 3.0) * (quadratic.Point1.X - quadratic.Point2.X), quadratic.Point2.Y + (2.0 / 3.0) * (quadratic.Point1.Y - quadratic.Point2.Y));
                        output.Append(PdfNumber(c1.X)).Append(' ').Append(PdfNumber(c1.Y)).Append(' ')
                            .Append(PdfNumber(c2.X)).Append(' ').Append(PdfNumber(c2.Y)).Append(' ')
                            .Append(PdfNumber(quadratic.Point2.X)).Append(' ').Append(PdfNumber(quadratic.Point2.Y)).Append(" c\n");
                        current = quadratic.Point2;
                    }
                }
                if (figure.IsClosed) output.Append("h\n");
            }
        }

        private static void WriteColor(Brush brush, bool stroke, StringBuilder output)
        {
            var solid = brush as SolidColorBrush;
            var color = solid == null ? Colors.Black : solid.Color;
            output.Append(PdfNumber(color.R / 255.0)).Append(' ')
                .Append(PdfNumber(color.G / 255.0)).Append(' ')
                .Append(PdfNumber(color.B / 255.0)).Append(stroke ? " RG\n" : " rg\n");
        }

        private static ImageAsset CreateLogoImage(BitmapSource source, string name)
        {
            try
            {
                var width = Math.Max(1, Math.Min(900, source.PixelWidth));
                var height = Math.Max(1, Math.Min(900, source.PixelHeight));
                var scale = Math.Min(1.0, Math.Min(900.0 / Math.Max(1, source.PixelWidth), 900.0 / Math.Max(1, source.PixelHeight)));
                width = Math.Max(1, (int)Math.Round(source.PixelWidth * scale));
                height = Math.Max(1, (int)Math.Round(source.PixelHeight * scale));
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
                    dc.DrawImage(source, new Rect(0, 0, width, height));
                }
                var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                rendered.Render(visual);
                var encoder = new JpegBitmapEncoder { QualityLevel = 94 };
                encoder.Frames.Add(BitmapFrame.Create(rendered));
                using (var stream = new MemoryStream())
                {
                    encoder.Save(stream);
                    return new ImageAsset { Name = name, Width = width, Height = height, Jpeg = stream.ToArray() };
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("PDF image conversion fallback: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        private static string PdfNumber(double value)
        {
            if (Double.IsNaN(value) || Double.IsInfinity(value)) return "0";
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
