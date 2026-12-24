using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PipouScan;

/// <summary>Une page scannée : le fichier d'origine n'est jamais modifié, les retouches sont appliquées à l'export.</summary>
public class ScanPage
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    public required string File { get; init; }
    public required int Dpi { get; init; }
    public required int W { get; init; }
    public required int H { get; init; }
    public int Rot { get; set; }
    public Rect Crop { get; set; } = new(0, 0, 1, 1);
    public int Rev { get; set; }
    /// <summary>Inclinaison mesurée, en degrés, et niveaux de noir et de blanc. Mesurés une fois, appliqués sur demande.</summary>
    public double Tilt { get; init; }
    public (int Lo, int Hi)? Levels { get; init; }
    public bool Skew { get; set; }
    public bool Clean { get; set; }
    public bool Untouched => !(Skew && Tilt != 0) && !(Clean && Levels != null) && Rot == 0 && Crop == new Rect(0, 0, 1, 1);
    public object Dto()
    {
        double w = W * Crop.Width, h = H * Crop.Height;
        return new { id = Id, rev = Rev, dpi = Dpi, w = Rot % 180 == 0 ? w : h, h = Rot % 180 == 0 ? h : w, cropped = Crop != new Rect(0, 0, 1, 1) };
    }

    /// <summary>Recadre depuis un rectangle (0 à 1) tracé sur la page telle qu'affichée, donc déjà tournée et recadrée.</summary>
    public void ApplyCrop(double x, double y, double w, double h)
    {
        var r = Rot switch
        {
            90 => new Rect(y, 1 - x - w, h, w),
            180 => new Rect(1 - x - w, 1 - y - h, w, h),
            270 => new Rect(1 - y - h, x, h, w),
            _ => new Rect(x, y, w, h)
        };
        Crop = new(Crop.X + r.X * Crop.Width, Crop.Y + r.Y * Crop.Height, r.Width * Crop.Width, r.Height * Crop.Height);
        Rev++;
    }
}

public static class Img
{
    /// <summary>Les objets graphiques WPF demandent un thread STA.</summary>
    public static Task<T> Sta<T>(Func<T> f)
    {
        var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var th = new Thread(() => { try { t.SetResult(f()); } catch (Exception e) { t.SetException(e); } }) { IsBackground = true };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        return t.Task;
    }

    public static BitmapSource Load(string path, int decodeWidth = 0)
    {
        using var s = File.OpenRead(path);
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (decodeWidth > 0) b.DecodePixelWidth = decodeWidth;
        b.StreamSource = s;
        b.EndInit();
        b.Freeze();
        return b;
    }

    public static (int W, int H) SizeOf(string path)
    {
        using var s = File.OpenRead(path);
        var f = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        return (f.PixelWidth, f.PixelHeight);
    }

    static BitmapSource Frozen(BitmapSource b) { b.Freeze(); return b; }
    public static BitmapSource Rotate(BitmapSource b, int deg) => deg % 360 == 0 ? b : Frozen(new TransformedBitmap(b, new RotateTransform(deg)));
    public static BitmapSource Convert(BitmapSource b, PixelFormat f) => b.Format == f ? b : Frozen(new FormatConvertedBitmap(b, f, null, 0));

    /// <summary>Rend une page scannée avec ses retouches. maxWidth = 0 pour la pleine définition.</summary>
    public static BitmapSource Render(ScanPage p, int maxWidth = 0, int bri = 0, int con = 0)
    {
        BitmapSource b = Load(p.File, maxWidth > 0 && maxWidth < p.W ? maxWidth : 0);
        if (p.Skew && p.Tilt != 0) b = Straighten(b, p.Tilt);
        if (p.Crop != new Rect(0, 0, 1, 1))
        {
            int x = (int)Math.Clamp(p.Crop.X * b.PixelWidth, 0, b.PixelWidth - 1), y = (int)Math.Clamp(p.Crop.Y * b.PixelHeight, 0, b.PixelHeight - 1);
            int w = (int)Math.Clamp(Math.Round(p.Crop.Width * b.PixelWidth), 1, b.PixelWidth - x), h = (int)Math.Clamp(Math.Round(p.Crop.Height * b.PixelHeight), 1, b.PixelHeight - y);
            b = Frozen(new CroppedBitmap(b, new Int32Rect(x, y, w, h)));
        }
        b = Rotate(b, p.Rot);
        if (p.Clean && p.Levels is { } l) b = Stretch(b, l.Lo, l.Hi);
        return Adjust(b, bri, con);
    }

    static BitmapSource Straighten(BitmapSource b, double tilt)
    {
        int w = b.PixelWidth, h = b.PixelHeight;
        bool gray = b.Format == PixelFormats.Gray8;
        var v = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.HighQuality);
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            dc.PushTransform(new RotateTransform(-tilt, w / 2.0, h / 2.0));
            dc.DrawImage(b, new Rect(0, 0, w, h));
        }
        var t = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        t.Render(v);
        t.Freeze();
        return gray ? Convert(t, PixelFormats.Gray8) : t;
    }

    static BitmapSource Stretch(BitmapSource b, int lo, int hi)
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)Math.Round(255 * Math.Clamp((i - lo) / (double)(hi - lo), 0, 1));
        return Map(b, lut);
    }

    /// <summary>Mesure l'inclinaison du texte et les niveaux du papier et de l'encre.</summary>
    public static (double Tilt, (int, int)? Levels) Measure(string file)
    {
        var b = Load(file, 1000);
        var px = Gray(b);
        int w = b.PixelWidth, h = b.PixelHeight, mx = w / 25, my = h / 25;
        var hist = new int[256]; int n = 0;
        for (int y = my; y < h - my; y++) for (int x = mx; x < w - mx; x++) { hist[px[y * w + x]]++; n++; }
        int paper = 255; for (int i = 0; i < 256; i++) if (hist[i] >= hist[paper]) paper = i;
        // Pas de papier clair dominant : c'est une photo, on n'y touche pas.
        (int, int)? levels = null;
        if (paper >= 190)
        {
            int lo = 0, seen = 0;
            while (lo < 95 && (seen += hist[lo]) < n * 0.003) lo++;
            levels = (lo, Math.Max(lo + 60, paper - 16));
        }

        // Les lignes de texte bien horizontales donnent les profils les plus contrastés.
        int cut = Math.Min(paper - 60, 170);
        var pts = new List<(int X, int Y)>();
        for (int y = my; y < h - my; y++) for (int x = mx; x < w - mx; x++) if (px[y * w + x] < cut && px[(y - 1) * w + x] >= cut) pts.Add((x - w / 2, y));
        if (pts.Count < 300) return (0, levels);
        if (pts.Count > 60000) pts = pts.Where((_, i) => i % (pts.Count / 60000 + 1) == 0).ToList();
        double Score(double deg)
        {
            double t = Math.Tan(deg * Math.PI / 180); int off = w / 8;
            var rows = new int[h + 2 * off];
            foreach (var (x, y) in pts) { int k = (int)Math.Round(y - x * t) + off; if (k >= 0 && k < rows.Length) rows[k]++; }
            double s = 0; foreach (var v in rows) s += (double)v * v;
            return s;
        }
        double best = 0, top = Score(0), flat = top;
        for (double a = -7; a <= 7; a += .25) { var s = Score(a); if (s > top) { top = s; best = a; } }
        double c = best;
        for (double a = c - .25; a <= c + .25; a += .05) { var s = Score(a); if (s > top) { top = s; best = a; } }
        return (Math.Abs(best) >= .15 && Math.Abs(best) < 6.9 && top > flat * 1.12 ? Math.Round(best, 2) : 0, levels);
    }

    /// <summary>Mêmes formules que les filtres CSS de l'aperçu, pour que l'export soit identique.</summary>
    public static BitmapSource Adjust(BitmapSource b, int bri, int con)
    {
        if (bri == 0 && con == 0) return b;
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double v = Math.Clamp(i / 255.0 * (1 + bri / 100.0), 0, 1);
            lut[i] = (byte)Math.Round(255 * Math.Clamp((v - .5) * (1 + con / 100.0) + .5, 0, 1));
        }
        return Map(b, lut);
    }

    static BitmapSource Map(BitmapSource b, byte[] lut)
    {
        var f = b.Format == PixelFormats.Gray8 ? PixelFormats.Gray8 : PixelFormats.Bgr24;
        b = Convert(b, f);
        int st = (b.PixelWidth * f.BitsPerPixel + 7) / 8;
        var px = new byte[(long)st * b.PixelHeight];
        b.CopyPixels(px, st, 0);
        Parallel.For(0, b.PixelHeight, y => { for (long i = (long)y * st, e = i + st; i < e; i++) px[i] = lut[px[i]]; });
        return Frozen(BitmapSource.Create(b.PixelWidth, b.PixelHeight, b.DpiX, b.DpiY, f, null, px, st));
    }

    /// <summary>Noir et blanc franc : seuil calculé par la méthode d'Otsu.</summary>
    public static byte[] Threshold(byte[] jpeg)
    {
        using var ms = new MemoryStream(jpeg);
        var b = Convert(BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0], PixelFormats.Gray8);
        var px = Gray(b);
        var h = new long[256];
        foreach (var v in px) h[v]++;
        double sum = 0, sb = 0, best = -1; long wb = 0; int t = 128;
        for (int i = 0; i < 256; i++) sum += (double)i * h[i];
        for (int i = 0; i < 256; i++)
        {
            wb += h[i]; long wf = px.Length - wb;
            if (wb == 0) continue; if (wf == 0) break;
            sb += (double)i * h[i];
            double d = sb / wb - (sum - sb) / wf, v = (double)wb * wf * d * d;
            if (v > best) { best = v; t = i; }
        }
        t = Math.Clamp(t, 100, 190);
        var lut = new byte[256];
        for (int i = t + 1; i < 256; i++) lut[i] = 255;
        return Encode(Map(b, lut), "JPEG", 95);
    }

    static byte[] Gray(BitmapSource b)
    {
        b = Convert(b, PixelFormats.Gray8);
        var px = new byte[b.PixelWidth * b.PixelHeight];
        b.CopyPixels(px, b.PixelWidth, 0);
        return px;
    }

    public static bool IsBlank(string file)
    {
        var b = Load(file, 400);
        var px = Gray(b);
        int w = b.PixelWidth, h = b.PixelHeight, mx = w / 16, my = h / 16; // les bords portent souvent une ombre
        double mean = 0; int n = 0, dark = 0;
        for (int y = my; y < h - my; y++) for (int x = mx; x < w - mx; x++) { mean += px[y * w + x]; n++; }
        mean /= n;
        for (int y = my; y < h - my; y++) for (int x = mx; x < w - mx; x++) if (px[y * w + x] < mean - 28) dark++;
        return mean > 150 && dark < n * 0.0004;
    }

    public static byte[] Encode(BitmapSource b, string fmt, int quality = 90, int dpi = 0)
    {
        if (fmt == "JPEG" && b.Format != PixelFormats.Gray8) b = Convert(b, PixelFormats.Bgr24);
        if (dpi > 0) b = WithDpi(b, dpi);
        BitmapEncoder e = fmt == "PNG" ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = quality };
        e.Frames.Add(BitmapFrame.Create(b));
        using var ms = new MemoryStream();
        e.Save(ms);
        return ms.ToArray();
    }

    public static BitmapSource WithDpi(BitmapSource b, int dpi)
    {
        if (b.Format != PixelFormats.Gray8) b = Convert(b, PixelFormats.Bgr24);
        int st = (b.PixelWidth * b.Format.BitsPerPixel + 7) / 8;
        var px = new byte[(long)st * b.PixelHeight];
        b.CopyPixels(px, st, 0);
        return Frozen(BitmapSource.Create(b.PixelWidth, b.PixelHeight, dpi, dpi, b.Format, null, px, st));
    }
}

public record PdfPageData(byte[] Jpeg, int Dpi, OcrPage? Text = null);

/// <summary>PDF minimal : une image JPEG par page, à sa taille réelle, avec le texte lu en calque invisible.</summary>
public static class PdfWriter
{
    public static void Write(Stream o, IEnumerable<PdfPageData> pages)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var pos = new SortedDictionary<int, long>();
        long at = 0;
        void B(byte[] b) { o.Write(b); at += b.Length; }
        void T(string s) => B(Encoding.Latin1.GetBytes(s));
        T("%PDF-1.4\n%âãÏÓ\n");
        int n = 4; var kids = new List<int>();
        foreach (var (jpg, dpi, text) in pages)
        {
            var (w, h, comp) = JpegInfo(jpg);
            string pw = (w * 72.0 / dpi).ToString("0.##", inv), ph = (h * 72.0 / dpi).ToString("0.##", inv);
            string c = $"q {pw} 0 0 {ph} 0 0 cm /I Do Q" + Layer(text, w * 72.0 / dpi, h * 72.0 / dpi);
            kids.Add(n);
            pos[n] = at; T($"{n} 0 obj\n<</Type/Page/Parent 2 0 R/MediaBox[0 0 {pw} {ph}]/Resources<</XObject<</I {n + 1} 0 R>>/Font<</F 3 0 R>>>>/Contents {n + 2} 0 R>>\nendobj\n");
            pos[n + 1] = at; T($"{n + 1} 0 obj\n<</Type/XObject/Subtype/Image/Width {w}/Height {h}/ColorSpace/{(comp == 1 ? "DeviceGray" : "DeviceRGB")}/BitsPerComponent 8/Filter/DCTDecode/Length {jpg.Length}>>\nstream\n");
            B(jpg); T("\nendstream\nendobj\n");
            pos[n + 2] = at; T($"{n + 2} 0 obj\n<</Length {c.Length}>>\nstream\n{c}\nendstream\nendobj\n");
            n += 3;
        }
        pos[1] = at; T("1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n");
        pos[2] = at; T($"2 0 obj\n<</Type/Pages/Count {kids.Count}/Kids[{string.Join(' ', kids.Select(k => $"{k} 0 R"))}]>>\nendobj\n");
        pos[3] = at; T("3 0 obj\n<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>\nendobj\n");
        long x = at;
        T($"xref\n0 {n}\n0000000000 65535 f \n" + string.Concat(pos.Values.Select(p => $"{p:D10} 00000 n \n")));
        T($"trailer\n<</Size {n}/Root 1 0 R>>\nstartxref\n{x}\n%%EOF\n");
    }

    static readonly GlyphTypeface? Arial = new Typeface("Arial").TryGetGlyphTypeface(out var g) ? g : null; // mêmes chasses qu'Helvetica
    static readonly Encoding Ansi = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    /// <summary>Chaque mot est écrit à sa place en mode invisible (3 Tr), étiré à sa largeur réelle.</summary>
    static string Layer(OcrPage? p, double pw, double ph)
    {
        if (p == null || p.Lines.Count == 0) return "";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder("\nBT 3 Tr\n");
        foreach (var line in p.Lines) foreach (var w in line)
        {
            var bytes = Ansi.GetBytes(w.Text);
            double size = Math.Max(1, w.Box.Height * ph), nat = 0;
            foreach (var c in w.Text) nat += Arial != null && Arial.CharacterToGlyphMap.TryGetValue(c, out var gi) ? Arial.AdvanceWidths[gi] : .5;
            double z = Math.Clamp(100 * w.Box.Width * pw / Math.Max(.01, nat * size), 5, 500);
            sb.Append(inv, $"/F {size:0.##} Tf {z:0.#} Tz 1 0 0 1 {w.Box.X * pw:0.##} {ph - w.Box.Bottom * ph + size * .15:0.##} Tm (");
            foreach (var b in bytes) { if (b is (byte)'(' or (byte)')' or (byte)'\\') sb.Append('\\').Append((char)b); else if (b is < 32 or > 126) sb.Append('\\').Append(System.Convert.ToString(b, 8).PadLeft(3, '0')); else sb.Append((char)b); }
            sb.Append(" ) Tj\n");
        }
        return sb.Append("ET").ToString();
    }

    static (int W, int H, int Comp) JpegInfo(byte[] d)
    {
        int i = 2;
        while (i + 9 < d.Length)
        {
            if (d[i] != 0xFF) { i++; continue; }
            byte m = d[i + 1];
            if (m == 0xFF) { i++; continue; }
            if (m is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                return ((d[i + 7] << 8) | d[i + 8], (d[i + 5] << 8) | d[i + 6], d[i + 9]);
            i += m is 1 or (>= 0xD0 and <= 0xD8) ? 2 : 2 + ((d[i + 2] << 8) | d[i + 3]);
        }
        throw new UserError("Une image scannée est abîmée.");
    }
}
