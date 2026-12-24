using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf.IO;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace PipouScan;

/// <summary>Un mot lu et sa position sur la page (0 à 1).</summary>
public record OcrWordBox(string Text, Rect Box);
public record OcrPage(List<List<OcrWordBox>> Lines)
{
    public string Text => string.Join('\n', Lines.Select(l => string.Join(' ', l.Select(w => w.Text))));
}

/// <summary>Lecture du texte par le moteur intégré à Windows : rien ne quitte le PC.</summary>
public static class Ocr
{
    static OcrEngine? Engine()
    {
        try
        {
            var fr = new Language("fr-FR");
            return (OcrEngine.IsLanguageSupported(fr) ? OcrEngine.TryCreateFromLanguage(fr) : null) ?? OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch { return null; }
    }
    public static bool Available { get; } = Engine() != null;

    /// <summary>À appeler hors du thread de la fenêtre.</summary>
    public static OcrPage? Read(BitmapSource b)
    {
        if (Engine() is not { } e) return null;
        double k = Math.Min(1, Math.Min((double)OcrEngine.MaxImageDimension, 5000) / Math.Max(b.PixelWidth, b.PixelHeight));
        if (k < 1) { b = new TransformedBitmap(b, new ScaleTransform(k, k)); b.Freeze(); }
        b = Img.Convert(b, PixelFormats.Gray8);
        int w = b.PixelWidth, h = b.PixelHeight;
        if (w < 40 || h < 40) return new([]);
        var px = new byte[w * h];
        b.CopyPixels(px, w, 0);
        using var sb = SoftwareBitmap.CreateCopyFromBuffer(px.AsBuffer(), BitmapPixelFormat.Gray8, w, h);
        var r = e.RecognizeAsync(sb).AsTask().GetAwaiter().GetResult();
        return new(r.Lines.Select(l => l.Words.Select(x => new OcrWordBox(x.Text,
            new Rect(x.BoundingRect.X / w, x.BoundingRect.Y / h, x.BoundingRect.Width / w, x.BoundingRect.Height / h))).ToList()).ToList());
    }
}

/// <summary>
/// Mémorise le texte des documents pour les retrouver par leur contenu.
/// Le fichier est chiffré par Windows pour ce compte : copié ailleurs, il est illisible.
/// </summary>
public class TextIndex
{
    readonly string file = Path.Combine(Config.Dir, "textes.dat"), plain = Path.Combine(Config.Dir, "textes.json");
    readonly Dictionary<string, string> map;
    readonly object gate = new();

    public TextIndex()
    {
        try
        {
            // Avant la 2.2, ce fichier n'était pas chiffré.
            if (File.Exists(plain) && !File.Exists(file)) { map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(plain)) ?? []; Write(); }
            else map = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser)) ?? [] : [];
        }
        catch { map ??= []; } // illisible : les documents seront simplement relus
        try { if (File.Exists(file)) File.Delete(plain); } catch { }
    }
    static string Key(string path) { var f = new FileInfo(path); return $"{f.FullName.ToLowerInvariant()}|{f.LastWriteTimeUtc.Ticks}|{f.Length}"; }
    public string? Get(string path) { try { lock (gate) return map.GetValueOrDefault(Key(path)); } catch (IOException) { return null; } }
    public void Set(string path, string text) { lock (gate) map[Key(path)] = text; }

    /// <summary>Un document renommé garde son texte ; ceux qui n'existent plus sont oubliés.</summary>
    public void Save(IEnumerable<string> existing)
    {
        lock (gate)
        {
            var keep = existing.Where(File.Exists).Select(Key).ToHashSet();
            foreach (var k in map.Keys.Where(k => !keep.Contains(k)).ToList()) map.Remove(k);
            Write();
        }
    }
    void Write()
    {
        Directory.CreateDirectory(Config.Dir);
        File.WriteAllBytes(file + ".tmp", ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(map), null, DataProtectionScope.CurrentUser));
        File.Move(file + ".tmp", file, true);
    }

    public static string Fold(string s)
    {
        s = s.Replace("œ", "oe").Replace("Œ", "oe").Replace("æ", "ae").Replace('’', '\'').Normalize(NormalizationForm.FormD);
        var b = new StringBuilder(s.Length);
        foreach (var c in s) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) b.Append(char.IsWhiteSpace(c) ? ' ' : char.ToLowerInvariant(c));
        return b.ToString();
    }

    /// <summary>Extrait autour du premier mot trouvé, ou null si un des mots manque.</summary>
    public static string? Match(string name, string? text, string query)
    {
        var words = Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string n = Fold(name), t = Fold(text ?? "");
        if (!words.All(w => n.Contains(w) || t.Contains(w))) return null;
        var first = words.FirstOrDefault(w => !n.Contains(w));
        if (first == null) return "";
        int i = t.IndexOf(first, StringComparison.Ordinal), a = Math.Max(0, i - 28), z = Math.Min(t.Length, i + first.Length + 32);
        // Le texte replié peut être décalé de quelques lettres : on montre donc le texte replié lui-même.
        return (a > 0 ? "…" : "") + t[a..z].Trim() + (z < t.Length ? "…" : "");
    }
}

public static class PdfMerge
{
    /// <summary>Réunit PDF et images dans un seul PDF, sans modifier les originaux.</summary>
    public static async Task Run(IEnumerable<string> paths, Stream output)
    {
        using var doc = new PdfSharp.Pdf.PdfDocument();
        foreach (var p in paths)
        {
            Stream s;
            if (p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) s = new MemoryStream(await File.ReadAllBytesAsync(p));
            else
            {
                var f = await PrintFile.Open(p);
                s = await Img.Sta(() =>
                {
                    var m = new MemoryStream();
                    PdfWriter.Write(m, Enumerable.Range(0, f.Count).Select(i =>
                    {
                        var b = f.Render(i, 0);
                        int dpi = Math.Max(30, (int)Math.Round(b.PixelWidth / f.Inches(i).Width));
                        return new PdfPageData(Img.Encode(b, "JPEG", 92), dpi);
                    }));
                    m.Position = 0;
                    return m;
                });
            }
            try
            {
                using var src = PdfReader.Open(s, PdfDocumentOpenMode.Import);
                foreach (var pg in src.Pages) doc.AddPage(pg);
            }
            catch (Exception e) { Log.Write(e); throw new UserError($"{Path.GetFileName(p)} ne peut pas être fusionné. Il est peut-être protégé ou abîmé."); }
        }
        doc.Save(output, false);
    }
}
