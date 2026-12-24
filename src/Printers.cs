using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PipouScan;

/// <summary>Une imprimante enregistrée. Son identifiant unique (Uuid) la suit même si son adresse change.</summary>
public class Printer
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public string Model { get; set; } = "";
    public string Uuid { get; set; } = "";
    public Caps Caps { get; set; } = new();
    [JsonIgnore] public string Short => Model != "" ? Regex.Replace(Model, @"\s+series$", "", RegexOptions.IgnoreCase) : Host;
    [JsonIgnore] public string Label => Name != "" ? Name : Short;

    public bool Same(Printer o) => Uuid != "" && o.Uuid != "" ? Uuid == o.Uuid : Host == o.Host;

    /// <summary>Reprend ce que l'imprimante vient d'annoncer.</summary>
    public void Learn(Printer fresh)
    {
        if (fresh.Model != "") Model = fresh.Model;
        if (fresh.Uuid != "") Uuid = fresh.Uuid;
        // Un scanner déjà vu qui ne répond pas à cet instant n'a pas disparu : on garde ce qu'on sait de lui.
        if (Caps.V > 0 && Caps.Scan && !fresh.Caps.Scan) fresh.Caps.KeepScan(Caps);
        if (Caps.V > 0 && Caps.Print && !fresh.Caps.Print) return;
        Caps = fresh.Caps;
    }
}

/// <summary>Ce que l'imprimante sait faire, lu auprès d'elle. Les valeurs par défaut sont celles de l'OfficeJet Pro 8130e.</summary>
public class Caps
{
    public const int Version = 1;
    /// <summary>0 = pas encore lu, ou lecture incomplète.</summary>
    public int V { get; set; }

    public bool Print { get; set; } = true;
    public bool Color { get; set; } = true;
    public bool Gray { get; set; } = true;
    public bool Duplex { get; set; } = true;
    public bool Borderless { get; set; } = true;
    public bool ScaleNone { get; set; } = true;
    public bool MediaType { get; set; } = true;
    public string SheetBack { get; set; } = "rotated";
    public int CopiesMax { get; set; } = 99;
    public List<int> PrintDpi { get; set; } = [300, 600];
    public List<int> Quality { get; set; } = [3, 4, 5];
    /// <summary>Marges haut, bas, gauche, droite, en centièmes de millimètre.</summary>
    public List<int> Margins { get; set; } = [296, 296, 296, 296];
    public List<string> Optimize { get; set; } = ["auto", "graphics", "photo", "text"];
    public List<string> Sizes { get; set; } = [.. PrintOptions.Sizes.Keys.Where(k => k != "A3")];
    public List<string> Medias { get; set; } = [.. PrintOptions.Medias.Keys.Where(k => PrintOptions.Medias[k].StartsWith("com.hp") || PrintOptions.Medias[k] is "stationery" or "stationery-lightweight" or "stationery-heavyweight")];

    public bool Scan { get; set; } = true;
    public bool Platen { get; set; } = true;
    public bool Feeder { get; set; } = true;
    public bool FeederDuplex { get; set; }
    public bool ScanColor { get; set; } = true;
    public bool FormatExt { get; set; } = true;
    public int EsclPort { get; set; } = 80;
    public string EsclVersion { get; set; } = "2.9";
    public int FeederMax { get; set; } = 35;
    public List<int> PlatenDpi { get; set; } = [75, 150, 200, 300, 600, 1200];
    public List<int> FeederDpi { get; set; } = [75, 150, 200, 300];
    public List<int> PlatenMax { get; set; } = [2550, 3508];
    public List<int> FeederMaxSize { get; set; } = [2550, 4200];
    public List<string> Intents { get; set; } = ["Document", "TextAndGraphic", "Photo"];

    [JsonIgnore] public int Margin => Margins.Max();
    public int FitPrint(int want) => PrintDpi.OrderBy(d => Math.Abs(d - want)).ThenByDescending(d => d).First();
    /// <summary>La résolution demandée, sinon la suivante au-dessus, sinon la plus fine.</summary>
    public int FitScan(int want, bool feeder)
    {
        var l = (feeder ? FeederDpi : PlatenDpi).Order().ToList();
        return l.Any(d => d >= want) ? l.First(d => d >= want) : l[^1];
    }

    public void KeepScan(Caps o)
    {
        (Scan, Platen, Feeder, FeederDuplex, ScanColor, FormatExt, EsclPort, EsclVersion, FeederMax) = (o.Scan, o.Platen, o.Feeder, o.FeederDuplex, o.ScanColor, o.FormatExt, o.EsclPort, o.EsclVersion, o.FeederMax);
        (PlatenDpi, FeederDpi, PlatenMax, FeederMaxSize, Intents) = (o.PlatenDpi, o.FeederDpi, o.PlatenMax, o.FeederMaxSize, o.Intents);
    }

    public void ReadPrint(Dictionary<string, List<object>> a)
    {
        List<string> S(string k) => a.TryGetValue(k, out var v) ? v.OfType<string>().ToList() : [];
        List<int> N(string k) => a.TryGetValue(k, out var v) ? v.OfType<int>().ToList() : [];
        Print = S("document-format-supported").Contains("image/pwg-raster");
        var types = S("pwg-raster-document-type-supported");
        Color = types.Count > 0 ? types.Contains("srgb_8") : a.TryGetValue("color-supported", out var c) && c[0] is true;
        Gray = types.Count == 0 || types.Contains("sgray_8");
        if (!Color && !Gray) Print = false;
        Duplex = S("sides-supported").Contains("two-sided-long-edge");
        SheetBack = S("pwg-raster-document-sheet-back").FirstOrDefault() ?? "normal";
        ScaleNone = S("print-scaling-supported").Contains("none");
        Optimize = S("print-content-optimize-supported");
        Quality = N("print-quality-supported").Where(q => q is >= 3 and <= 5).ToList();
        PrintDpi = N("pwg-raster-document-resolution-supported").Where(d => d is >= 150 and <= 1200).Distinct().ToList();
        if (PrintDpi.Count == 0) PrintDpi = [300];
        CopiesMax = a.TryGetValue("copies-supported", out var cp) && cp[0] is ValueTuple<int, int> r ? Math.Max(1, r.Item2) : 1;

        var m = new[] { "top", "bottom", "left", "right" }.Select(x => N($"media-{x}-margin-supported")).ToList();
        Borderless = m.All(x => x.Contains(0));
        Margins = m.Select(x => x.Where(v => v > 0).DefaultIfEmpty(x.Count > 0 ? 0 : 423).Min()).ToList();

        var sizes = S("media-supported");
        Sizes = PrintOptions.Sizes.Keys.Where(k => sizes.Any(x => x.StartsWith(PrintOptions.PwgNames[k], StringComparison.Ordinal))).ToList();
        if (Sizes.Count == 0) Sizes = ["A4"];
        var medias = S("media-type-supported");
        Medias = PrintOptions.Medias.Where(k => medias.Contains(k.Value)).Select(k => k.Key).ToList();
        MediaType = Medias.Count > 0;
        if (Medias.Count == 0) Medias = ["Papier ordinaire"];
    }

    public void ReadScan(XDocument x, int port)
    {
        XElement? E(XElement? p, string n) => p?.Descendants().FirstOrDefault(e => e.Name.LocalName == n);
        List<string> All(XElement? p, string n) => p?.Descendants().Where(e => e.Name.LocalName == n).Select(e => e.Value.Trim()).ToList() ?? [];
        int Num(XElement? p, string n, int def) => int.TryParse(E(p, n)?.Value, out var v) && v > 0 ? v : def;
        var root = x.Root;
        // Certains modèles décrivent leurs profils une seule fois, en tête du document.
        List<int> Dpi(XElement p)
        {
            foreach (var at in new[] { p, root! })
            {
                var l = All(at, "XResolution").Select(v => int.TryParse(v, out var n) ? n : 0).Where(n => n is >= 75 and <= 1200).Distinct().ToList();
                if (l.Count > 0) return l;
                if (E(at, "XResolutionRange") is { } rg) { int a = Num(rg, "Min", 75), b = Num(rg, "Max", 300); l = new[] { 75, 150, 200, 300, 600, 1200 }.Where(n => n >= a && n <= b).ToList(); if (l.Count > 0) return l; }
            }
            return [300];
        }
        var platen = E(root, "PlatenInputCaps"); var one = E(root, "AdfSimplexInputCaps"); var two = E(root, "AdfDuplexInputCaps");
        var adf = one ?? two;
        Platen = platen != null; Feeder = adf != null; FeederDuplex = two != null;
        Scan = Platen || Feeder;
        if (!Scan) return;
        if (platen != null) { PlatenDpi = Dpi(platen); PlatenMax = [Num(platen, "MaxWidth", 2550), Num(platen, "MaxHeight", 3508)]; }
        if (adf != null) { FeederDpi = Dpi(adf); FeederMaxSize = [Num(adf, "MaxWidth", 2550), Num(adf, "MaxHeight", 3508)]; }
        FeederMax = Num(root, "FeederCapacity", 0);
        ScanColor = All(root, "ColorMode").Contains("RGB24");
        FormatExt = All(root, "DocumentFormatExt").Contains("image/jpeg");
        Intents = All(root, "Intent").Concat(All(root, "SupportedIntent")).Distinct().ToList();
        var v = E(root, "Version")?.Value.Trim() ?? "";
        EsclVersion = Regex.IsMatch(v, @"^\d{1,2}\.\d{1,3}$") ? v : "2.0";
        EsclPort = port;
    }
}

/// <summary>Trouve les imprimantes : celles de Windows, puis celles qui s'annoncent sur le réseau (mDNS).</summary>
public static partial class Discovery
{
    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,250})$")] private static partial Regex HostRx();
    public static bool ValidHost(string h) => HostRx().IsMatch(h);

    /// <summary>Remplaçable par les tests.</summary>
    public static Func<Task<List<string>>> Candidates { get; set; } = async () =>
    {
        var win = Task.Run(WindowsHosts);
        var all = await Task.WhenAll(Mdns("_uscan"), Mdns("_ipp"));
        return [.. await win, .. all[0], .. all[1]];
    };

    /// <summary>Interroge une adresse. Null si aucune imprimante n'y répond.</summary>
    public static async Task<Printer?> Probe(string host, CancellationToken ct = default)
    {
        var p = new Printer { Host = host, Caps = new() { Print = false, Scan = false } };
        var ipp = Task.Run(async () =>
        {
            try { using var c = CancellationTokenSource.CreateLinkedTokenSource(ct); c.CancelAfter(6000); return await new IppClient(host).Describe(c.Token); }
            catch { return null; }
        }, ct);
        var escl = EsclClient.Describe(host, ct);
        if (await ipp is { } a)
        {
            string One(string k) => a.TryGetValue(k, out var v) ? $"{v[0]}" : "";
            p.Caps.ReadPrint(a);
            p.Model = One("printer-make-and-model");
            p.Uuid = Norm(One("printer-uuid"));
        }
        var (doc, port, sure) = await escl;
        if (doc != null)
        {
            string V(string n) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == n)?.Value.Trim() ?? "";
            p.Caps.ReadScan(doc, port);
            if (p.Model == "") p.Model = V("MakeAndModel");
            if (p.Uuid == "") p.Uuid = Norm(V("UUID"));
        }
        ct.ThrowIfCancellationRequested();
        if (ipp.Result == null && doc == null) return null;
        // Lecture incomplète : elle sera refaite au prochain contact.
        p.Caps.V = ipp.Result != null && (doc != null || sure) ? Caps.Version : 0;
        return p;
    }
    static string Norm(string u) => u.Trim().ToLowerInvariant().Replace("urn:uuid:", "");

    /// <summary>Toutes les imprimantes utilisables du réseau, chacune une seule fois.</summary>
    public static async Task<List<Printer>> Search(CancellationToken ct = default)
    {
        var hosts = (await Candidates()).Distinct().Take(40).ToList();
        var l = new List<Printer>();
        foreach (var p in await Task.WhenAll(hosts.Select(h => Probe(h, ct))))
            if (p != null && (p.Caps.Print || p.Caps.Scan) && !l.Any(x => x.Same(p))) l.Add(p);
        return l;
    }

    /// <summary>Retrouve cette imprimante précise, même à une autre adresse. Jamais une autre à sa place.</summary>
    public static async Task<Printer?> Find(Printer p, CancellationToken ct = default)
    {
        bool Ok(Printer f) => p.Uuid == "" || f.Uuid == "" || f.Uuid == p.Uuid;
        if (p.Host != "" && await Probe(p.Host, ct) is { } here && Ok(here)) return here;
        var l = await Search(ct);
        if (p.Uuid != "") return l.FirstOrDefault(f => f.Uuid == p.Uuid);
        return l.Count == 1 ? l[0] : null; // jamais contactée : on ne devine que s'il n'y a pas de doute
    }

    static List<string> WindowsHosts()
    {
        var l = new List<string>();
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Print\Printers");
            foreach (var n in k?.GetSubKeyNames() ?? [])
            {
                using var p = k!.OpenSubKey(n);
                if (Uri.TryCreate(p?.GetValue("Location") as string, UriKind.Absolute, out var u) && u.HostNameType == UriHostNameType.IPv4) l.Add(u.Host);
            }
        }
        catch { }
        return l;
    }

    static async Task<List<string>> Mdns(string service)
    {
        var l = new List<string>();
        // Question PTR « service._tcp.local » avec réponse directe demandée (bit QU).
        byte[] q = [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, (byte)service.Length, .. System.Text.Encoding.ASCII.GetBytes(service), 4, .. "_tcp"u8, 5, .. "local"u8, 0, 0, 12, 0x80, 1];
        var ips = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
        await Task.WhenAll(ips.Select(async ip =>
        {
            try
            {
                using var u = new UdpClient(new IPEndPoint(ip, 0));
                using var c = new CancellationTokenSource(2500);
                await u.SendAsync(q, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), c.Token);
                while (true)
                {
                    var r = await u.ReceiveAsync(c.Token);
                    lock (l) l.Add(r.RemoteEndPoint.Address.ToString());
                }
            }
            catch { }
        }));
        return l;
    }
}
