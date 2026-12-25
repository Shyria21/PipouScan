using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace PipouScan;

public record Release(Version Version, List<string> Notes, string Url, long Size, string Hash);

/// <summary>
/// Nouvelles versions publiées sur GitHub. La recherche ne lit que le numéro et les nouveautés ;
/// le fichier n'est téléchargé que si l'utilisateur le demande, puis vérifié avant d'être ouvert.
/// </summary>
public class Updater
{
    const string Repo = "Shyria21/PipouScan", Asset = "PipouScan.exe";
    public const string Page = "https://github.com/" + Repo + "/releases/latest";

    readonly HttpClient http;
    readonly string latest, prefix, folder;
    readonly Version current;
    public Release? Available { get; private set; }

    /// <param name="folder">Dossier où télécharger, effacé après la mise à jour.</param>
    /// <param name="test">Faux GitHub pour les essais, accepté seulement sur ce PC.</param>
    public Updater(Version current, string folder, string? test = null, HttpMessageHandler? handler = null)
    {
        this.current = current; this.folder = folder;
        bool local = Uri.TryCreate(test, UriKind.Absolute, out var u) && u.IsLoopback;
        latest = (local ? test!.TrimEnd('/') : "https://api.github.com") + $"/repos/{Repo}/releases/latest";
        prefix = (local ? test!.TrimEnd('/') : "https://github.com") + $"/{Repo}/releases/download/";
        http = handler == null ? new() : new(handler);
        http.Timeout = Timeout.InfiniteTimeSpan; // délais fixés demande par demande
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PipouScan");
    }

    string File_ => Path.Combine(folder, Asset);

    /// <summary>Vrai si une version plus récente existe. Lève une exception si GitHub ne répond pas ou répond mal.</summary>
    public async Task<bool> Check()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var a = await http.GetAsync(latest, limit.Token);
        if (a.StatusCode == HttpStatusCode.NotFound) { Available = null; return false; } // rien de publié
        a.EnsureSuccessStatusCode();
        using var d = JsonDocument.Parse(await a.Content.ReadAsStringAsync(limit.Token));
        var r = d.RootElement;
        if (!Version.TryParse(r.GetProperty("tag_name").GetString()?.TrimStart('v'), out var v) || v.Build < 0) throw new InvalidDataException("Numéro de version illisible.");
        if (v <= current) { Available = null; return false; }
        var f = r.GetProperty("assets").EnumerateArray().FirstOrDefault(x => x.GetProperty("name").GetString() == Asset);
        if (f.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("Fichier absent de la version " + v);
        var url = f.GetProperty("browser_download_url").GetString() ?? "";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Adresse de téléchargement inattendue.");
        var hash = f.TryGetProperty("digest", out var g) && g.GetString() is { } s && s.StartsWith("sha256:", StringComparison.Ordinal) ? s[7..] : throw new InvalidDataException("Empreinte du fichier absente.");
        var notes = (r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "").Split('\n').Select(x => x.Trim()).Where(x => x.StartsWith("- ") || x.StartsWith("* ")).Select(x => x[2..].Trim()).Take(12).ToList();
        Available = new(v, notes, url, f.GetProperty("size").GetInt64(), hash);
        return true;
    }

    /// <summary>Télécharge et vérifie la version trouvée. Renvoie le chemin du fichier, prêt à être ouvert.</summary>
    public async Task<string> Download(IProgress<int>? progress, CancellationToken stop)
    {
        var r = Available ?? throw new InvalidOperationException("Aucune mise à jour.");
        if (await Good(r)) return File_;
        Directory.CreateDirectory(folder);
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            limit.CancelAfter(TimeSpan.FromMinutes(30));
            using var a = await http.GetAsync(r.Url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            a.EnsureSuccessStatusCode();
            await using var from = await a.Content.ReadAsStreamAsync(limit.Token);
            await using var to = new FileStream(File_, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[1 << 17]; long total = 0; int n, last = -1;
            while ((n = await from.ReadAsync(buf, limit.Token)) > 0)
            {
                if ((total += n) > r.Size) break; // plus gros qu'annoncé : refusé par la vérification
                await to.WriteAsync(buf.AsMemory(0, n), limit.Token);
                int pct = (int)(total * 100 / r.Size);
                if (pct != last) progress?.Report(last = pct);
            }
        }
        if (await Good(r)) return File_;
        File.Delete(File_);
        throw new InvalidDataException("Le fichier téléchargé est abîmé.");
    }

    async Task<bool> Good(Release r)
    {
        if (!File.Exists(File_) || new FileInfo(File_).Length != r.Size) return false;
        await using var s = File.OpenRead(File_);
        return Convert.ToHexString(await SHA256.HashDataAsync(s)).Equals(r.Hash, StringComparison.OrdinalIgnoreCase);
    }
}
