using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PipouScan;

public class PrintOptions
{
    public string File { get; set; } = "";
    public int Copies { get; set; } = 1;
    public string Range { get; set; } = "";
    public bool Mono { get; set; }
    public string Sides { get; set; } = "Non";
    public string Orient { get; set; } = "Auto";
    public string Size { get; set; } = "A4";
    public string Quality { get; set; } = "Normale";
    public string Media { get; set; } = "Papier ordinaire";
    public string Scale { get; set; } = "Ajuster";
    public string Optimize { get; set; } = "Auto";
    public int Nup { get; set; } = 1;
    public bool Reverse { get; set; }
    public bool Borderless { get; set; }
    public bool Booklet { get; set; }
    [JsonIgnore] public string JobName { get; set; } = "PipouScan";
    [JsonIgnore] public Caps Caps { get; private set; } = new();

    // Dimensions en centièmes de millimètre, comme dans IPP.
    public static readonly Dictionary<string, (int W, int H)> Sizes = new()
    {
        ["A4"] = (21000, 29700), ["A3"] = (29700, 42000), ["A5"] = (14800, 21000), ["A6"] = (10500, 14800), ["B5"] = (17600, 25000),
        ["Letter"] = (21590, 27940), ["Legal"] = (21590, 35560), ["10 × 15 cm"] = (10160, 15240), ["13 × 18 cm"] = (12700, 17780),
        ["Enveloppe DL"] = (11000, 22000), ["Enveloppe C5"] = (16200, 22900), ["Enveloppe C6"] = (11400, 16200)
    };
    /// <summary>Début du nom normalisé de chaque format (PWG 5101.1).</summary>
    public static readonly Dictionary<string, string> PwgNames = new()
    {
        ["A4"] = "iso_a4_", ["A3"] = "iso_a3_", ["A5"] = "iso_a5_", ["A6"] = "iso_a6_", ["B5"] = "iso_b5_", ["Letter"] = "na_letter_", ["Legal"] = "na_legal_",
        ["10 × 15 cm"] = "na_index-4x6_", ["13 × 18 cm"] = "na_5x7_", ["Enveloppe DL"] = "iso_dl_", ["Enveloppe C5"] = "iso_c5_", ["Enveloppe C6"] = "iso_c6_"
    };
    public static readonly Dictionary<string, string> Medias = new()
    {
        ["Papier ordinaire"] = "stationery", ["Papier léger"] = "stationery-lightweight", ["Papier épais"] = "stationery-heavyweight",
        ["Papier photo HP"] = "com.hp-photographic-glossy", ["Autre papier photo"] = "com.hp-photographic-inkjet",
        ["Mat présentation HP"] = "com.hp-matte-presentation", ["Mat brochure HP"] = "com.hp-matte-brochure", ["Brillant brochure HP"] = "com.hp-specialty-glossy",
        ["Papier photo"] = "photographic", ["Papier photo brillant"] = "photographic-glossy", ["Papier photo satiné"] = "photographic-satin", ["Papier photo mat"] = "photographic-matte",
        ["Papier cartonné"] = "cardstock", ["Papier recyclé"] = "stationery-recycled", ["Papier à en-tête"] = "stationery-letterhead", ["Enveloppe"] = "envelope", ["Étiquettes"] = "labels"
    };

    public string IppSides => Sides switch { "Bord long" => "two-sided-long-edge", "Bord court" => "two-sided-short-edge", _ => "one-sided" };
    public int IppQuality => Quality switch { "Brouillon" => 3, "Supérieure" => 5, _ => 4 };
    public string IppOptimize => Optimize switch { "Texte" => "text", "Photo" => "photo", "Graphiques" => "graphics", _ => "auto" };

    public void Check()
    {
        if (!Sizes.ContainsKey(Size) || !Medias.ContainsKey(Media) || Nup is not (1 or 2 or 4 or 6)) throw new UserError("Ces réglages d'impression ne sont pas valides.");
        Copies = Math.Clamp(Copies, 1, 99);
        if (Booklet)
        {
            if (Borderless) throw new UserError("Le livret s'imprime avec des marges. Désactive le sans bordure.");
            Nup = 2; Sides = "Bord court"; Reverse = false;
        }
        if (Borderless && Sides != "Non") throw new UserError("Le sans bordure et le recto verso ne vont pas ensemble. Choisis l'un des deux.");
        if (Sides != "Non" && Media.Contains("photo")) throw new UserError("Le papier photo s'imprime sur une seule face. Désactive le recto verso.");
    }

    /// <summary>Adapte la demande à l'imprimante choisie, ou explique ce qu'elle ne sait pas faire.</summary>
    public PrintOptions Fit(Caps c)
    {
        Caps = c;
        if (!c.Print) throw new UserError("Cette imprimante ne sait pas imprimer sans le pilote de son fabricant.");
        if (!c.Color) Mono = true;
        if (!c.Sizes.Contains(Size)) throw new UserError($"Cette imprimante ne prend pas le format {Size}.");
        if (!c.Medias.Contains(Media)) throw new UserError($"Cette imprimante ne propose pas « {Media} ». Choisis un autre papier.");
        if (Sides != "Non" && !c.Duplex) throw new UserError(Booklet ? "Le livret demande une imprimante recto verso." : "Cette imprimante ne fait pas le recto verso toute seule.");
        if (Borderless && !c.Borderless) throw new UserError("Cette imprimante ne sait pas imprimer sans bordure.");
        return this;
    }

    /// <summary>« 1-3, 5 » → pages 0,1,2,4. Vide = toutes.</summary>
    public List<int> Pages(int count)
    {
        if (string.IsNullOrWhiteSpace(Range)) return Enumerable.Range(0, count).ToList();
        var l = new List<int>();
        foreach (var part in Range.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Regex.Match(part, @"^(\d{1,5})(?:\s*-\s*(\d{1,5}))?$");
            if (!m.Success) throw new UserError("Pages à corriger. Exemple : 1-3, 5");
            int a = int.Parse(m.Groups[1].Value), b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
            for (int i = Math.Max(a, 1); i <= Math.Min(b, count); i++) if (!l.Contains(i - 1)) l.Add(i - 1);
        }
        return l.Count > 0 ? l : throw new UserError($"Ce document a {count} page{(count > 1 ? "s" : "")} : aucune ne correspond.");
    }
}

/// <summary>Un fichier à imprimer, PDF ou image.</summary>
public class PrintFile
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; private init; } = "";
    public string Path { get; private init; } = "";
    public int Count { get; private init; } = 1;
    PdfDocument? pdf;
    (int Page, BitmapSource Bmp)? cache;
    public static readonly string[] Extensions = [".pdf", ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp", ".gif"];

    public static async Task<PrintFile> Open(string path)
    {
        string name = System.IO.Path.GetFileName(path), ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (!Extensions.Contains(ext)) throw new UserError($"{name} : ce type de fichier n'est pas encore pris en charge. Exporte-le en PDF.");
        try
        {
            if (ext == ".pdf")
            {
                // Chargé en mémoire : le fichier reste libre d'être renommé ou supprimé.
                PdfDocument d;
                if (new FileInfo(path).Length > 300_000_000) d = await PdfDocument.LoadFromFileAsync(await StorageFile.GetFileFromPathAsync(path));
                else
                {
                    var mem = new InMemoryRandomAccessStream();
                    using (var src = System.IO.File.OpenRead(path)) await RandomAccessStream.CopyAsync(src.AsInputStream(), mem);
                    mem.Seek(0);
                    d = await PdfDocument.LoadFromStreamAsync(mem);
                }
                return new() { Name = name, Path = path, Count = (int)d.PageCount, pdf = d };
            }
            return await Task.Run(() =>
            {
                using var s = System.IO.File.OpenRead(path);
                return new PrintFile { Name = name, Path = path, Count = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames.Count };
            });
        }
        catch (Exception e) when (e is not UserError)
        {
            throw new UserError(e.HResult == unchecked((int)0x8007052B) ? $"{name} est protégé par un mot de passe." : $"{name} ne peut pas être ouvert. Le fichier est peut-être abîmé.");
        }
    }

    BitmapSource Image(int i)
    {
        if (cache is { } c && c.Page == i) return c.Bmp;
        using var s = System.IO.File.OpenRead(Path);
        var f = BitmapDecoder.Create(s, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[i];
        int rot = 0;
        try { if (f.Metadata is BitmapMetadata m && m.GetQuery("/app1/ifd/{ushort=274}") is ushort o) rot = o switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 }; } catch { }
        f.Freeze();
        var b = Img.Rotate(f, rot);
        cache = (i, b);
        return b;
    }

    /// <summary>Taille réelle de la page, en pouces.</summary>
    public Size Inches(int i)
    {
        if (pdf != null) { using var p = pdf.GetPage((uint)i); return new(p.Size.Width / 96, p.Size.Height / 96); }
        var b = Image(i);
        double d = b.DpiX < 30 ? 96 : b.DpiX;
        return new(b.PixelWidth / d, b.PixelHeight / d);
    }

    public BitmapSource Render(int i, int width)
    {
        if (pdf == null) return Image(i);
        using var p = pdf.GetPage((uint)i);
        using var ras = new InMemoryRandomAccessStream();
        p.RenderToStreamAsync(ras, new PdfPageRenderOptions { DestinationWidth = (uint)Math.Clamp(width, 16, 9000) }).AsTask().GetAwaiter().GetResult();
        ras.Seek(0);
        using var s = ras.AsStreamForRead();
        var f = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        f.Freeze();
        return f;
    }
}

public static class Composer
{
    public static List<int[]> Faces(PrintFile f, PrintOptions o)
    {
        var p = o.Pages(f.Count);
        if (o.Booklet)
        {
            // Livret : pages extérieures ensemble, complétées par des blanches (-1) jusqu'à un multiple de 4.
            while (p.Count % 4 != 0) p.Add(-1);
            var l = new List<int[]>();
            for (int a = 0, z = p.Count - 1; a < z; a += 2, z -= 2) { l.Add([p[z], p[a]]); l.Add([p[a + 1], p[z - 1]]); }
            return l;
        }
        if (o.Reverse) p.Reverse();
        return p.Chunk(o.Nup).ToList();
    }

    /// <summary>Dessine une face. Sert à la fois à l'aperçu et à l'impression : ce qu'on voit est ce qui sort.</summary>
    public static BitmapSource Face(PrintFile f, PrintOptions o, int[] pages, double pxPerCmm)
    {
        var (sw, sh) = PrintOptions.Sizes[o.Size];
        int W = (int)Math.Round(sw * pxPerCmm), H = (int)Math.Round(sh * pxPerCmm);
        var first = f.Inches(pages.FirstOrDefault(x => x >= 0));
        bool pageLand = first.Width > first.Height;
        bool land = o.Booklet || o.Orient == "Paysage" || o.Orient == "Auto" && (o.Nup is 2 or 6 ? !pageLand : pageLand);
        double cw = land ? H : W, ch = land ? W : H, m = o.Borderless ? 0 : o.Caps.Margin * pxPerCmm;
        var (cols, rows) = o.Nup switch { 2 => land ? (2, 1) : (1, 2), 4 => (2, 2), 6 => land ? (3, 2) : (2, 3), _ => (1, 1) };
        double gap = o.Nup > 1 ? 400 * pxPerCmm : 0, inch = 2540 * pxPerCmm;
        return Draw(W, H, land, o.Mono, dc =>
        {
            for (int i = 0; i < pages.Length; i++)
            {
                if (pages[i] < 0) continue;
                var sz = f.Inches(pages[i]);
                double w = (cw - 2 * m - gap * (cols - 1)) / cols, h = (ch - 2 * m - gap * (rows - 1)) / rows;
                var cell = new Rect(m + i % cols * (w + gap), m + i / cols * (h + gap), w, h);
                if (o.Nup == 1 && o.Scale != "Ajuster") cell = new(0, 0, cw, ch);
                double k = o.Nup == 1 && o.Scale == "Taille réelle" ? inch
                    : o.Nup == 1 && o.Scale == "Remplir" ? Math.Max(cell.Width / sz.Width, cell.Height / sz.Height)
                    : Math.Min(cell.Width / sz.Width, cell.Height / sz.Height);
                var r = new Rect(cell.X + (cell.Width - sz.Width * k) / 2, cell.Y + (cell.Height - sz.Height * k) / 2, sz.Width * k, sz.Height * k);
                dc.PushClip(new RectangleGeometry(cell));
                dc.DrawImage(f.Render(pages[i], (int)Math.Ceiling(r.Width)), r);
                dc.Pop();
            }
        });
    }

    /// <summary>Feuille de copie : l'original garde sa place et sa taille, multipliée par le zoom.</summary>
    public static BitmapSource Copy(List<(BitmapSource Bmp, int Dpi)> img, PrintOptions o, double zoom, double pxPerCmm)
    {
        var (sw, sh) = PrintOptions.Sizes[o.Size];
        int W = (int)Math.Round(sw * pxPerCmm), H = (int)Math.Round(sh * pxPerCmm);
        double inch = 2540 * pxPerCmm;
        return Draw(W, H, false, o.Mono, dc =>
        {
            for (int i = 0; i < img.Count; i++)
            {
                double w = img[i].Bmp.PixelWidth / (double)img[i].Dpi * inch * zoom, h = img[i].Bmp.PixelHeight / (double)img[i].Dpi * inch * zoom;
                var at = img.Count == 1 ? new Point(0, 0) : new Point((W - w) / 2, H * (i == 0 ? .27 : .73) - h / 2);
                dc.DrawImage(img[i].Bmp, new Rect(at, new Size(w, h)));
            }
        });
    }

    static BitmapSource Draw(int W, int H, bool land, bool mono, Action<DrawingContext> paint)
    {
        var v = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.HighQuality);
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, W, H));
            // Paysage : le contenu est tourné, la feuille avance toujours dans le même sens.
            if (land) dc.PushTransform(new MatrixTransform(0, 1, -1, 0, W, 0));
            paint(dc);
            if (land) dc.Pop();
        }
        var t = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        t.Render(v);
        t.Freeze();
        return mono ? Img.Convert(t, PixelFormats.Gray8) : t;
    }
}

/// <summary>Encode au format PWG Raster (PWG 5102.4), celui d'IPP Everywhere.</summary>
public static class PwgRaster
{
    public static void Start(Stream s) => s.Write("RaS2"u8);

    public static void Page(Stream s, BitmapSource b, PrintOptions o, int dpi, int index, int total)
    {
        var (sw, sh) = PrintOptions.Sizes[o.Size];
        int w = b.PixelWidth, h = b.PixelHeight, bpp = o.Mono && o.Caps.Gray ? 1 : 3, bpl = w * bpp;
        bool duplex = o.Sides != "Non", tumble = o.Sides == "Bord court";
        // Chaque modèle annonce dans quel sens il attend le verso (PWG 5102.4, « sheet back »).
        bool back = duplex && index % 2 == 1;
        var (mirrorX, mirrorY) = !back ? (false, false) : o.Caps.SheetBack switch
        {
            "rotated" => (!tumble, !tumble),
            "manual-tumble" => (tumble, tumble),
            "flipped" => (tumble, !tumble),
            _ => (false, false)
        };
        var hd = new byte[1796];
        void I(int at, int v) => BinaryPrimitives.WriteInt32BigEndian(hd.AsSpan(at), v);
        void S(int at, string v) => Encoding.ASCII.GetBytes(v).CopyTo(hd, at);
        S(0, "PwgRaster"); S(128, PrintOptions.Medias[o.Media]); S(192, o.IppOptimize);
        I(272, duplex ? 1 : 0); I(276, dpi); I(280, dpi); I(340, 1);
        I(352, (int)Math.Round(sw * 72 / 2540.0)); I(356, (int)Math.Round(sh * 72 / 2540.0));
        I(368, tumble ? 1 : 0); I(372, w); I(376, h);
        I(384, 8); I(388, 8 * bpp); I(392, bpl); I(400, bpp == 1 ? 18 : 19); I(420, bpp);
        I(452, total); I(456, mirrorX ? -1 : 1); I(460, mirrorY ? -1 : 1);
        I(472, w); I(476, h); I(480, 0xFFFFFF); I(484, o.IppQuality);
        s.Write(hd);

        var fmt = bpp == 1 ? PixelFormats.Gray8 : PixelFormats.Rgb24;
        b = Img.Convert(b, fmt);
        byte[] prev = new byte[bpl], cur = new byte[bpl], outb = new byte[2 * bpl + 16];
        int rep = 0;
        void Flush()
        {
            if (rep == 0) return;
            s.WriteByte((byte)(rep - 1));
            s.Write(outb, 0, Pack(prev, outb, w, bpp));
        }
        for (int y = 0; y < h; y++)
        {
            b.CopyPixels(new Int32Rect(0, mirrorY ? h - 1 - y : y, w, 1), cur, bpl, 0);
            if (mirrorX)
            {
                Array.Reverse(cur);
                if (bpp == 3) for (int i = 0; i < bpl; i += 3) (cur[i], cur[i + 2]) = (cur[i + 2], cur[i]);
            }
            if (rep is > 0 and < 256 && cur.AsSpan().SequenceEqual(prev)) { rep++; continue; }
            Flush();
            (prev, cur) = (cur, prev);
            rep = 1;
        }
        Flush();
    }

    static int Pack(byte[] l, byte[] o, int w, int bpp)
    {
        int x = 0, n = 0;
        bool Same(int a, int b) { for (int k = 0; k < bpp; k++) if (l[a * bpp + k] != l[b * bpp + k]) return false; return true; }
        while (x < w)
        {
            int run = 1;
            while (x + run < w && run < 128 && Same(x, x + run)) run++;
            if (run > 1 || x == w - 1)
            {
                o[n++] = (byte)(run - 1);
                Array.Copy(l, x * bpp, o, n, bpp); n += bpp; x += run;
                continue;
            }
            int lit = 1;
            while (x + lit < w && lit < 128 && !(x + lit + 1 < w && Same(x + lit, x + lit + 1))) lit++;
            if (lit == 1) { o[n++] = 0; Array.Copy(l, x * bpp, o, n, bpp); n += bpp; x++; continue; }
            o[n++] = (byte)(257 - lit);
            Array.Copy(l, x * bpp, o, n, lit * bpp); n += lit * bpp; x += lit;
        }
        return n;
    }
}
