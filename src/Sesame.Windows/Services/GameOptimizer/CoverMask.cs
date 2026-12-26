using System.Reflection;
using SkiaSharp;
using IoPath = System.IO.Path;

namespace Sesame.Services.GameOptimizer;

public static class CoverMask
{
    private static readonly Dictionary<string, byte[]> LogoCache = new(StringComparer.OrdinalIgnoreCase);
    public const int PortraitWidth = 600;
    public const int PortraitHeight = 900;
    public const int LandscapeWidth = 920;
    public const int LandscapeHeight = 430;

    public static byte[] Portrait(byte[]? source, SystemProfile system, bool romHack = false, bool translation = false) =>
        Apply(source, PortraitWidth, PortraitHeight, system, romHack, translation);

    public static byte[] Landscape(byte[]? source, SystemProfile system, bool romHack = false, bool translation = false) =>
        Apply(source, LandscapeWidth, LandscapeHeight, system, romHack, translation);

    public static SKBitmap? Decode(byte[]? source)
    {
        if (source is not { Length: > 0 and <= 24 * 1024 * 1024 }) return null;
        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 32_000_000) return null;
        return SKBitmap.Decode(codec);
    }

    public static byte[] Png(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static byte[] FitOnlyPublic(byte[]? source, int width, int height) =>
        Render(source, width, height, null, false, false);

    public static byte[] Apply(byte[]? source, int width, int height, SystemProfile system,
        bool romHack = false, bool translation = false) =>
        Render(source, width, height, OptimizerSettings.UseMaskFor(system.Id) ? system : null, romHack, translation);

    private static byte[] Render(byte[]? source, int width, int height, SystemProfile? system,
        bool romHack, bool translation)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
        var theme = MaskTheme.For(system?.Id ?? "");
        canvas.Clear(system == null ? new SKColor(16, 16, 20) : theme.Backdrop);
        var bar = system == null ? 0 : Math.Max(72, (int)Math.Round(height * (height > width ? .14 : .22)));
        var footer = romHack || translation ? bar : 0;
        using var image = Decode(source);
        if (image != null)
        {
            var crop = Content(image);
            var slot = new SKRect(0, bar, width, height - footer);
            canvas.Save();
            canvas.ClipRect(slot);
            canvas.DrawBitmap(image, crop, slot.AspectFit(crop.Size), paint);
            canvas.Restore();
        }

        if (system != null)
        {
            using var face = SKTypeface.FromFamilyName(null, SKFontStyle.Bold);
            paint.Typeface = face;
            paint.Color = theme.Bar;
            canvas.DrawRect(0, 0, width, bar, paint);
            paint.Color = theme.Accent;
            canvas.DrawRect(0, bar - 5, width, 5, paint);
            float pad = bar / 8f;
            float left = pad;
            using var logo = Decode(LoadLogo(system.Id));
            if (logo != null)
            {
                var bounds = LogoBounds(logo, system.Id);
                var rect = new SKRect(pad, pad, width * .62f, bar - pad).AspectFit(bounds.Size);
                rect.Offset(pad - rect.Left, 0);
                canvas.DrawBitmap(logo, bounds, rect, paint);
                left = rect.Right + pad;
            }
            if (left < bar * 1.65f)
                Label(system.Name, left, 0, width - left - pad, theme.Text, false);
            if (footer > 0)
            {
                var w = romHack && translation ? width / 2 : width;
                if (romHack) Footer("ROM hack", 0, w, "C2185B", SKColors.White);
                if (translation) Footer("NL translation", width - w, w, "FF8833", SKColor.Parse("181C36"));
            }
        }
        return Png(bitmap);

        void Footer(string text, int x, int w, string color, SKColor ink)
        {
            paint.Color = SKColor.Parse(color);
            canvas.DrawRect(x, height - bar, w, bar, paint);
            Label(text, x, height - bar, w, ink, true);
        }

        void Label(string text, float x, float y, float w, SKColor ink, bool center)
        {
            paint.Color = ink;
            paint.TextSize = Math.Min(36, bar * .35f);
            paint.TextSize *= Math.Min(1, (w - 12) / Math.Max(1, paint.MeasureText(text)));
            paint.TextAlign = center ? SKTextAlign.Center : SKTextAlign.Left;
            canvas.DrawText(text, center ? x + w / 2 : x,
                y + (bar - paint.FontMetrics.Ascent - paint.FontMetrics.Descent) / 2 - 2, paint);
        }
    }

    // Only strip known SESAME colours on Steam-sized artwork. A letterbox or
    // a flat-colour illustration alone is never evidence of a platform label.
    private static SKRect Content(SKBitmap image)
    {
        var rect = new SKRect(0, 0, image.Width, image.Height);
        if ((image.Width, image.Height) is not ((600, 900) or (920, 430))) return rect;
        var bar = image.Height == 900 ? 126 : 95;
        foreach (var profile in SystemCatalog.All.Concat(SystemCatalog.Extra))
        {
            var theme = MaskTheme.For(profile.Id);
            if (!Stripe(bar - 3, theme.Accent) || !Stripe(3, theme.Bar)) continue;
            rect.Top = bar;
            if (Stripe(image.Height - 8, SKColor.Parse("C2185B"), SKColor.Parse("FF8833"), SKColor.Parse("FF6B00")))
                rect.Bottom -= bar;
            break;
        }
        return rect;

        bool Stripe(int y, params SKColor[] colors)
        {
            for (var x = 5; x < image.Width; x += 17)
                if (!colors.Contains(image.GetPixel(x, y))) return false;
            return true;
        }
    }

    private static SKRect LogoBounds(SKBitmap logo, string id)
    {
        var left = logo.Width;
        var right = 0;
        var top = logo.Height;
        var bottom = 0;
        for (var y = 0; y < logo.Height; y++)
        for (var x = 0; x < logo.Width; x++)
        {
            var c = logo.GetPixel(x, y);
            if (c.Alpha < 20) continue;
            if (id == "n64" && !(c.Red > 180 && c.Green > 140 && c.Blue < 130 ||
                c.Green > 110 && c.Green > c.Red + 15 && c.Green > c.Blue)) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x + 1);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y + 1);
        }
        return left < right ? new SKRect(left, top, right, bottom) : new SKRect(0, 0, logo.Width, logo.Height);
    }

    private static byte[]? LoadLogo(string id)
    {
        lock (LogoCache)
        {
            if (LogoCache.TryGetValue(id, out var cached))
                return cached.Length == 0 ? null : cached;

            foreach (var name in new[] { id, id + "icon", id + "word" })
            {
                var file = IoPath.Combine(AppContext.BaseDirectory, "Assets", "Logos", name + ".png");
                if (File.Exists(file))
                {
                    var data = File.ReadAllBytes(file);
                    LogoCache[id] = data;
                    return data;
                }

                var resource = "Sesame.Assets.Logos." + name + ".png";
                using var stream =
                    typeof(CoverMask).Assembly.GetManifestResourceStream(resource)
                    ?? Assembly.GetEntryAssembly()?.GetManifestResourceStream(resource);
                if (stream is null) continue;
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                var embedded = ms.ToArray();
                LogoCache[id] = embedded;
                return embedded;
            }

            LogoCache[id] = [];
            return null;
        }
    }

    private readonly record struct MaskTheme(
        SKColor Bar, SKColor Accent, SKColor Text, SKColor Backdrop)
    {
        public static MaskTheme For(string id) => id switch
        {
            "nes" => T("C41E3A", "F4D35E", "FFFFFF"),
            "snes" => T("5B3A9C", "E0C3FC", "FFFFFF"),
            "n64" => T("1C3D3A", "E8D54A", "F4F1DE"),
            "gc" => T("5944C6", "9AE6FF", "FFFFFF"),
            "wii" => T("E8EEF4", "1B4F9C", "12325C"),
            "wiiu" => T("1B9E77", "F7F7F7", "FFFFFF"),
            "switch" => T("2B2B2B", "E60012", "FFFFFF"),
            "gb" => T("306230", "9BBC0F", "F0F8C8"),
            "gbc" => T("2D5A27", "F8D030", "FFFFFF"),
            "gba" => T("4A478A", "B8B5FF", "FFFFFF"),
            "nds" => T("1F5FA8", "7EC8FF", "FFFFFF"),
            "3ds" => T("5C5C5C", "E60012", "FFFFFF"),
            "genesis" => T("123A7A", "C0C0C0", "FFFFFF"),
            "sms" => T("1A1A6C", "FFD200", "FFFFFF"),
            "saturn" => T("2A2458", "C0C0C0", "FFFFFF"),
            "dc" => T("FF6600", "FFFFFF", "FFFFFF"),
            "ps1" => T("6E6E6E", "FFFFFF", "FFFFFF"),
            "ps2" => T("003791", "7EB6FF", "FFFFFF"),
            "psp" => T("1A1A1A", "C0C0C0", "F2F2F2"),
            "vita" => T("003791", "E8E8E8", "FFFFFF"),
            "arcade" => T("F5C518", "C41E3A", "1A1A1A"),
            "xbox" => T("107C10", "9BF00B", "FFFFFF"),
            "hydra" => T("1B1B2A", "7C5CFF", "FFFFFF"),
            "app" => T("2A2A2A", "2AD4C5", "FFFFFF"),
            _ => T("1A4D56", "2AD4C5", "FFFFFF")
        };

        private static MaskTheme T(string bar, string accent, string text)
        {
            var color = SKColor.Parse(bar);
            return new MaskTheme(color, SKColor.Parse(accent), SKColor.Parse(text),
                new SKColor((byte)(color.Red / 4), (byte)(color.Green / 4), (byte)(color.Blue / 4)));
        }
    }
}
