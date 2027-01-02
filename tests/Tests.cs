// Tests sans papier ni encre.  dotnet run --project tests [adresse de l'imprimante]
using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PipouScan;

// Mode « faux dossier » : fait seulement tourner les fausses imprimantes, pour essayer l'application.
if (args.Length > 1 && args[0] == "faux")
{
    FakePrinter.Trio(File.ReadAllBytes(args[2]), args[1]).ForEach(f => f.Start());
    Console.WriteLine("Fausses imprimantes prêtes."); await Task.Delay(TimeSpan.FromMinutes(4)); return 0;
}

int fails = 0;
void Check(string what, bool ok) { Console.WriteLine($"{(ok ? "OK    " : "ECHEC ")} {what}"); if (!ok) fails++; }
var dir = Directory.CreateTempSubdirectory("pipou-tests").FullName;
Environment.SetEnvironmentVariable("PIPOUSCAN_DIR", dir); // jamais les vrais réglages

// Image d'essai : fond blanc, bruit, aplats et un repère rouge en haut à gauche.
BitmapSource Sample(int w, int h, bool noise = true)
{
    var px = new byte[w * h * 3]; Array.Fill(px, (byte)255);
    var r = new Random(1);
    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
    {
        int i = (y * w + x) * 3;
        if (x < w / 5 && y < h / 5) { px[i] = 0; px[i + 1] = 0; px[i + 2] = 255; }
        else if (noise && y > h / 2 && x > w / 2) { px[i] = (byte)r.Next(256); px[i + 1] = (byte)r.Next(256); px[i + 2] = (byte)r.Next(256); }
        else if (noise && y % 7 == 3) px[i] = (byte)(x % 3 == 0 ? 0 : 200);
    }
    var b = BitmapSource.Create(w, h, 300, 300, PixelFormats.Bgr24, null, px, w * 3); b.Freeze(); return b;
}
byte[] Bytes(BitmapSource b, PixelFormat f) { b = Img.Convert(b, f); int st = b.PixelWidth * f.BitsPerPixel / 8; var p = new byte[st * b.PixelHeight]; b.CopyPixels(p, st, 0); return p; }

// Décodeur PWG Raster indépendant de l'encodeur.
List<(int W, int H, int Bpp, int Cross, byte[] Px)> Decode(byte[] d)
{
    var l = new List<(int, int, int, int, byte[])>();
    int i = 4;
    while (i < d.Length)
    {
        int V(int at) => BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(i + at));
        int w = V(372), h = V(376), bpp = V(388) / 8, bpl = V(392), cross = V(456);
        if (bpl != w * bpp) throw new Exception("octets par ligne");
        i += 1796;
        var px = new byte[bpl * h]; int y = 0;
        while (y < h)
        {
            int rep = d[i++] + 1, x = 0;
            while (x < bpl)
            {
                int c = d[i++];
                if (c < 128) { for (int k = 0; k <= c; k++) { Array.Copy(d, i, px, y * bpl + x, bpp); x += bpp; } i += bpp; }
                else { int n = (257 - c) * bpp; Array.Copy(d, i, px, y * bpl + x, n); x += n; i += n; }
            }
            if (x != bpl) throw new Exception("ligne trop longue");
            for (int k = 1; k < rep; k++) Array.Copy(px, y * bpl, px, (y + k) * bpl, bpl);
            y += rep;
        }
        l.Add((w, h, bpp, cross, px));
    }
    return l;
}

foreach (bool mono in new[] { false, true })
{
    var img = Sample(301, 401);
    var o = new PrintOptions { Mono = mono, Sides = "Bord long" };
    var ms = new MemoryStream();
    PwgRaster.Start(ms); PwgRaster.Page(ms, img, o, 300, 0, 2); PwgRaster.Page(ms, img, o, 300, 1, 2);
    var p = Decode(ms.ToArray());
    var want = Bytes(img, mono ? PixelFormats.Gray8 : PixelFormats.Rgb24);
    Check($"Raster {(mono ? "gris" : "couleur")} : recto identique", p.Count == 2 && p[0].Px.SequenceEqual(want));
    int bpp = mono ? 1 : 3;
    var back = new byte[want.Length];
    for (int k = 0; k < want.Length; k += bpp) Array.Copy(want, want.Length - bpp - k, back, k, bpp);
    Check($"Raster {(mono ? "gris" : "couleur")} : verso tourné de 180°", p[1].Cross == -1 && p[1].Px.SequenceEqual(back));
}

// PDF : écrit puis relu par le moteur PDF de Windows.
{
    var a = Img.Encode(Sample(2480, 3508, false), "JPEG", 90); var g = Img.Encode(Img.Convert(Sample(1200, 800, false), PixelFormats.Gray8), "JPEG", 90);
    var path = Path.Combine(dir, "essai.pdf");
    using (var s = File.Create(path)) PdfWriter.Write(s, [new(a, 300), new(g, 200)]);
    var f = await PrintFile.Open(path);
    var z = f.Inches(0); var z2 = f.Inches(1);
    Check($"PDF : 2 pages, A4 puis 6 × 4 pouces ({z.Width:0.00}×{z.Height:0.00}, {z2.Width:0.00}×{z2.Height:0.00})", f.Count == 2 && Math.Abs(z.Width - 8.27) < .02 && Math.Abs(z2.Width - 6) < .02);
    await Img.Sta(() =>
    {
        byte[] At(BitmapSource b, double x, double y) { var q = new byte[3]; Img.Convert(b, PixelFormats.Rgb24).CopyPixels(new Int32Rect((int)(x * b.PixelWidth), (int)(y * b.PixelHeight), 1, 1), q, 3, 0); return q; }
        bool Red(byte[] c) => c[0] > 200 && c[1] < 60; bool White(byte[] c) => c.All(v => v > 240);
        var o = new PrintOptions();
        var face = Composer.Face(f, o, [0], 300 / 2540.0);
        Check($"Feuille A4 à 300 ppp : {face.PixelWidth}×{face.PixelHeight}", face.PixelWidth == 2480 && face.PixelHeight == 3508);
        Check("Marge blanche puis repère rouge en haut à gauche", White(At(face, .005, .005)) && Red(At(face, .1, .1)) && White(At(face, .9, .9)));
        var fill = Composer.Face(f, new() { Scale = "Remplir", Borderless = true }, [0], .1);
        Check("Sans bordure : l'image touche le bord", Red(At(fill, .002, .002)));
        var two = Composer.Face(f, new() { Nup = 2 }, [0, 0], .1);
        Check("2 pages par feuille : feuille tournée, repères en haut à droite et à droite au milieu", Red(At(two, .93, .06)) && Red(At(two, .93, .56)) && White(At(two, .1, .1)));
        var land = Composer.Face(f, new() { Orient = "Auto" }, [1], .1);
        Check("Page paysage : tournée automatiquement", !White(At(land, .93, .05)) && White(At(land, .1, .05)));
        var copy = Composer.Copy([(Sample(2480, 3508, false), 300)], o, .5, .1);
        Check("Copie à 50 % : calée en haut à gauche", Red(At(copy, .02, .02)) && Red(At(copy, .09, .09)) && White(At(copy, .11, .11)));
        return 0;
    });
}

// Recadrage : le même coin doit rester visible quelle que soit la rotation.
await Img.Sta(() =>
{
    var path = Path.Combine(dir, "p.jpg"); File.WriteAllBytes(path, Img.Encode(Sample(600, 800, false), "JPEG", 95));
    foreach (var (rot, x, y) in new[] { (0, 0.0, 0.0), (90, .8, 0.0), (180, .8, .8), (270, 0.0, .8) })
    {
        var p = new ScanPage { File = path, Dpi = 300, W = 600, H = 800, Rot = rot };
        p.ApplyCrop(x + .02, y + .02, .16, .16);
        var c = Bytes(Img.Render(p), PixelFormats.Rgb24);
        Check($"Recadrage après rotation de {rot}°", c.Where((_, i) => i % 3 == 0).All(v => v > 200) && c.Where((_, i) => i % 3 == 1).All(v => v < 60));
    }
    Check("Page avec contenu non blanche", !Img.IsBlank(path));
    var w = new byte[600 * 800]; var rnd = new Random(2); for (int i = 0; i < w.Length; i++) w[i] = (byte)(240 + rnd.Next(12));
    var wb = Path.Combine(dir, "b.jpg"); File.WriteAllBytes(wb, Img.Encode(BitmapSource.Create(600, 800, 96, 96, PixelFormats.Gray8, null, w, 600), "JPEG", 90));
    Check("Page blanche détectée", Img.IsBlank(wb));
    return 0;
});

// Livret de 5 pages : complété à 8, avec blanches.
{
    var five = Path.Combine(dir, "cinq.pdf");
    var j = Img.Encode(Sample(600, 800, false), "JPEG", 80);
    using (var s = File.Create(five)) PdfWriter.Write(s, Enumerable.Range(0, 5).Select(_ => new PdfPageData(j, 100)));
    var o = new PrintOptions { Booklet = true }; o.Check();
    var f = await PrintFile.Open(five);
    var l = Composer.Faces(f, o);
    Check("Livret : ordre des pages", string.Join(" ", l.Select(x => $"{x[0] + 1},{x[1] + 1}")) == "0,1 2,0 0,3 4,5" && o.Sides == "Bord court");
    Check("Livret : face avec une page blanche", await Img.Sta(() => Composer.Face(f, o, l[0], .05).PixelWidth) == 1050);
    File.Delete(five); Check("PDF ouvert : le fichier reste libre", !File.Exists(five));
}

// Correction : une page de texte penchée est mesurée, redressée et relue.
{
    BitmapSource Page(double tilt)
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 246, 246)), null, new Rect(0, 0, 1240, 1754));
            dc.PushTransform(new RotateTransform(tilt, 620, 877));
            for (int i = 0; i < 24; i++) dc.DrawText(new FormattedText(i == 5 ? "Attestation d'assurance habitation" : i == 9 ? "Échéance : 84,90 € à régler" : "Voix ambiguë d'un cœur qui préfère les jattes", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Georgia"), 32, new SolidColorBrush(Color.FromRgb(70, 70, 70)), 1), new Point(150, 180 + i * 56));
        }
        var t = new RenderTargetBitmap(1240, 1754, 96, 96, PixelFormats.Pbgra32); t.Render(v); t.Freeze(); return t;
    }
    foreach (var deg in new[] { 0, 2.0, -3.5 })
    {
        var (file, m, ink) = await Img.Sta(() =>
        {
            var path = Path.Combine(dir, $"t{deg}.jpg"); File.WriteAllBytes(path, Img.Encode(Page(deg), "JPEG", 92));
            var me = Img.Measure(path);
            var pg = new ScanPage { File = path, Dpi = 150, W = 1240, H = 1754, Tilt = me.Tilt, Levels = me.Levels, Skew = true, Clean = true };
            var b = Img.Render(pg);
            var again = Path.Combine(dir, "r.jpg"); File.WriteAllBytes(again, Img.Encode(b, "JPEG", 95));
            var px = Bytes(b, PixelFormats.Gray8);
            return (again, me, (px.Min(), px[1240 * 40 + 600], Img.Measure(again).Tilt));
        });
        Check($"Inclinaison de {deg}° mesurée ({m.Tilt}°), reste {ink.Item3}°", Math.Abs(m.Tilt - deg) < .2 && Math.Abs(ink.Item3) < .2);
        Check($"  noirs francs ({ink.Item1}) et fond blanc ({ink.Item2})", ink.Item1 < 25 && ink.Item2 == 255);
        // Le PC de GitHub n'a pas forcément la lecture du français.
        if (!Windows.Media.Ocr.OcrEngine.IsLanguageSupported(new Windows.Globalization.Language("fr-FR"))) { Console.WriteLine("PASSE  Lecture du texte et fusion : français absent de Windows"); continue; }
        var pdf = Path.Combine(dir, "texte.pdf");
        var o = await Img.Sta(() => { var b = Img.Load(file); var p = Ocr.Read(b)!; using var s = File.Create(pdf); PdfWriter.Write(s, [new(File.ReadAllBytes(file), 150, p)]); return p; });
        Check("  texte lu : assurance et 84,90", TextIndex.Match("x", o.Text, "assurance 84,90") != null && TextIndex.Match("x", o.Text, "echeance") != null && TextIndex.Match("x", o.Text, "girafe") == null);
        var raw = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(pdf));
        Check("  calque de texte invisible dans le PDF", raw.Contains("3 Tr") && raw.Contains("assurance ) Tj") && (await PrintFile.Open(pdf)).Count == 1);
        // PIPOU_GARDER : dossier où copier le PDF, pour le contrôler avec un autre logiciel.
        if (Environment.GetEnvironmentVariable("PIPOU_GARDER") is { Length: > 0 } keep) File.Copy(pdf, Path.Combine(keep, $"texte{deg}.pdf"), true);
        var fus = Path.Combine(dir, "fusion.pdf");
        await using (var s = File.Create(fus)) await PdfMerge.Run([pdf, file, pdf], s);
        var ff = await PrintFile.Open(fus);
        Check("  fusion PDF + image + PDF", ff.Count == 3 && Math.Abs(ff.Inches(1).Width - ff.Inches(0).Width) < 5);
    }
}

// Verso : chaque modèle l'attend dans un sens différent.
{
    var img = Sample(240, 320); var src = Bytes(img, PixelFormats.Rgb24); int W = 240, H = 320;
    byte[] Turn(bool mx, bool my) { var d = new byte[src.Length]; for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) Array.Copy(src, ((my ? H - 1 - y : y) * W + (mx ? W - 1 - x : x)) * 3, d, (y * W + x) * 3, 3); return d; }
    foreach (var (back, side, mx, my) in new[] { ("normal", "Bord long", false, false), ("rotated", "Bord long", true, true), ("rotated", "Bord court", false, false), ("flipped", "Bord long", false, true), ("flipped", "Bord court", true, false), ("manual-tumble", "Bord long", false, false), ("manual-tumble", "Bord court", true, true) })
    {
        var o = new PrintOptions { Sides = side }; o.Fit(new Caps { SheetBack = back });
        var ms = new MemoryStream(); PwgRaster.Start(ms); PwgRaster.Page(ms, img, o, 300, 0, 2); PwgRaster.Page(ms, img, o, 300, 1, 2);
        var d = Decode(ms.ToArray());
        Check($"Verso « {back} », {side.ToLower()}", d[0].Px.SequenceEqual(src) && d[1].Px.SequenceEqual(Turn(mx, my)));
    }
}

// Plusieurs imprimantes, avec trois fausses imprimantes sur ce PC.
{
    var trio = FakePrinter.Trio(Img.Encode(Sample(600, 800), "JPEG", 85));
    trio.ForEach(f => f.Start());
    var laser = (await Discovery.Probe("127.0.0.2"))!; var multi = (await Discovery.Probe("127.0.0.3"))!; var air = (await Discovery.Probe("127.0.0.4"))!;
    Check("Laser : noir et blanc, recto verso, sans scanner", laser.Caps is { V: 1, Print: true, Color: false, Duplex: true, Borderless: false, Scan: false, CopiesMax: 1, SheetBack: "flipped", ScaleNone: false } && laser.Caps.PrintDpi.SequenceEqual([600]) && laser.Caps.Margin == 423);
    Check("Laser : formats et papiers", laser.Caps.Sizes.SequenceEqual(["A4", "Letter", "Enveloppe DL"]) && laser.Caps.Medias.SequenceEqual(["Papier ordinaire", "Enveloppe", "Étiquettes"]));
    Check("Multi : couleur, A3, sans bordure, chargeur recto verso", multi.Caps is { V: 1, Color: true, Duplex: false, Borderless: true, Scan: true, FeederDuplex: true, EsclPort: 8080, FeederMax: 50, FormatExt: false, EsclVersion: "2.63" } && multi.Caps.Sizes.Contains("A3") && multi.Caps.Medias.Contains("Papier photo brillant"));
    Check("Multi : résolutions adaptées", multi.Caps.FitPrint(300) == 360 && multi.Caps.FitPrint(600) == 720 && multi.Caps.FitScan(300, false) == 400 && multi.Caps.FitScan(1200, true) == 400);
    Check("Modèle sans PWG Raster : reconnu comme non utilisable", !air.Caps.Print && !air.Caps.Scan);
    Check("Adresse vide : aucune imprimante", await Discovery.Probe("127.0.0.9") == null);

    void Refused(string what, PrintOptions o, Caps c) { try { o.Check(); o.Fit(c); Check(what, false); } catch (UserError) { Check(what, true); } }
    Refused("Livret refusé sans recto verso", new() { Booklet = true }, multi.Caps);
    Refused("Sans bordure refusé sur la laser", new() { Borderless = true }, laser.Caps);
    Refused("A3 refusé sur la laser", new() { Size = "A3" }, laser.Caps);
    Refused("Impression refusée sans PWG Raster", new(), air.Caps);

    // Un travail recto verso complet vers la laser.
    var lo = new PrintOptions { Sides = "Bord long" }; lo.Check(); lo.Fit(laser.Caps);
    var ms = new MemoryStream(); PwgRaster.Start(ms);
    var pic = Img.Convert(Sample(480, 640), PixelFormats.Gray8);
    for (int k = 0; k < 2; k++) PwgRaster.Page(ms, pic, lo, 600, k, 2);
    ms.Position = 0; await new IppClient("127.0.0.2").Print(lo, ms);
    var job = trio[0].Jobs.Single(); var txt = System.Text.Encoding.Latin1.GetString(job); int at = txt.IndexOf("RaS2", StringComparison.Ordinal);
    Check("Laser : seuls les réglages compris sont envoyés", !txt[..at].Contains("print-content-optimize") && !txt[..at].Contains("print-scaling") && txt[..at].Contains("monochrome") && txt[..at].Contains("two-sided-long-edge"));
    Check("Laser : 2 faces en gris", Decode(job[at..]) is { Count: 2 } dl && dl.All(x => x.Bpp == 1));

    // Retrouver la bonne imprimante quand les adresses changent.
    var keep = Discovery.Candidates;
    Discovery.Candidates = () => Task.FromResult(new List<string> { "127.0.0.2", "127.0.0.3", "127.0.0.4", "127.0.0.3" });
    Check("Recherche : les deux utilisables, sans doublon", (await Discovery.Search()).Select(x => x.Host).SequenceEqual(["127.0.0.2", "127.0.0.3"]));
    Check("Adresse prise par une autre : la bonne est retrouvée", (await Discovery.Find(new Printer { Host = "127.0.0.2", Uuid = multi.Uuid }))?.Host == "127.0.0.3");
    Check("Imprimante absente : aucune autre à sa place", await Discovery.Find(new Printer { Host = "127.0.0.9", Uuid = "inconnue" }) == null);
    Check("Imprimante jamais vue, deux possibles : pas de choix au hasard", await Discovery.Find(new Printer { Host = "127.0.0.9" }) == null);
    Discovery.Candidates = keep;

    // Scanner sur un autre port, chargeur recto verso.
    int n = 0; await new EsclClient("127.0.0.3", multi.Caps).Scan(new(true, "Couleur", 200, "Texte", 2480, 3508, true), _ => { n++; return Task.CompletedTask; }, default);
    var ask = trio[1].Scans.Single();
    Check($"Chargeur recto verso en un passage ({n} faces)", n == 4 && ask.Contains("<scan:Duplex>true") && ask.Contains("<pwg:Version>2.63") && ask.Contains("<pwg:Height>3507") && !ask.Contains("DocumentFormatExt") && !ask.Contains("Intent"));

    // Un scanner momentanément muet n'est pas oublié.
    var p = new Printer(); p.Learn(multi);
    p.Learn(new Printer { Uuid = multi.Uuid, Caps = new Caps { V = 0, Scan = false } });
    Check("Scanner muet un instant : conservé", p.Caps.Scan && p.Caps.FeederDuplex);
}

// Réglages d'avant : l'adresse unique devient la première imprimante.
{
    File.WriteAllText(Path.Combine(dir, "reglages.json"), """{ "Host": "192.168.1.20", "Folder": "C:\\Scans", "Theme": "Sombre", "Template": "{nom}" }""");
    var c = Config.Load();
    Check("Anciens réglages repris", c.Printers.Count == 1 && c.Printer!.Host == "192.168.1.20" && c.Theme == "Sombre" && c.Folder == "C:\\Scans");
    c.Printers.Add(new() { Host = "10.0.0.2", Name = "Salon" }); c.PrinterId = c.Printers[1].Id; c.Save();
    var d = Config.Load();
    Check("Icône : fond noir par défaut, choix inconnu sans danger", c.Icon == "Noir" && d.Icon == "Noir" && Installer.IconFile("../x") == Installer.IconFile("Noir") && Installer.IconFile("Blanc") != Installer.IconFile("Sans fond"));
    Check("Liste enregistrée et relue", d.Printers.Count == 2 && d.Printer!.Name == "Salon" && d.Printer.Caps.Sizes.Contains("A4") && !File.ReadAllText(Path.Combine(dir, "reglages.json")).Contains("OldHost"));
}

// Nouvelles versions, avec un faux GitHub.
{
    var exe = new byte[300_000]; new Random(3).NextBytes(exe);
    string hash = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(exe)).ToLowerInvariant(), good = "https://github.com/Shyria21/PipouScan/releases/download/v2.4.0/PipouScan.exe";
    var box = Path.Combine(dir, "maj");
    Updater Up(string tag, string url, string? digest, byte[] sent, int code = 200) => new(new(2, 3, 0), box, null, new FakeWeb(u => u.EndsWith("/latest")
        ? (code, System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { tag_name = tag, body = "Texte\r\n- Une chose\r\n- Une autre", assets = new[] { new { name = "PipouScan.exe", size = exe.Length, browser_download_url = url, digest } } })))
        : (200, sent)));
    async Task<bool> Fails<T>(Func<Task> f) where T : Exception { try { await f(); return false; } catch (T) { return true; } }
    var up = Up("v2.4.0", good, hash, exe);
    Check("Nouvelle version trouvée, avec ses nouveautés", await up.Check() && up.Available!.Version == new Version(2, 4, 0) && up.Available.Notes.SequenceEqual(["Une chose", "Une autre"]));
    int seen = 0; var got = await up.Download(new Now(p => seen = p), default);
    Check("Mise à jour téléchargée et vérifiée", File.ReadAllBytes(got).SequenceEqual(exe) && seen == 100);
    Check("Même version ou plus ancienne : rien à annoncer", !await Up("v2.3.0", good, hash, exe).Check() && !await Up("v2.2.9", good, hash, exe).Check() && !await Up("", "", null, [], 404).Check());
    Check("Version 2.10 plus récente que 2.3", await Up("v2.10.0", good, hash, exe).Check());
    Check("Sans empreinte ou venue d'ailleurs : refusée", await Fails<InvalidDataException>(() => Up("v2.4.0", good, null, exe).Check()) && await Fails<InvalidDataException>(() => Up("v2.4.0", "https://exemple.test/PipouScan.exe", hash, exe).Check()));
    File.Delete(got);
    foreach (var (n, sent) in new[] { ("modifié", exe.Select((b, i) => i == 5 ? (byte)~b : b).ToArray()), ("incomplet", exe[..1000]), ("trop gros", [.. exe, 1]) })
    { var bad = Up("v2.4.0", good, hash, sent); await bad.Check(); Check($"Fichier {n} : refusé et effacé", await Fails<InvalidDataException>(() => bad.Download(null, default)) && !File.Exists(got)); }
    Check("GitHub en panne : signalé", await Fails<System.Net.Http.HttpRequestException>(() => Up("v2.4.0", good, hash, exe, 503).Check()));
}

Check("Intervalle « 1-3, 5 »", new PrintOptions { Range = "1-3, 5" }.Pages(6).SequenceEqual([0, 1, 2, 4]));
try { new PrintOptions { Range = "1-x" }.Pages(3); Check("Intervalle faux refusé", false); } catch (UserError) { Check("Intervalle faux refusé", true); }
Check("Adresse piégée refusée", !Discovery.ValidHost("a/b") && !Discovery.ValidHost("x:80@y") && Discovery.ValidHost("192.168.1.20"));

if (args.Length > 0)
{
    var ipp = new IppClient(args[0]);
    var real = await Discovery.Probe(args[0]) ?? throw new Exception("pas de réponse");
    Console.WriteLine($"Réseau : {string.Join(", ", (await Discovery.Search()).Select(x => $"{x.Model} ({x.Host})"))}");
    var def = System.Text.Json.JsonSerializer.Serialize(new Caps { V = 1 }); var got = System.Text.Json.JsonSerializer.Serialize(real.Caps);
    if (def != got) Console.WriteLine($"Capacités lues : {got}");
    async Task Val(string n, PrintOptions o) { o.Fit(real.Caps); int s = await ipp.Validate(o); Check($"Accepté par l'imprimante : {n} (code {s:X4})", s == 0); }
    await Val("A4 couleur", new());
    await Val("A4 gris recto verso x3", new() { Mono = true, Sides = "Bord long", Copies = 3 });
    await Val("photo 10×15 sans bordure", new() { Size = "10 × 15 cm", Media = "Papier photo HP", Borderless = true, Quality = "Supérieure", Optimize = "Photo" });
    foreach (var s in real.Caps.Sizes) await Val("format " + s, new() { Size = s });
    foreach (var m in real.Caps.Medias) await Val("papier " + m, new() { Media = m });
    Console.WriteLine($"File d'attente : {(await ipp.Jobs()).Count} travail");
}
Directory.Delete(dir, true);
Console.WriteLine(fails == 0 ? "Tout est bon." : $"{fails} échec(s).");
return fails;
