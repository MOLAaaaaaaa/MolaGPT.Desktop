using System.Collections.Concurrent;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MolaGPT.Desktop.Services;
using SkiaSharp;
using Svg.Model;
using Svg.Skia;
using Svg.Skia.TypefaceProviders;

namespace MolaGPT.App.Rendering;

/// <summary>
/// Draws a page from the slides core's SVG with the fonts its layout was measured with.
/// Avalonia displays the bitmap and owns all editing and hit testing.
/// </summary>
internal sealed class SlidesPageRenderer(SlidesFontPack fonts)
{
    private const int MaxRasterDimension = 8192;
    private const int ImageCacheChars = 16 * 1024 * 1024;
    private ConcurrentDictionary<(string Family, bool Bold), SKTypeface> _faces = new();
    private readonly Dictionary<string, string> _imageUris = new(StringComparer.Ordinal);
    private int _imageChars;

    public SlidesFontPack Fonts => fonts;

    public void TrimForBackground()
    {
        // Draws already in flight still own their typefaces until the picture is complete.
        Interlocked.Exchange(ref _faces, new());
        lock (_imageUris)
        {
            _imageUris.Clear();
            _imageChars = 0;
        }
    }

    public Task EnsureFontsAsync(string svg, CancellationToken ct) => fonts.EnsureAsync(FindFamilies(XDocument.Parse(svg)), ct);

    /// <param name="svg">Output of <see cref="SlidesCore.Svg"/>.</param>
    /// <param name="images">Asset ID → cached file, for the images on this page.</param>
    /// <param name="transparent">For a layer drawn over the page; the SVG's own background must be transparent too.</param>
    public async Task<Bitmap> RenderAsync(string svg, IReadOnlyDictionary<string, (string Path, string Mime)> images,
        int pixels, bool transparent, CancellationToken ct)
    {
        var xml = XDocument.Parse(svg);
        var families = FindFamilies(xml);
        // A previously loaded Skia typeface can outlive the files used by the text editor.
        await fonts.EnsureAsync(families, ct);
        return await Task.Run(() => Draw(xml, families, images, pixels, transparent), ct);
    }

    private HashSet<string> FindFamilies(XDocument xml) => xml.Descendants()
            .Select(e => (string?)e.Attribute("font-family"))
            .OfType<string>()
            .SelectMany(Families)
            .Where(fonts.Knows)
            .ToHashSet(StringComparer.Ordinal);

    private Bitmap Draw(XDocument xml, HashSet<string> families, IReadOnlyDictionary<string, (string Path, string Mime)> images,
        int pixels, bool transparent)
    {
        var faces = Volatile.Read(ref _faces);
        foreach (var family in families)
            foreach (var bold in new[] { false, true })
                faces.GetOrAdd((family, bold), key =>
                {
                    using var data = SKData.CreateCopy(File.ReadAllBytes(fonts.PathFor(key.Family, key.Bold)
                        ?? throw new FileNotFoundException("演示文稿字体缺失", key.Family)));
                    return SKTypeface.FromData(data) ?? throw new InvalidDataException("演示文稿字体无法读取");
                });

        foreach (var attribute in xml.Descendants().Attributes().Where(a => a.Name.LocalName == "href").ToArray())
        {
            var value = attribute.Value;
            if (value.StartsWith('#')) continue;
            if (attribute.Parent!.Name.LocalName == "image" && value.StartsWith("asset:", StringComparison.Ordinal)
                && images.TryGetValue(Uri.UnescapeDataString(value[6..]), out var image) && File.Exists(image.Path))
                attribute.Value = ImageUri(image.Path, image.Mime);
            else attribute.Remove();
        }

        // Svg.Skia drops the source graphic for feDropShadow. Expand the slides core's
        // single-primitive shadow into the equivalent SVG filter primitives.
        var ns = xml.Root!.Name.Namespace;
        foreach (var shadow in xml.Descendants(ns + "feDropShadow").ToArray())
        {
            shadow.ReplaceWith(
                new XElement(ns + "feGaussianBlur", new XAttribute("in", "SourceAlpha"), shadow.Attribute("stdDeviation")!),
                new XElement(ns + "feOffset", shadow.Attribute("dx")!, shadow.Attribute("dy")!, new XAttribute("result", "offsetBlur")),
                new XElement(ns + "feFlood", shadow.Attribute("flood-color")!, shadow.Attribute("flood-opacity")!),
                new XElement(ns + "feComposite", new XAttribute("in2", "offsetBlur"), new XAttribute("operator", "in"),
                    new XAttribute("result", "shadow")),
                new XElement(ns + "feMerge",
                    new XElement(ns + "feMergeNode", new XAttribute("in", "shadow")),
                    new XElement(ns + "feMergeNode", new XAttribute("in", "SourceGraphic"))));
        }

        var settings = new SKSvgSettings();
        var provider = new Typefaces(faces);
        settings.TypefaceProviders!.Insert(0, provider);
        var model = new SkiaModel(settings);
        var fragment = Svg.SvgDocument.FromSvg<Svg.SvgDocument>(xml.ToString(SaveOptions.DisableFormatting));
        using var picture = SKSvg.ToPicture(fragment, model, new FontLoader(model, provider))
            ?? throw new InvalidDataException("无法绘制幻灯片");
        var bounds = picture.CullRect;
        var scale = Math.Min(pixels / Math.Max(1d, bounds.Width),
            MaxRasterDimension / Math.Max(1d, Math.Max(bounds.Width, bounds.Height)));
        var width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        var height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("无法分配幻灯片渲染缓冲区");
        surface.Canvas.Clear(transparent ? SKColors.Transparent : SKColors.White);
        surface.Canvas.Scale((float)scale);
        surface.Canvas.Translate(-bounds.Left, -bounds.Top);
        surface.Canvas.DrawPicture(picture);
        using var raster = surface.PeekPixels();
        return new Bitmap(PixelFormats.Bgra8888, AlphaFormat.Premul, raster.GetPixels(),
            new PixelSize(width, height), new Vector(96, 96), raster.RowBytes);
    }

    private string ImageUri(string path, string mime)
    {
        // Asset paths contain the content hash, so replacing an image uses a different key.
        lock (_imageUris)
        {
            if (_imageUris.TryGetValue(path, out var existing)) return existing;
            var uri = $"data:{mime};base64," + Convert.ToBase64String(File.ReadAllBytes(path));
            if (uri.Length > ImageCacheChars) return uri;
            if (_imageChars + uri.Length > ImageCacheChars) { _imageUris.Clear(); _imageChars = 0; }
            _imageUris.Add(path, uri);
            _imageChars += uri.Length;
            return uri;
        }
    }

    private static IEnumerable<string> Families(string attribute) =>
        attribute.Split(',').Select(name => name.Trim().Trim('\'', '"')).Where(name => name.Length > 0);

    private sealed class Typefaces(ConcurrentDictionary<(string Family, bool Bold), SKTypeface> faces) : ITypefaceProvider
    {
        public SKTypeface? FromFamilyName(string fontFamily, SKFontStyleWeight weight, SKFontStyleWidth width, SKFontStyleSlant slant) =>
            Find(fontFamily, (int)weight >= 600);

        public SKTypeface? Find(string fontFamily, bool bold)
        {
            foreach (var name in Families(fontFamily))
                if (faces.TryGetValue((name, bold), out var face)) return face;
            return null;
        }
    }

    /// <summary>
    /// Svg.Skia picks fallback fonts per character from the system font manager, which never sees
    /// these fonts. Characters the slide font covers stay in it; only the rest fall back, as in PowerPoint.
    /// </summary>
    private sealed class FontLoader(SkiaModel model, Typefaces typefaces) : ISvgAssetLoader
    {
        private readonly SkiaSvgAssetLoader _system = new(model);

        public ShimSkiaSharp.SKImage LoadImage(Stream stream) => _system.LoadImage(stream);

        public List<TypefaceSpan> FindTypefaces(string? text, ShimSkiaSharp.SKPaint paint)
        {
            if (string.IsNullOrEmpty(text) || paint.Typeface is not { FamilyName: { } family } preferred
                || typefaces.Find(family, (int)preferred.FontWeight >= 600) is not { } face)
                return _system.FindTypefaces(text, paint);
            using var font = new SKFont(face, paint.TextSize);
            var spans = new List<TypefaceSpan>();
            var start = 0;
            bool? covered = null;
            void Flush(int end)
            {
                if (end <= start) return;
                var run = text[start..end];
                if (covered == true) spans.Add(new TypefaceSpan(run, font.MeasureText(run), preferred));
                else spans.AddRange(_system.FindTypefaces(run, paint));
                start = end;
            }
            for (var i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
            {
                var has = face.ContainsGlyph(char.ConvertToUtf32(text, i));
                if (covered is { } previous && previous != has) Flush(i);
                covered = has;
            }
            Flush(text.Length);
            return spans;
        }
    }
}
