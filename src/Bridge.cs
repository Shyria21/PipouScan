using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace PipouScan;

/// <summary>Relie l'interface (JavaScript) à l'imprimante et aux fichiers. Tout l'état vit sur le thread de la fenêtre.</summary>
public class Bridge : IDisposable
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly MainWindow win;
    CoreWebView2? web;
    readonly Config cfg;
    readonly TextIndex index = new();
    readonly string temp = Path.Combine(Config.Dir, "Temporaire");
    readonly CancellationTokenSource life = new();
    readonly Dictionary<string, Func<JsonElement, Task<object?>>> cmds;

    List<ScanPage> pages = [];
    Action? undo;                       // dernière suppression de page(s) annulable
    int frontStart; List<ScanPage>? fronts, backs;
    CancellationTokenSource? scanning;
    readonly List<PrintFile> files = [];
    readonly Dictionary<string, string> docs = [];
    byte[]? cardFront;
    object? status;

    public Bridge(MainWindow w)
    {
        win = w; cfg = w.Cfg;
        // Pages en cours : effacées à la fermeture, et ici s'il en restait après un arrêt brutal.
        try { Directory.Delete(temp, true); } catch { }
        Directory.CreateDirectory(temp);
        cmds = new()
        {
            ["init"] = a => { win.ApplyTheme(cfg.Theme); _ = Watch(); if (status != null) Send(status); var note = win.Note; win.Note = ""; return Ok(new { cfg, upd = Update(), note, prs = Prs(), files = Files(), mini = win.Mini, ocr = Ocr.Available, dir = Config.Dir, installed = Installer.IsInstalled, startup = Startup, pages = Pages(), version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3) }); },
            ["scan"] = Scan,
            ["scanBacks"] = ScanBacks,
            ["flipBacks"] = _ => { if (fronts != null && backs != null) { backs.Reverse(); Interleave(); } return Ok(Pages()); },
            ["cancelScan"] = _ => { scanning?.Cancel(); return Ok(null); },
            ["rotate"] = a => { var p = Page(a); p.Rot = (p.Rot + 90) % 360; p.Rev++; return Ok(Pages()); },
            ["crop"] = a => { double N(string k) => Math.Clamp(a.GetProperty(k).GetDouble(), 0, 1); double x = N("x"), y = N("y"); Page(a).ApplyCrop(x, y, Math.Clamp(N("w"), .02, 1 - Math.Min(x, .98)), Math.Clamp(N("h"), .02, 1 - Math.Min(y, .98))); return Ok(Pages()); },
            ["uncrop"] = a => { var p = Page(a); p.Crop = new(0, 0, 1, 1); p.Rev++; return Ok(Pages()); },
            ["move"] = a => { var p = Page(a); int i = pages.IndexOf(p), j = Math.Clamp(i + a.GetProperty("by").GetInt32(), 0, pages.Count - 1); pages.RemoveAt(i); pages.Insert(j, p); return Ok(Pages()); },
            ["deletePage"] = a => { Snapshot(); pages.Remove(Page(a)); return Ok(Pages()); },
            ["clear"] = _ => { Snapshot(); pages = []; fronts = backs = null; return Ok(Pages()); },
            ["undo"] = _ => { undo?.Invoke(); undo = null; return Ok(Pages()); },
            ["fix"] = a => { bool s = Flag(a, "skew"), c = Flag(a, "clean"); foreach (var p in pages) if (p.Skew != s || p.Clean != c) { p.Skew = s; p.Clean = c; p.Rev++; } return Ok(Pages()); },
            ["save"] = Save,
            ["shortcut"] = RunShortcut,
            ["setShortcuts"] = a => { cfg.Shortcuts = a.GetProperty("list").Deserialize<List<Shortcut>>(Json)!.Where(s => !string.IsNullOrWhiteSpace(s.Name)).Take(30).ToList(); cfg.Save(); return Ok(cfg); },
            ["search"] = a => Ok(docs.Select(d => new { id = d.Key, hit = TextIndex.Match(Path.GetFileNameWithoutExtension(d.Value), index.Get(d.Value), Str(a, "q")) }).Where(x => x.hit != null).ToList()),
            ["mergeDocs"] = Merge,
            ["copyDoc"] = a => { System.Windows.Clipboard.SetFileDropList([Doc(a)]); return Ok(null); },
            ["mini"] = a => { if (Flag(a, "on")) win.ShowMini(); else win.ShowFull(); return Ok(null); },
            ["hide"] = _ => { if (cfg.Tray) win.Hide(); else win.ShowFull(); return Ok(null); },
            ["diag"] = _ => Diagnose(),
            ["clearJobs"] = async _ => { var l = await Ipp().Jobs(); int n = 0; foreach (var j in l) try { await Ipp().Cancel(j.Id); n++; } catch (UserError) { } return n; },
            ["pickPrint"] = _ => PickPrint(),
            ["dropFiles"] = _ => Ok(null),
            ["removePrint"] = a => { files.RemoveAll(f => f.Id == Str(a, "id")); return Ok(Files()); },
            ["preview"] = Preview,
            ["print"] = Print,
            ["copy"] = Copy,
            ["jobs"] = async _ => await Ipp().Jobs(),
            ["cancelJob"] = async a => { await Ipp().Cancel(a.GetProperty("id").GetInt32()); return null; },
            ["docs"] = _ => Docs(),
            ["openDoc"] = a => { Shell(Doc(a)); return Ok(null); },
            ["revealDoc"] = a => { var d = Doc(a); if (!Program.Hidden) Process.Start("explorer.exe", $"/select,\"{d}\""); return Ok(null); },
            ["printDocs"] = async a => { foreach (var i in a.GetProperty("ids").EnumerateArray()) files.Add(await PrintFile.Open(docs[i.GetString()!])); return Files(); },
            ["renameDoc"] = Rename,
            ["deleteDocs"] = a => { foreach (var i in a.GetProperty("ids").EnumerateArray()) Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(docs[i.GetString()!], Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin); return Docs(); },
            ["setCfg"] = SetCfg,
            ["pickFolder"] = _ => { var d = new OpenFolderDialog { InitialDirectory = Directory.Exists(cfg.Folder) ? cfg.Folder : "", Title = "Dossier des scans" }; if (d.ShowDialog(win) == true) { cfg.Folder = d.FolderName; cfg.Save(); docs.Clear(); } return Ok(cfg); },
            ["openFolder"] = _ => { Directory.CreateDirectory(cfg.Folder); Shell(cfg.Folder); return Ok(null); },
            ["find"] = _ => FindAgain(),
            ["searchPrinters"] = async _ => { var l = await Discovery.Search(life.Token); return l.Select(f => new { host = f.Host, model = f.Model, known = cfg.Printers.Any(f.Same), scan = f.Caps.Scan, print = f.Caps.Print, color = f.Caps.Color, duplex = f.Caps.Duplex }).ToList(); },
            ["addPrinter"] = AddPrinter,
            ["selectPrinter"] = a => { Use(Prn(a)); return Ok(Prs()); },
            ["renamePrinter"] = a => { var p = Prn(a); p.Name = Unique(Str(a, "name"), p); cfg.Save(); return Ok(Prs()); },
            ["removePrinter"] = RemovePrinter,
            ["checkUpdate"] = async _ => { try { return await win.CheckUpdate(); } catch (Exception e) { Log.Write("Recherche de mise à jour : " + e.Message); throw new UserError("GitHub ne répond pas. Vérifie ta connexion Internet, puis réessaie."); } },
            ["update"] = _ => RunUpdate(),
            ["discord"] = _ => { Shell("https://discord.com/users/199703695351480320"); return Ok(null); },
            ["printerPage"] = _ => { Shell($"http://{Host}/"); return Ok(null); },
        };
    }

    public void Attach(CoreWebView2 c) { web = c; c.WebMessageReceived += OnMessage; }

    public int Unsaved => pages.Count;
    public bool Working => scanning != null || sending > 0;
    public void About() => Send(new { ev = "about" });
    public void ModeChanged() => Send(new { ev = "mini", on = win.Mini });

    static Task<object?> Ok(object? o) => Task.FromResult(o);
    static string Str(JsonElement a, string k) => a.TryGetProperty(k, out var v) ? v.GetString() ?? "" : "";
    static bool Flag(JsonElement a, string k) => a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    static int Num(JsonElement a, string k) => a.TryGetProperty(k, out var v) ? (int)Math.Round(v.GetDouble()) : 0;
    static void Shell(string t) { if (Program.Hidden) { Log.Write("Ouvrir : " + t); return; } Process.Start(new ProcessStartInfo(t) { UseShellExecute = true }); }
    Printer Prt => cfg.Printer ?? throw new UserError("Imprimante introuvable. Vérifie qu'elle est allumée et sur le même Wi-Fi.");
    string Host => Prt.Host;
    IppClient Ipp() => new(Host);
    EsclClient Escl() => new(Host, Prt.Caps);
    void Send(object o)
    {
        if (life.IsCancellationRequested) return;
        // Si l'affichage vient de tomber, le message est perdu sans gravité : l'état est renvoyé au redémarrage.
        try { web?.PostWebMessageAsJson(JsonSerializer.Serialize(o, Json)); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    async void OnMessage(object? _, CoreWebView2WebMessageReceivedEventArgs e)
    {
        int id = 0;
        try
        {
            using var d = JsonDocument.Parse(e.WebMessageAsJson);
            var m = d.RootElement;
            id = m.GetProperty("id").GetInt32();
            var cmd = Str(m, "cmd");
            object? r;
            if (cmd == "dropFiles") r = await AddFiles(e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).ToList());
            else r = await cmds[cmd](m.GetProperty("args").Clone());
            Send(new { id, ok = true, data = r });
        }
        catch (Exception x)
        {
            if (x is not (UserError or OperationCanceledException)) Log.Write(x);
            Send(new
            {
                id, ok = false,
                error = x switch
                {
                    UserError => x.Message,
                    TaskCanceledException { InnerException: TimeoutException } => "L'imprimante ne répond plus.",
                    OperationCanceledException => scanning == null ? "L'imprimante met trop de temps à répondre." : "Scan annulé",
                    HttpRequestException => "L'imprimante ne répond pas. Vérifie qu'elle est allumée.",
                    IOException or UnauthorizedAccessException => "Accès au fichier impossible : " + x.Message,
                    _ => "Une erreur inattendue s'est produite. Le détail est dans le journal."
                }
            });
        }
    }

    // ---- État de l'imprimante ----
    bool watching;
    async Task Watch()
    {
        if (watching) return;
        watching = true;
        while (!life.IsCancellationRequested)
        {
            await Refresh();
            try { await Task.Delay(status is null ? 4000 : 8000, life.Token); } catch { return; }
        }
    }

    int misses;
    readonly HashSet<string> learned = [];   // imprimantes dont les capacités ont été relues depuis le lancement

    /// <summary>Relit les capacités une fois par lancement : un nouveau micrologiciel ou un bac ajouté peut les changer.</summary>
    async Task Learn(Printer p)
    {
        if (learned.Contains(p.Id) && p.Caps.V == Caps.Version) return;
        var f = await Discovery.Probe(p.Host, life.Token) ?? throw new UserError("Pas de réponse.");
        Expect(p, f.Uuid);
        p.Learn(f);
        learned.Add(p.Id);
        cfg.Save();
        Send(new { ev = "printers", prs = Prs() });
    }

    /// <summary>Une autre imprimante a pu recevoir cette adresse : on ne lui envoie rien.</summary>
    static void Expect(Printer p, string uuid)
    {
        if (p.Uuid != "" && uuid != "" && uuid != p.Uuid) throw new UserError("Une autre imprimante répond à cette adresse.");
    }

    async Task Refresh()
    {
        var p = cfg.Printer;
        try
        {
            if (p == null)
            {
                // Premier lancement : on prend la première imprimante du réseau, de préférence avec scanner.
                var l = await Discovery.Search(life.Token);
                if (cfg.Printer != null) return;
                p = l.OrderByDescending(x => x.Caps.Scan && x.Caps.Print).FirstOrDefault() ?? throw new UserError("Aucune imprimante trouvée.");
                cfg.Printers.Add(p); cfg.PrinterId = p.Id; learned.Add(p.Id); cfg.Save();
                Send(new { ev = "printers", prs = Prs() });
            }
            await Learn(p);
            if (p != cfg.Printer) return;
            var a = p.Caps.Print ? await new IppClient(p.Host).Attributes(life.Token) : [];
            if (a.TryGetValue("printer-uuid", out var id)) Expect(p, $"{id[0]}".Trim().ToLowerInvariant().Replace("urn:uuid:", ""));
            string adf = "";
            if (p.Caps.Scan) try { adf = (await new EsclClient(p.Host, p.Caps).Status(life.Token)).Adf; } catch when (p.Caps.Print) { }
            if (p != cfg.Printer) return; // changée pendant la lecture
            string One(string k) => a.TryGetValue(k, out var v) ? $"{v[0]}" : "";
            var why = a.TryGetValue("printer-state-reasons", out var rs) ? rs.Select(x => $"{x}").Where(x => x != "none").ToList() : [];
            bool Has(params string[] s) => why.Any(x => s.Any(x.StartsWith));
            string st = Has("media-jam") ? "bourrage" : Has("media-empty", "media-needed", "input-tray-missing") ? "papier"
                : Has("door-open", "cover-open", "interlock-open") ? "capot" : Has("marker-supply-empty", "marker-supply-missing", "toner-empty") ? "encre"
                : One("printer-state") == "5" ? "stop" : "ok";
            var ink = a.TryGetValue("marker-names", out var names) && a.TryGetValue("marker-levels", out var lv)
                ? names.Select((n, i) => new { name = $"{n}", level = i < lv.Count && lv[i] is int l ? l : -1 }).ToList() : [];
            status = new { ev = "status", st, busy = One("printer-state") == "4", id = p.Id, model = p.Model, host = p.Host, media = One("media-ready"), adf, ink, why };
            misses = 0;
        }
        catch (Exception x) when (x is not OperationCanceledException || !life.IsCancellationRequested)
        {
            if (p != cfg.Printer) return;
            // Une réponse manquée arrive en Wi-Fi : on n'alerte qu'à la deuxième, puis on cherche une nouvelle adresse.
            if (++misses < 2 && status != null) return;
            status = new { ev = "status", st = "off" };
            if (misses % 3 == 0 && p != null) await Relocate(p);
        }
        Send(status!);
    }

    async Task Relocate(Printer p)
    {
        try
        {
            if (await Discovery.Find(p, life.Token) is not { } f || f.Host == p.Host || !cfg.Printers.Contains(p)) return;
            p.Host = f.Host; p.Learn(f); learned.Add(p.Id); cfg.Save();
            Send(new { ev = "printers", prs = Prs() });
        }
        catch (OperationCanceledException) { }
    }

    async Task<object?> FindAgain()
    {
        if (cfg.Printer is { } p)
        {
            var f = await Discovery.Find(p, life.Token) ?? throw new UserError($"{p.Label} ne répond pas. Vérifie qu'elle est allumée et sur le même Wi-Fi.");
            p.Host = f.Host; p.Learn(f); learned.Add(p.Id); cfg.Save();
        }
        await Refresh();
        return cfg.Printer != null ? Prs() : throw new UserError("Aucune imprimante trouvée. Vérifie qu'elle est allumée et sur le même Wi-Fi.");
    }

    // ---- Plusieurs imprimantes ----
    object Prs()
    {
        var c = cfg.Printer?.Caps ?? new();
        return new { cur = cfg.Printer?.Id ?? "", list = cfg.Printers.Select(p => new { id = p.Id, name = p.Label, model = p.Model, host = p.Host, scan = p.Caps.Scan, print = p.Caps.Print }).ToList(), caps = c };
    }
    Printer Prn(JsonElement a) => cfg.Printers.FirstOrDefault(p => p.Id == Str(a, "id")) ?? throw new UserError("Cette imprimante n'est plus dans la liste.");

    string Unique(string name, Printer me)
    {
        name = name.Trim(); if (name.Length > 40) name = name[..40].Trim();
        if (name == "") name = me.Short;
        var n = name;
        for (int i = 2; cfg.Printers.Any(p => p != me && p.Label.Equals(n, StringComparison.OrdinalIgnoreCase)); i++) n = $"{name} ({i})";
        return n;
    }

    void Free()
    {
        if (scanning != null || sending > 0) throw new UserError("Attends la fin du travail en cours avant de changer d'imprimante.");
    }

    void Use(Printer p)
    {
        if (p == cfg.Printer) return;
        Free();
        cfg.PrinterId = p.Id; cfg.Save();
        status = null; misses = 0; cardFront = null;
        Send(new { ev = "printers", prs = Prs() });
        Send(new { ev = "status", st = "wait", ink = Array.Empty<int>() });
        _ = Refresh();
    }

    async Task<object?> AddPrinter(JsonElement a)
    {
        var h = Str(a, "host").Trim();
        if (!Discovery.ValidHost(h)) throw new UserError("Cette adresse n'est pas valide. Exemple : 192.168.1.20");
        Free();
        var f = await Discovery.Probe(h, life.Token) ?? throw new UserError("Aucune imprimante ne répond à cette adresse.");
        if (!f.Caps.Print && !f.Caps.Scan) throw new UserError($"{(f.Model != "" ? f.Model : "Cette imprimante")} répond, mais elle ne sait ni imprimer ni scanner sans le pilote de son fabricant.");
        var old = cfg.Printers.FirstOrDefault(f.Same);
        if (old != null) { old.Host = f.Host; old.Learn(f); }
        else { f.Name = Unique(Str(a, "name"), f); cfg.Printers.Add(f); }
        var p = old ?? f;
        learned.Add(p.Id); cfg.Save();
        if (p != cfg.Printer) Use(p); else { Send(new { ev = "printers", prs = Prs() }); await Refresh(); }
        return new { prs = Prs(), known = old != null, name = p.Label };
    }

    Task<object?> RemovePrinter(JsonElement a)
    {
        var p = Prn(a);
        if (cfg.Printers.Count < 2) throw new UserError("C'est ta seule imprimante. Ajoute la nouvelle avant de retirer celle-ci.");
        if (p == cfg.Printer) Use(cfg.Printers.First(x => x != p));
        cfg.Printers.Remove(p); learned.Remove(p.Id); cfg.Save();
        return Ok(Prs());
    }

    // ---- Scanner ----
    object Pages() => pages.Select(p => p.Dto()).ToList();
    ScanPage Page(JsonElement a) => pages.FirstOrDefault(p => p.Id == Str(a, "id")) ?? throw new UserError("Cette page n'existe plus.");
    void Snapshot() { var old = pages.ToList(); undo = () => pages = old; }

    async Task RunScan(JsonElement a, bool feeder, List<ScanPage> got, bool live = true)
    {
        if (scanning != null) throw new UserError("Un scan est déjà en cours.");
        var size = ScanRequest.Sizes.GetValueOrDefault(Str(a, "size"), ScanRequest.Sizes["A4"]);
        var prt = Prt; var escl = Escl();
        int dpi = prt.Caps.FitScan(Num(a, "dpi") is var n and >= 75 and <= 1200 ? n : 300, feeder);
        string color = Str(a, "color");
        if (color == "Couleur" && !prt.Caps.ScanColor) color = "Gris";
        bool duplex = feeder && prt.Caps.FeederDuplex && Str(a, "source") == "rv";
        bool skew = Flag(a, "skew"), clean = Flag(a, "clean");
        scanning = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        try
        {
            await escl.Scan(new(feeder, color, dpi, Str(a, "kind"), size.W, size.H, duplex), async jpg =>
            {
                var f = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".jpg");
                var ((w, h), (tilt, levels)) = await Task.Run(() =>
                {
                    File.WriteAllBytes(f, color == "Noir" ? Img.Threshold(jpg) : jpg);
                    return (Img.SizeOf(f), Img.Measure(f));
                });
                var p = new ScanPage { File = f, Dpi = dpi, W = w, H = h, Tilt = tilt, Levels = color == "Noir" ? null : levels, Skew = skew, Clean = clean };
                got.Add(p);
                if (live) { pages.Add(p); Send(new { ev = "pages", pages = Pages() }); }
            }, scanning.Token);
        }
        catch (OperationCanceledException) when (scanning.IsCancellationRequested) { throw new UserError("Scan annulé."); }
        finally { scanning.Dispose(); scanning = null; }
    }

    /// <summary>Repère les pages blanches, sauf si tout est blanc.</summary>
    static async Task<HashSet<ScanPage>> Blank(List<ScanPage> got)
    {
        var b = await Task.Run(() => got.Where(p => Img.IsBlank(p.File)).ToHashSet());
        return b.Count == got.Count ? [] : b;
    }

    async Task<int> DropBlank(JsonElement a, List<ScanPage> got)
    {
        var blank = Flag(a, "blank") ? await Blank(got) : [];
        if (blank.Count == 0) return 0;
        Snapshot();
        pages.RemoveAll(blank.Contains);
        return blank.Count;
    }

    async Task<object?> Scan(JsonElement a)
    {
        var src = Str(a, "source");
        fronts = backs = null; frontStart = pages.Count;
        var got = new List<ScanPage>();
        await RunScan(a, src != "vitre", got);
        if (src == "rv" && !Prt.Caps.FeederDuplex) { fronts = got; return new { pages = Pages(), turn = true, removed = 0, count = got.Count }; }
        int n = src != "vitre" ? await DropBlank(a, got) : 0;
        return new { pages = Pages(), turn = false, removed = n, count = got.Count };
    }

    async Task<object?> ScanBacks(JsonElement a)
    {
        if (fronts == null) throw new UserError("Scanne d'abord les rectos.");
        var got = new List<ScanPage>();
        await RunScan(a, true, got);
        // La pile ressort à l'envers : le dernier verso passe en premier.
        got.Reverse();
        backs = got;
        bool same = fronts.Count == backs.Count;
        Interleave();
        int n = same ? await DropBlank(a, [.. fronts, .. backs]) : 0;
        return new { pages = Pages(), same, removed = n, fronts = fronts.Count, backs = got.Count };
    }

    void Interleave()
    {
        pages.RemoveAll(p => fronts!.Contains(p) || backs!.Contains(p));
        var mix = new List<ScanPage>();
        for (int i = 0; i < Math.Max(fronts!.Count, backs!.Count); i++)
        {
            if (i < fronts.Count) mix.Add(fronts[i]);
            if (i < backs.Count) mix.Add(backs[i]);
        }
        pages.InsertRange(Math.Min(frontStart, pages.Count), mix);
    }

    static string CleanName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '-');
        s = s.Trim().TrimEnd('.');
        if (s.Length > 120) s = s[..120].Trim();
        return s == "" ? "Scan" : s;
    }
    static string Free(string dir, string name, string ext)
    {
        var p = Path.Combine(dir, name + ext);
        for (int i = 2; File.Exists(p); i++) p = Path.Combine(dir, $"{name} ({i}){ext}");
        return p;
    }

    static string Sub(string s) => string.IsNullOrWhiteSpace(s) ? "" : CleanName(s);

    async Task<object?> Save(JsonElement a)
    {
        if (pages.Count == 0) throw new UserError("Il n'y a aucune page à enregistrer.");
        if (scanning != null) throw new UserError("Attends la fin du scan avant d'enregistrer.");
        var list = pages.ToList();
        var made = await SaveList(list, Str(a, "fmt"), Str(a, "name"), Math.Clamp(Num(a, "bri"), -50, 50), Math.Clamp(Num(a, "con"), -50, 50), cfg.Folder);
        pages = []; fronts = backs = null; undo = null;
        return new { name = Path.GetFileName(made[0]), count = made.Count, noText = Str(a, "fmt") == "PDF avec texte" && !Ocr.Available };
    }

    async Task<List<string>> SaveList(List<ScanPage> list, string fmt, string raw, int bri, int con, string folder)
    {
        var now = DateTime.Now;
        string name = CleanName(cfg.Template.Replace("{date}", now.ToString("yyyy-MM-dd")).Replace("{heure}", now.ToString("HH'h'mm")).Replace("{nom}", raw.Trim() == "" ? "Scan" : raw.Trim()));
        var made = await Img.Sta(() =>
        {
            Directory.CreateDirectory(folder);
            // Sans retouche, on garde le JPEG du scanner tel quel : aucune perte.
            bool Raw(ScanPage p) => p.Untouched && bri == 0 && con == 0;
            byte[] Jpeg(ScanPage p) => Raw(p) ? File.ReadAllBytes(p.File) : Img.Encode(Img.Render(p, 0, bri, con), "JPEG", 92, p.Dpi);
            var res = new List<string>();
            void Out(string path, Action<Stream> w)
            {
                var t = path + ".part";
                try { using (var s = File.Create(t)) w(s); File.Move(t, path); } catch { try { File.Delete(t); } catch { } throw; }
                res.Add(path);
            }
            if (fmt is "JPEG" or "PNG")
                for (int i = 0; i < list.Count; i++)
                {
                    var p = list[i];
                    Out(Free(folder, list.Count > 1 ? $"{name} - {i + 1:D2}" : name, fmt == "PNG" ? ".png" : ".jpg"),
                        s => s.Write(fmt == "PNG" ? Img.Encode(Img.Render(p, 0, bri, con), "PNG", 0, p.Dpi) : Jpeg(p)));
                }
            else if (fmt == "TIFF")
                Out(Free(folder, name, ".tif"), s =>
                {
                    var e = new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw };
                    foreach (var p in list) e.Frames.Add(BitmapFrame.Create(Img.WithDpi(Img.Render(p, 0, bri, con), p.Dpi)));
                    e.Save(s);
                });
            else
            {
                bool read = fmt == "PDF avec texte" && Ocr.Available;
                var text = new List<string>();
                Out(Free(folder, name, ".pdf"), s => PdfWriter.Write(s, list.Select(p =>
                {
                    if (!read) return new PdfPageData(Jpeg(p), p.Dpi);
                    var b = Img.Render(p, 0, bri, con);
                    OcrPage? o = null;
                    try { o = Ocr.Read(b); } catch (Exception e) { Log.Write(e); }
                    if (o != null) text.Add(o.Text);
                    return new PdfPageData(Raw(p) ? File.ReadAllBytes(p.File) : Img.Encode(b, "JPEG", 92, p.Dpi), p.Dpi, o);
                })));
                if (read) index.Set(res[0], string.Join('\n', text));
            }
            return res;
        });
        foreach (var p in list) try { File.Delete(p.File); } catch { }
        return made;
    }

    // ---- Raccourcis ----
    async Task<object?> RunShortcut(JsonElement a)
    {
        int i = Num(a, "index");
        var s = i < 0 ? new Shortcut { DocName = "Scan rapide" } : i < cfg.Shortcuts.Count ? cfg.Shortcuts[i] : throw new UserError("Ce raccourci n'existe plus.");
        bool feeder = s.Source == "chargeur";
        var args = JsonSerializer.SerializeToElement(new { size = "A4", dpi = s.Dpi, color = s.Color, kind = s.Kind, skew = s.Fix, clean = s.Fix });
        var got = new List<ScanPage>();
        try
        {
            await RunScan(args, feeder, got, false);
            if (feeder) { var b = await Blank(got); got.RemoveAll(b.Contains); }
            if (got.Count == 0) throw new UserError("Le scanner n'a renvoyé aucune page.");
            var made = await SaveList(got, s.Fmt, s.DocName == "" ? s.Name : s.DocName, 0, 0, Path.Combine(cfg.Folder, Sub(s.Folder)));
            return new { name = Path.GetFileName(made[0]), count = made.Count };
        }
        catch when (got.Count > 0)
        {
            // Rien n'est perdu : les pages déjà lues attendent dans l'écran Scanner.
            pages.AddRange(got.Where(p => File.Exists(p.File)));
            Send(new { ev = "pages", pages = Pages() });
            throw;
        }
    }

    // ---- Imprimer ----
    object Files() => files.Select(f => new { id = f.Id, name = f.Name, count = f.Count }).ToList();

    async Task<object?> PickPrint()
    {
        var d = new OpenFileDialog { Multiselect = true, Title = "Choisir les fichiers à imprimer", Filter = "PDF et images|" + string.Join(';', PrintFile.Extensions.Select(e => "*" + e)) };
        return d.ShowDialog(win) == true ? await AddFiles(d.FileNames) : new { files = Files(), added = 0, error = "" };
    }

    async Task<object?> AddFiles(IList<string> paths)
    {
        int n = 0; string err = "";
        foreach (var p in paths) try { files.Add(await PrintFile.Open(p)); n++; } catch (UserError e) { err = e.Message; }
        return new { files = Files(), added = n, error = err };
    }

    (PrintFile, PrintOptions) Job(JsonElement a)
    {
        var o = a.GetProperty("o").Deserialize<PrintOptions>(Json)!;
        o.Check();
        var f = files.FirstOrDefault(x => x.Id == o.File) ?? throw new UserError("Choisis d'abord un fichier.");
        o.JobName = f.Name;
        o.Fit(Prt.Caps);
        return (f, o);
    }

    async Task<object?> Preview(JsonElement a)
    {
        var (f, o) = Job(a);
        var faces = Composer.Faces(f, o);
        int i = Math.Clamp(Num(a, "face"), 0, faces.Count - 1);
        var (w, h) = PrintOptions.Sizes[o.Size];
        var png = await Img.Sta(() => Img.Encode(Composer.Face(f, o, faces[i], 900.0 / h), "JPEG", 88));
        int per = o.Sides == "Non" ? 1 : 2;
        return new { img = "data:image/jpeg;base64," + Convert.ToBase64String(png), w, h, face = i, faces = faces.Count, pages = faces.Sum(x => x.Count(p => p >= 0)), sheets = (faces.Count + per - 1) / per * o.Copies };
    }

    int sending;
    async Task<object?> Send(PrintOptions o, int dpi, int total, Func<int, BitmapSource> face)
    {
        var ipp = Ipp();   // l'imprimante choisie au départ, jusqu'au bout
        sending++;
        var path = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".pwg");
        try
        {
            // Une face à la fois en mémoire, le tout dans un fichier temporaire.
            await Img.Sta(() =>
            {
                using var s = new BufferedStream(File.Create(path), 1 << 20);
                PwgRaster.Start(s);
                for (int i = 0; i < total; i++) { PwgRaster.Page(s, face(i), o, dpi, i, total); GC.Collect(); }
                return 0;
            });
            // Certains modèles ne font qu'un exemplaire par travail : on l'envoie alors plusieurs fois.
            int times = o.Copies > o.Caps.CopiesMax ? o.Copies : 1, job = 0;
            if (times > 1) o.Copies = 1;
            for (int i = 0; i < times; i++) { using var r = File.OpenRead(path); job = await ipp.Print(o, r); }
            return new { job };
        }
        finally { sending--; try { File.Delete(path); } catch { } }
    }

    async Task<object?> Print(JsonElement a)
    {
        var (f, o) = Job(a);
        var faces = Composer.Faces(f, o);
        bool pdf = f.Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        int dpi = o.Caps.FitPrint(o.Quality == "Supérieure" || o.Quality == "Normale" && pdf ? 600 : 300);
        return await Send(o, dpi, faces.Count, i => Composer.Face(f, o, faces[i], dpi / 2540.0));
    }

    // ---- Copier ----
    async Task<object?> Copy(JsonElement a)
    {
        string mode = Str(a, "mode"), step = Str(a, "step");
        var o = new PrintOptions { Copies = Num(a, "copies"), Mono = Flag(a, "mono"), Quality = Str(a, "quality"), Optimize = mode == "Photo" ? "Photo" : "Auto", JobName = "Copie PipouScan" };
        o.Check();
        var prt = Prt;
        if (!prt.Caps.Medias.Contains(o.Media)) o.Media = prt.Caps.Medias[0];
        o.Fit(prt.Caps);
        int dpi = prt.Caps.FitScan(300, !prt.Caps.Platen), outDpi = prt.Caps.FitPrint(300);
        if (scanning != null) throw new UserError("Un scan est déjà en cours.");
        var size = ScanRequest.Sizes[mode == "Carte" ? "Carte" : "A4"];
        byte[]? got = null;
        scanning = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        try
        {
            await Escl().Scan(new(!prt.Caps.Platen, o.Mono || !prt.Caps.ScanColor ? "Gris" : "Couleur", dpi, mode == "Photo" ? "Photo" : "Texte et photo", size.W, size.H), b => { got ??= b; return Task.CompletedTask; }, scanning.Token);
        }
        catch (OperationCanceledException) when (scanning.IsCancellationRequested) { throw new UserError("Copie annulée."); }
        finally { scanning.Dispose(); scanning = null; }
        if (got == null) throw new UserError("Le scanner n'a renvoyé aucune image.");
        if (mode == "Carte" && step != "verso") { cardFront = got; return new { turn = true }; }
        var imgs = mode == "Carte" && cardFront != null ? new[] { cardFront, got } : [got];
        cardFront = null;
        int light = Math.Clamp(Num(a, "light"), -50, 50);
        double zoom = mode == "Carte" ? 1 : Math.Clamp(Num(a, "zoom"), 25, 200) / 100.0;
        return await Send(o, outDpi, 1, _ => Composer.Copy(imgs.Select(b =>
        {
            using var ms = new MemoryStream(b);
            return (Img.Adjust(BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0], light, 0), dpi);
        }).ToList(), o, zoom, outDpi / 2540.0));
    }

    // ---- Documents ----
    string Doc(JsonElement a) => docs.TryGetValue(Str(a, "id"), out var p) && File.Exists(p) ? p : throw new UserError("Ce fichier n'existe plus.");

    async Task<object?> Docs()
    {
        var opt = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
        var l = await Task.Run(() => !Directory.Exists(cfg.Folder) ? [] : new DirectoryInfo(cfg.Folder).EnumerateFiles("*", opt)
            .Where(f => PrintFile.Extensions.Contains(f.Extension.ToLowerInvariant())).OrderByDescending(f => f.LastWriteTime).Take(300).ToList());
        docs.Clear();
        var r = l.Select((f, i) =>
        {
            var id = $"{i}-{f.LastWriteTimeUtc.Ticks:x}";
            docs[id] = f.FullName;
            var dir = Path.GetRelativePath(cfg.Folder, f.DirectoryName!);
            return new { id, name = Path.GetFileNameWithoutExtension(f.Name), dir = dir == "." ? "" : dir, type = f.Extension.TrimStart('.').ToUpperInvariant().Replace("JPG", "JPEG").Replace("TIFF", "TIF"), date = f.LastWriteTime, size = f.Length };
        }).ToList();
        _ = ReadDocs();
        return r;
    }

    bool reading;
    /// <summary>Lit en arrière-plan le texte des documents pas encore connus.</summary>
    async Task ReadDocs()
    {
        if (reading || !Ocr.Available) return;
        reading = true;
        try
        {
            int done = 0;
            var tried = new HashSet<string>();
            while (docs.Values.FirstOrDefault(p => !tried.Contains(p) && File.Exists(p) && index.Get(p) == null) is { } path)
            {
                tried.Add(path);
                Send(new { ev = "reading", left = docs.Values.Count(p => index.Get(p) == null) });
                while (scanning != null) await Task.Delay(1000, life.Token);
                try
                {
                    var f = await PrintFile.Open(path);
                    index.Set(path, await Img.Sta(() =>
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        var t = new List<string>();
                        for (int i = 0; i < Math.Min(f.Count, 20) && !life.IsCancellationRequested; i++) t.Add(Ocr.Read(f.Render(i, 1700))?.Text ?? "");
                        return string.Join('\n', t);
                    }));
                }
                catch (UserError) { index.Set(path, ""); }
                if (++done % 5 == 0) index.Save(docs.Values);
            }
            if (docs.Count > 0) index.Save(docs.Values);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Write(e); }
        finally { reading = false; Send(new { ev = "reading", left = 0 }); }
    }

    async Task<object?> Merge(JsonElement a)
    {
        var l = a.GetProperty("ids").EnumerateArray().Select(i => docs[i.GetString()!]).ToList();
        if (l.Count < 2) throw new UserError("Choisis au moins deux documents.");
        var to = Free(Path.GetDirectoryName(l[0])!, CleanName("Fusion " + Path.GetFileNameWithoutExtension(l[0])), ".pdf");
        var t = to + ".part";
        try
        {
            await using (var s = File.Create(t)) await Task.Run(() => PdfMerge.Run(l, s));
            File.Move(t, to);
        }
        catch { try { File.Delete(t); } catch { } throw; }
        index.Set(to, string.Join('\n', l.Select(p => index.Get(p) ?? "")));
        return await Docs();
    }

    Task<object?> Rename(JsonElement a)
    {
        var p = Doc(a);
        if (string.IsNullOrWhiteSpace(Str(a, "name"))) throw new UserError("Donne un nom au document.");
        var to = Path.Combine(Path.GetDirectoryName(p)!, CleanName(Str(a, "name")) + Path.GetExtension(p));
        if (!string.Equals(to, p, StringComparison.OrdinalIgnoreCase) && File.Exists(to)) throw new UserError("Un document porte déjà ce nom.");
        var known = index.Get(p);
        File.Move(p, to);
        if (known != null) index.Set(to, known);
        return Docs();
    }

    Task<object?> SetCfg(JsonElement a)
    {
        if (a.TryGetProperty("theme", out var t)) { cfg.Theme = t.GetString()!; win.ApplyTheme(cfg.Theme); }
        if (a.TryGetProperty("icon", out var i)) win.SetIcon(i.GetString() ?? "");
        if (a.TryGetProperty("template", out var m)) cfg.Template = string.IsNullOrWhiteSpace(m.GetString()) ? "{date} {nom}" : m.GetString()!;
        if (a.TryGetProperty("updates", out var z)) cfg.Updates = z.GetBoolean();
        if (a.TryGetProperty("tray", out var y)) { cfg.Tray = y.GetBoolean(); win.SyncTray(); if (!cfg.Tray) Startup = false; }
        if (a.TryGetProperty("startup", out var u)) { Startup = u.GetBoolean(); if (Startup) { cfg.Tray = true; win.SyncTray(); } }
        cfg.Save();
        return Ok(new { cfg, startup = Startup });
    }

    // ---- Mise à jour ----
    int updating = -1; // pourcentage téléchargé, -1 si rien n'est en cours
    object? Update() => win.Upd.Available is { } r ? new { version = r.Version.ToString(3), notes = r.Notes, mb = (int)Math.Ceiling(r.Size / 1048576.0), pct = updating, installed = Installer.IsInstalled } : null;
    public void TellUpdate() => Send(new { ev = "update", upd = Update() });

    async Task<object?> RunUpdate()
    {
        if (!Installer.IsInstalled) { Shell(Updater.Page); return null; } // sans installation, l'utilisateur range son fichier lui-même
        if (updating >= 0) return null;
        void Free() { if (Unsaved > 0) throw new UserError("Enregistre ou abandonne d'abord le scan en cours, puis relance la mise à jour."); if (Working) throw new UserError("Attends la fin du travail en cours, puis relance la mise à jour."); }
        Free();
        updating = 0; TellUpdate();
        try
        {
            var step = new Progress<int>(p => { if (updating >= 0) { updating = p; TellUpdate(); } });
            string file;
            try { file = await Task.Run(() => win.Upd.Download(step, life.Token)); }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException || e is OperationCanceledException && !life.IsCancellationRequested)
            {
                Log.Write("Mise à jour : " + e);
                throw new UserError(e is InvalidDataException ? "Le fichier téléchargé est abîmé. Réessaie." : "Le téléchargement a échoué. Vérifie ta connexion Internet, puis réessaie.");
            }
            Free(); // un scan a pu être lancé pendant le téléchargement
            // Le nouveau fichier demande à celui-ci de se fermer, prend sa place, puis rouvre PipouScan.
            using (Process.Start(new ProcessStartInfo(file) { UseShellExecute = false, ArgumentList = { "--install", "--quiet", "--ouvrir" } })) { }
            await Task.Delay(25000, life.Token);
            throw new UserError("La mise à jour n'a pas pu s'installer. Quitte PipouScan, puis réessaie.");
        }
        finally { updating = -1; TellUpdate(); }
    }

    static bool Startup { get => Installer.Startup; set => Installer.Startup = value; }

    // ---- Diagnostic ----
    async Task<object?> Diagnose()
    {
        var l = new List<object>();
        void Step(string name, string st, string text) { l.Add(new { name, st, text }); Send(new { ev = "diag", steps = l }); }
        if (!NetworkInterface.GetIsNetworkAvailable()) { Step("Connexion du PC", "bad", "Ce PC n'est relié à aucun réseau. Active le Wi-Fi puis recommence."); return l; }
        Step("Connexion du PC", "ok", "Le PC est relié au réseau.");
        var p = cfg.Printer; var old = p?.Host;
        var found = p != null ? await Discovery.Find(p, life.Token) : null;
        var h = found?.Host;
        if (p == null || found == null || h == null) { Step("Présence de l'imprimante", "bad", "Elle ne répond pas. Allume-la, vérifie qu'elle est sur le même Wi-Fi que ce PC, et attends une minute."); misses = 5; status = new { ev = "status", st = "off" }; Send(status); return l; }
        p.Host = h; p.Learn(found); learned.Add(p.Id); cfg.Save();
        Send(new { ev = "printers", prs = Prs() });
        Step("Présence de l'imprimante", "ok", old != null && h != old ? $"Elle avait changé d'adresse : PipouScan l'a retrouvée en {h}." : $"Elle répond à l'adresse {h}.");
        if (!p.Caps.Print) Step("Impression", "warn", "Ce modèle ne sait pas imprimer sans le pilote de son fabricant.");
        else try { int s = await Ipp().Validate(new PrintOptions { Size = p.Caps.Sizes.Contains("A4") ? "A4" : p.Caps.Sizes[0], Media = p.Caps.Medias[0] }.Fit(p.Caps)); Step("Impression", s < 0x100 ? "ok" : "bad", s < 0x100 ? "L'imprimante accepte une page de test, sans l'imprimer." : $"L'imprimante refuse les impressions (code {s:X4}). Éteins-la puis rallume-la."); }
        catch { Step("Impression", "bad", "Le service d'impression ne répond pas. Éteins l'imprimante puis rallume-la."); }
        if (!p.Caps.Scan) Step("Scanner", "ok", "Ce modèle n'a pas de scanner.");
        else try
        {
            var (s, adf) = await Escl().Status(life.Token);
            Step("Scanner", adf.Contains("Jam") ? "bad" : "ok", adf.Contains("Jam") ? "Une feuille est coincée dans le chargeur." : s == "Processing" ? "Il fonctionne, un scan est en cours." : "Il est prêt.");
        }
        catch { Step("Scanner", "bad", "Le scanner ne répond pas. Éteins l'imprimante puis rallume-la."); }
        await Refresh();
        var j = JsonSerializer.SerializeToElement(status, Json);
        var st = Str(j, "st");
        Step("Papier et capot", st is "ok" or "encre" ? "ok" : "bad", st switch { "papier" => "Le bac est vide.", "bourrage" => "Il y a un bourrage papier.", "capot" => "Un capot est ouvert.", "stop" => "L'imprimante est en pause : regarde son écran.", "off" => "L'état n'a pas pu être lu.", _ => "Rien à signaler." });
        var low = j.TryGetProperty("ink", out var ink) ? ink.EnumerateArray().Where(x => x.GetProperty("level").GetInt32() is >= 0 and < 20).Select(x => Str(x, "name").ToLowerInvariant() switch { var n when n.Contains("black") => "noir", var n when n.Contains("cyan") => "cyan", var n when n.Contains("magenta") => "magenta", var n when n.Contains("yellow") => "jaune", _ => "" }).Where(x => x != "").ToList() : [];
        Step("Encre", low.Count > 0 || st == "encre" ? "warn" : "ok", low.Count > 0 ? "Bientôt vide : " + string.Join(", ", low) + "." : st == "encre" ? "Une cartouche est vide ou absente." : "Les niveaux sont suffisants.");
        if (p.Caps.Print) try { var q = await Ipp().Jobs(); Step("File d'attente", q.Any(x => x.State is 4 or 6) ? "warn" : "ok", q.Count == 0 ? "Aucune impression en attente." : q.Any(x => x.State is 4 or 6) ? "Une impression est bloquée. Tu peux vider la file ci-dessous." : $"{q.Count} impression(s) en cours."); }
        catch { Step("File d'attente", "warn", "Elle n'a pas pu être lue."); }
        return l;
    }

    // ---- Fichiers servis à l'interface ----
    public async Task<(byte[]?, string)> Resource(Uri u)
    {
        var p = u.AbsolutePath.Trim('/').Split('/');
        try
        {
            if (p.Length == 1)
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui/" + p[0]);
                if (s == null) return (null, "");
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return (ms.ToArray(), Path.GetExtension(p[0]) switch { ".html" => "text/html; charset=utf-8", ".css" => "text/css; charset=utf-8", ".js" => "text/javascript; charset=utf-8", _ => "image/png" });
            }
            int w = p.Length > 2 && int.TryParse(p[2], out var n) ? Math.Clamp(n, 50, 1600) : 900;
            if (p[0] == "page" && pages.FirstOrDefault(x => x.Id == p[1]) is { } page)
                return (await Img.Sta(() => Img.Encode(Img.Render(page, w), "JPEG", 85)), "image/jpeg");
            if (p[0] == "doc" && docs.TryGetValue(p[1], out var path))
            {
                var f = await PrintFile.Open(path);
                return (await Img.Sta(() =>
                {
                    var b = f.Render(0, w);
                    if (b.PixelWidth > w) { b = new TransformedBitmap(b, new System.Windows.Media.ScaleTransform((double)w / b.PixelWidth, (double)w / b.PixelWidth)); b.Freeze(); }
                    return Img.Encode(b, "JPEG", 82);
                }), "image/jpeg");
            }
        }
        catch (Exception e) { if (e is not UserError) Log.Write(e); }
        return (null, "");
    }

    public void Dispose()
    {
        life.Cancel();
        try { Directory.Delete(temp, true); } catch { }
    }
}
