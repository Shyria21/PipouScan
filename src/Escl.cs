using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace PipouScan;

public record ScanRequest(bool Feeder, string Color, int Dpi, string Kind, int W, int H, bool Duplex = false)
{
    // Tailles en 1/300 de pouce, l'unité d'eSCL.
    public static readonly Dictionary<string, (int W, int H)> Sizes = new()
    {
        ["A4"] = (2480, 3508), ["A5"] = (1748, 2480), ["Letter"] = (2550, 3300), ["Legal"] = (2550, 4200),
        ["10 × 15 cm"] = (1200, 1800), ["13 × 18 cm"] = (1500, 2100), ["Carte"] = (1080, 760)
    };
}

/// <summary>Pilote le scanner par eSCL, le protocole ouvert d'AirScan et Mopria.</summary>
public class EsclClient(string host, Caps? known = null)
{
    readonly Caps caps = known ?? new();
    static readonly HttpClient http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(4), AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromMinutes(6) };
    string Root => caps.EsclPort == 80 ? $"http://{host}" : $"http://{host}:{caps.EsclPort}";
    string Base => $"{Root}/eSCL";

    /// <summary>Lit les capacités du scanner. Sure = false quand l'absence de réponse peut être passagère.</summary>
    public static async Task<(XDocument? Doc, int Port, bool Sure)> Describe(string host, CancellationToken ct = default)
    {
        bool sure = true;
        foreach (int port in new[] { 80, 8080 })
        {
            try
            {
                using var c = CancellationTokenSource.CreateLinkedTokenSource(ct);
                c.CancelAfter(6000);
                using var r = await http.GetAsync($"http://{host}:{port}/eSCL/ScannerCapabilities", c.Token);
                if (r.IsSuccessStatusCode)
                {
                    var x = XDocument.Parse(await r.Content.ReadAsStringAsync(c.Token));
                    if (x.Root?.Name.LocalName == "ScannerCapabilities") return (x, port, true);
                }
                else if ((int)r.StatusCode >= 500) sure = false;
            }
            catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConnectionError) { if (e.InnerException is not System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }) sure = false; }
            catch (Exception e) when (e is not UserError) { if (port == 80) sure = false; }
        }
        return (null, 0, sure);
    }

    public async Task<(string State, string Adf)> Status(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(8000);
        var x = XDocument.Parse(await http.GetStringAsync($"{Base}/ScannerStatus", cts.Token));
        string V(string n) => x.Descendants().FirstOrDefault(e => e.Name.LocalName == n)?.Value ?? "";
        return (V("State"), V("AdfState"));
    }

    /// <summary>Scanne et appelle <paramref name="onPage"/> avec chaque page JPEG reçue.</summary>
    public async Task Scan(ScanRequest r, Func<byte[], Task> onPage, CancellationToken ct)
    {
        if (!caps.Scan) throw new UserError("Cette imprimante n'a pas de scanner utilisable.");
        if (r.Feeder ? !caps.Feeder : !caps.Platen) throw new UserError(r.Feeder ? "Cette imprimante n'a pas de chargeur. Utilise la vitre." : "Cette imprimante n'a pas de vitre. Utilise le chargeur.");
        var adf = (await Status(ct)).Adf;
        var max = r.Feeder ? caps.FeederMaxSize : caps.PlatenMax;
        string intent = r.Kind == "Photo" ? "Photo" : r.Kind == "Texte" ? "Document" : "TextAndGraphic";
        if (r.Feeder)
        {
            if (adf.Contains("Jam")) throw new UserError("Une feuille est coincée dans le chargeur. Retire-la puis relance.");
            if (adf.Contains("Empty")) throw new UserError("Le chargeur est vide. Pose tes feuilles dedans puis relance.");
        }
        string xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <scan:ScanSettings xmlns:pwg="http://www.pwg.org/schemas/2010/12/sm" xmlns:scan="http://schemas.hp.com/imaging/escl/2011/05/03">
            <pwg:Version>{caps.EsclVersion}</pwg:Version>
            {(caps.Intents.Contains(intent) ? $"<scan:Intent>{intent}</scan:Intent>" : "")}
            <pwg:ScanRegions><pwg:ScanRegion>
            <pwg:ContentRegionUnits>escl:ThreeHundredthsOfInches</pwg:ContentRegionUnits>
            <pwg:Height>{Math.Min(r.H, max[1])}</pwg:Height><pwg:Width>{Math.Min(r.W, max[0])}</pwg:Width>
            <pwg:XOffset>0</pwg:XOffset><pwg:YOffset>0</pwg:YOffset>
            </pwg:ScanRegion></pwg:ScanRegions>
            <pwg:InputSource>{(r.Feeder ? "Feeder" : "Platen")}</pwg:InputSource>
            <scan:ColorMode>{(r.Color == "Couleur" ? "RGB24" : "Grayscale8")}</scan:ColorMode>
            <scan:XResolution>{r.Dpi}</scan:XResolution><scan:YResolution>{r.Dpi}</scan:YResolution>
            <pwg:DocumentFormat>image/jpeg</pwg:DocumentFormat>{(caps.FormatExt ? "<scan:DocumentFormatExt>image/jpeg</scan:DocumentFormatExt>" : "")}{(r.Feeder && caps.FeederDuplex ? $"<scan:Duplex>{(r.Duplex ? "true" : "false")}</scan:Duplex>" : "")}
            </scan:ScanSettings>
            """;
        // Juste après un scan, le chariot revient à sa place : le scanner répond « occupé » quelques secondes.
        HttpResponseMessage post;
        for (int i = 0; ; i++)
        {
            post = await http.PostAsync($"{Base}/ScanJobs", new StringContent(xml, Encoding.UTF8, "text/xml"), ct);
            if (post.StatusCode is not (HttpStatusCode.ServiceUnavailable or HttpStatusCode.Conflict) || i >= 20) break;
            post.Dispose();
            await Task.Delay(1000, ct);
        }
        using var _post = post;
        if (post.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.Conflict)
            throw new UserError("Le scanner est occupé ou son capot est ouvert. Réessaie dans un instant.");
        if (post.StatusCode != HttpStatusCode.Created || post.Headers.Location == null)
            throw new UserError($"Le scanner a refusé ces réglages (code {(int)post.StatusCode}).");
        // L'imprimante peut annoncer un nom .local : on ne garde que le chemin.
        var loc = post.Headers.Location;
        string job = $"{Root}{(loc.IsAbsoluteUri ? loc.AbsolutePath : loc.OriginalString)}".TrimEnd('/');
        int busy = 0;
        try
        {
            while (true)
            {
                using var res = await http.GetAsync($"{job}/NextDocument", ct);
                if (res.StatusCode == HttpStatusCode.OK)
                {
                    busy = 0;
                    await onPage(await res.Content.ReadAsByteArrayAsync(ct));
                    if (!r.Feeder)
                    {
                        // Demander la page suivante, qui n'existe pas, clôt le travail côté scanner.
                        try { using var c = CancellationTokenSource.CreateLinkedTokenSource(ct); c.CancelAfter(5000); using var end = await http.GetAsync($"{job}/NextDocument", HttpCompletionOption.ResponseHeadersRead, c.Token); }
                        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
                        return;
                    }
                }
                else if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) break;
                else if (res.StatusCode == HttpStatusCode.ServiceUnavailable && busy++ < 90) await Task.Delay(1000, ct);
                else throw new UserError($"Le scan s'est interrompu (code {(int)res.StatusCode}).");
            }
            if (r.Feeder && (await Status(ct)).Adf.Contains("Jam"))
                throw new UserError("Une feuille s'est coincée dans le chargeur. Les pages déjà lues sont conservées.");
        }
        catch
        {
            // Libère le scanner, même si l'utilisateur a annulé.
            try { using var c = new CancellationTokenSource(4000); using var _ = await http.DeleteAsync(job, c.Token); } catch { }
            throw;
        }
    }
}
