using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PipouScan;

/// <summary>Fausse imprimante réseau, sur une adresse locale 127.0.0.x. Rien ne sort sur du papier.</summary>
public class FakePrinter
{
    public string Host = "", Uuid = "", Model = "";
    public string Kind = "";              // laser, multi, airprint
    public byte[] Page = [];              // image renvoyée par le scanner
    public int Pages = 4;                 // faces rendues par le chargeur
    public string? Folder;                // où garder une trace des demandes
    public readonly List<byte[]> Jobs = [];
    public readonly List<string> Scans = [];
    int left;

    public FakePrinter Start()
    {
        Listen(631);
        if (Kind == "multi") Listen(8080);
        // Le port 80 est déjà pris sur les machines de GitHub : ce modèle n'a de toute façon pas de scanner utilisable.
        if (Kind == "airprint") try { Listen(80); } catch (SocketException) { Console.WriteLine($"PORT 80 déjà pris sur {Host}, ignoré"); }
        return this;
    }

    void Listen(int port)
    {
        var l = new TcpListener(IPAddress.Parse(Host), port);
        l.Start();
        _ = Task.Run(async () => { while (true) { var c = await l.AcceptTcpClientAsync(); _ = Task.Run(() => Serve(c)); } });
    }

    async Task Serve(TcpClient c)
    {
        using var _ = c;
        try
        {
            var s = c.GetStream();
            var head = new List<byte>(); var one = new byte[1];
            while (!(head.Count > 3 && head[^1] == 10 && head[^2] == 13 && head[^3] == 10)) { if (await s.ReadAsync(one) == 0) return; head.Add(one[0]); }
            var lines = Encoding.ASCII.GetString([.. head]).Split("\r\n");
            var first = lines[0].Split(' ');
            int len = lines.Where(x => x.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(x => int.Parse(x[15..])).FirstOrDefault();
            var body = new byte[len]; await s.ReadExactlyAsync(body);
            var (code, type, data, extra) = first[1].Contains("eSCL") ? Escl(first[0], first[1], body) : first[1] == "/ipp/print" ? (200, "application/ipp", Ipp(body), "") : (404, "text/plain", [], "");
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} X\r\nContent-Type: {type}\r\nContent-Length: {data.Length}\r\n{extra}Connection: close\r\n\r\n"));
            await s.WriteAsync(data);
        }
        catch (IOException) { }
    }

    byte[] Ipp(byte[] q)
    {
        int op = q[2] << 8 | q[3], id = q[4] << 24 | q[5] << 16 | q[6] << 8 | q[7];
        var w = new IppWriter().Header(0, id).Tag(1).Str(0x47, "attributes-charset", "utf-8").Str(0x48, "attributes-natural-language", "fr");
        if (op == 2)
        {
            lock (Jobs) { Jobs.Add(q); if (Folder != null) File.WriteAllBytes(Path.Combine(Folder, $"{Kind}-{Jobs.Count}.ipp"), q); }
            return w.Tag(2).Int("job-id", 100 + Jobs.Count).Tag(3).ToArray();
        }
        if (op != 0x0B) return w.Tag(3).ToArray();
        w.Tag(4).Str(0x41, "printer-make-and-model", Model).Str(0x45, "printer-uuid", "urn:uuid:" + Uuid).Enum("printer-state", 3).Keyword("printer-state-reasons", "none");
        void Many(byte tag, string n, params int[] v) { for (int i = 0; i < v.Length; i++) { if (tag == 0x32) w.Resolution(i == 0 ? n : "", v[i]); else if (tag == 0x23) w.Enum(i == 0 ? n : "", v[i]); else w.Int(i == 0 ? n : "", v[i]); } }
        void Margin(params int[] v) { foreach (var s in new[] { "top", "bottom", "left", "right" }) Many(0x21, $"media-{s}-margin-supported", v); }
        void Copies(int n) => w.Raw(0x33, "copies-supported", [0, 0, 0, 1, 0, 0, 0, (byte)n]);
        if (Kind == "laser")
        {
            w.Str(0x42, "marker-names", "Black Toner Cartridge").Int("marker-levels", 45);
            w.Str(0x49, "document-format-supported", "image/pwg-raster").Raw(0x22, "color-supported", [0]).Keyword("sides-supported", "one-sided", "two-sided-long-edge", "two-sided-short-edge");
            w.Keyword("media-supported", "iso_a4_210x297mm", "na_letter_8.5x11in", "iso_dl_110x220mm").Keyword("media-type-supported", "stationery", "envelope", "labels");
            w.Keyword("pwg-raster-document-type-supported", "sgray_8", "black_1").Keyword("pwg-raster-document-sheet-back", "flipped");
            Many(0x32, "pwg-raster-document-resolution-supported", 600); Many(0x23, "print-quality-supported", 4); Margin(423); Copies(1);
        }
        if (Kind == "multi")
        {
            w.Str(0x42, "marker-names", "Cyan ink").Str(0x42, "", "Black ink").Int("marker-levels", 80).Int("", 15);
            w.Str(0x49, "document-format-supported", "image/pwg-raster").Raw(0x22, "color-supported", [1]).Keyword("sides-supported", "one-sided");
            w.Keyword("media-supported", "iso_a3_297x420mm", "iso_a4_210x297mm", "na_index-4x6_4x6in").Keyword("media-type-supported", "stationery", "photographic-glossy");
            w.Keyword("pwg-raster-document-type-supported", "srgb_8", "sgray_8").Keyword("print-scaling-supported", "auto", "none").Keyword("print-content-optimize-supported", "auto", "photo");
            Many(0x32, "pwg-raster-document-resolution-supported", 360, 720); Many(0x23, "print-quality-supported", 4, 5); Margin(0, 300); Copies(99);
        }
        if (Kind == "airprint") w.Str(0x49, "document-format-supported", "image/urf").Raw(0x22, "color-supported", [1]);
        return w.Tag(3).ToArray();
    }

    (int, string, byte[], string) Escl(string verb, string path, byte[] body)
    {
        (int, string, byte[], string) Xml(string x) => (200, "text/xml", Encoding.UTF8.GetBytes(x), "");
        const string ns = "xmlns:scan=\"http://schemas.hp.com/imaging/escl/2011/05/03\" xmlns:pwg=\"http://www.pwg.org/schemas/2010/12/sm\"";
        if (Kind != "multi") return (404, "text/plain", [], "");
        if (path.EndsWith("ScannerCapabilities"))
        {
            string caps = "<scan:MaxWidth>2550</scan:MaxWidth><scan:MaxHeight>3507</scan:MaxHeight>";
            string Res(params int[] d) => "<scan:SettingProfiles><scan:SettingProfile><scan:ColorModes><scan:ColorMode>RGB24</scan:ColorMode><scan:ColorMode>Grayscale8</scan:ColorMode></scan:ColorModes><scan:SupportedResolutions><scan:DiscreteResolutions>" + string.Concat(d.Select(n => $"<scan:DiscreteResolution><scan:XResolution>{n}</scan:XResolution><scan:YResolution>{n}</scan:YResolution></scan:DiscreteResolution>")) + "</scan:DiscreteResolutions></scan:SupportedResolutions></scan:SettingProfile></scan:SettingProfiles>";
            return Xml($"<scan:ScannerCapabilities {ns}><pwg:Version>2.63</pwg:Version><pwg:MakeAndModel>{Model}</pwg:MakeAndModel><scan:UUID>{Uuid}</scan:UUID><scan:Platen><scan:PlatenInputCaps>{caps}{Res(100, 200, 400)}</scan:PlatenInputCaps></scan:Platen><scan:Adf><scan:AdfSimplexInputCaps>{caps}{Res(200, 400)}</scan:AdfSimplexInputCaps><scan:AdfDuplexInputCaps>{caps}{Res(200)}</scan:AdfDuplexInputCaps><scan:FeederCapacity>50</scan:FeederCapacity></scan:Adf></scan:ScannerCapabilities>");
        }
        if (path.EndsWith("ScannerStatus")) return Xml($"<scan:ScannerStatus {ns}><pwg:State>Idle</pwg:State><scan:AdfState>ScannerAdfLoaded</scan:AdfState></scan:ScannerStatus>");
        if (verb == "POST")
        {
            var x = Encoding.UTF8.GetString(body);
            lock (Scans) { Scans.Add(x); if (Folder != null) File.WriteAllText(Path.Combine(Folder, $"scan-{Scans.Count}.xml"), x); }
            left = x.Contains("Feeder") ? x.Contains("Duplex>true") ? Pages : Pages / 2 : 1;
            return (201, "text/plain", [], $"Location: http://autre-nom.local:8080/eSCL/ScanJobs/{Scans.Count}\r\n");
        }
        if (path.EndsWith("NextDocument") && left > 0) { left--; return (200, "image/jpeg", Page, ""); }
        return (verb == "DELETE" ? 200 : 404, "text/plain", [], "");
    }

    /// <summary>Le trio d'essai.</summary>
    public static List<FakePrinter> Trio(byte[] page, string? folder = null) =>
    [
        new() { Host = "127.0.0.2", Kind = "laser", Model = "Essai Laser N100", Uuid = "00000000-0000-0000-0000-0000000000a2", Page = page, Folder = folder },
        new() { Host = "127.0.0.3", Kind = "multi", Model = "Essai Multi C300", Uuid = "00000000-0000-0000-0000-0000000000a3", Page = page, Folder = folder },
        new() { Host = "127.0.0.4", Kind = "airprint", Model = "Essai AirPrint", Uuid = "00000000-0000-0000-0000-0000000000a4", Page = page, Folder = folder }
    ];
}

/// <summary>Faux serveur web, sans réseau.</summary>
public class FakeWeb(Func<string, (int Code, byte[] Body)> answer) : System.Net.Http.HttpMessageHandler
{
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage q, CancellationToken stop)
    {
        var (code, body) = answer(q.RequestUri!.ToString());
        return Task.FromResult(new System.Net.Http.HttpResponseMessage((HttpStatusCode)code) { Content = new System.Net.Http.ByteArrayContent(body) });
    }
}
public class Now(Action<int> f) : IProgress<int> { public void Report(int v) => f(v); }
