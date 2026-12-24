using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace PipouScan;

/// <summary>Erreur dont le message est destiné à l'utilisateur.</summary>
public class UserError(string message) : Exception(message);

/// <summary>Écrit les attributs d'une requête IPP (RFC 8010).</summary>
public class IppWriter
{
    readonly MemoryStream s = new();
    public byte[] ToArray() => s.ToArray();
    void U16(int v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    static byte[] I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); return b; }
    public IppWriter Header(int op, int id) { s.Write([2, 0]); U16(op); s.Write(I32(id)); return this; }
    public IppWriter Tag(byte t) { s.WriteByte(t); return this; }
    public IppWriter Raw(byte tag, string name, byte[] v)
    {
        var n = Encoding.UTF8.GetBytes(name);
        s.WriteByte(tag); U16(n.Length); s.Write(n); U16(v.Length); s.Write(v);
        return this;
    }
    public IppWriter Str(byte tag, string name, string v) => Raw(tag, name, Encoding.UTF8.GetBytes(v));
    public IppWriter Keyword(string name, params string[] v)
    {
        for (int i = 0; i < v.Length; i++) Str(0x44, i == 0 ? name : "", v[i]);
        return this;
    }
    public IppWriter Int(string name, int v) => Raw(0x21, name, I32(v));
    public IppWriter Enum(string name, int v) => Raw(0x23, name, I32(v));
    public IppWriter Resolution(string name, int dpi) => Raw(0x32, name, [.. I32(dpi), .. I32(dpi), 3]);
    // Dans une collection, chaque membre est un nom (0x4a) suivi d'une valeur sans nom.
    public IppWriter Begin(string name) => Raw(0x34, name, []);
    public IppWriter End() => Raw(0x37, "", []);
    public IppWriter Member(string name) => Str(0x4a, "", name);
}

public class IppReply
{
    public int Status;
    public List<(byte Group, Dictionary<string, List<object>> Attrs)> Groups = [];
    public IEnumerable<Dictionary<string, List<object>>> Of(byte g) => Groups.Where(x => x.Group == g).Select(x => x.Attrs);

    public static IppReply Parse(byte[] d)
    {
        if (d.Length < 9) throw new UserError("L'imprimante a renvoyé une réponse incompréhensible.");
        var r = new IppReply { Status = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(2)) };
        int i = 8, depth = 0; string name = "";
        Dictionary<string, List<object>>? cur = null;
        while (i < d.Length)
        {
            byte t = d[i++];
            if (t == 3) break;
            if (t < 0x10) { cur = []; r.Groups.Add((t, cur)); continue; }
            int l = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i)); i += 2;
            string n = Encoding.UTF8.GetString(d, i, l); i += l;
            l = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i)); i += 2;
            var v = d.AsSpan(i, l); i += l;
            if (t == 0x34) { if (n != "") name = n; depth++; continue; }
            if (t == 0x37) { depth--; continue; }
            if (depth > 0) continue; // le contenu des collections n'est pas utile ici
            if (n != "") name = n;
            object o = t switch
            {
                0x21 or 0x23 when l == 4 => BinaryPrimitives.ReadInt32BigEndian(v),
                0x22 when l == 1 => v[0] != 0,
                0x33 when l == 8 => (BinaryPrimitives.ReadInt32BigEndian(v), BinaryPrimitives.ReadInt32BigEndian(v[4..])),
                // Résolution, ramenée en points par pouce (4 = points par centimètre).
                0x32 when l == 9 => v[8] == 4 ? (int)Math.Round(BinaryPrimitives.ReadInt32BigEndian(v) * 2.54) : BinaryPrimitives.ReadInt32BigEndian(v),
                _ => Encoding.UTF8.GetString(v)
            };
            if (cur == null) continue;
            if (!cur.TryGetValue(name, out var list)) cur[name] = list = [];
            list.Add(o);
        }
        return r;
    }
}

public record PrintJobInfo(int Id, string Name, int State, string Label);

public class IppClient(string host)
{
    static readonly HttpClient http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(4), UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    static int nextId = 1;

    IppWriter Op(int op) => new IppWriter().Header(op, Interlocked.Increment(ref nextId)).Tag(1)
        .Str(0x47, "attributes-charset", "utf-8").Str(0x48, "attributes-natural-language", "fr")
        .Str(0x45, "printer-uri", $"ipp://{host}/ipp/print");

    async Task<IppReply> Send(IppWriter w, Stream? doc, TimeSpan timeout, CancellationToken ct = default)
    {
        w.Tag(3);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        Stream body = new MemoryStream(w.ToArray());
        if (doc != null) body = new JoinStream(body, doc);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:631/ipp/print") { Content = new StreamContent(body, 1 << 16) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        req.Content.Headers.ContentLength = body.Length;
        req.Headers.ExpectContinue = false;
        using var res = await http.SendAsync(req, cts.Token);
        res.EnsureSuccessStatusCode();
        return IppReply.Parse(await res.Content.ReadAsByteArrayAsync(cts.Token));
    }

    public async Task<Dictionary<string, List<object>>> Attributes(CancellationToken ct = default)
    {
        var w = Op(0x000B).Keyword("requested-attributes", "printer-make-and-model", "printer-state", "printer-state-reasons",
            "marker-names", "marker-levels", "media-ready", "printer-uuid");
        return await First(w, ct);
    }

    /// <summary>Tout ce que l'imprimante annonce savoir faire.</summary>
    public Task<Dictionary<string, List<object>>> Describe(CancellationToken ct = default) => First(Op(0x000B).Keyword("requested-attributes",
        "printer-make-and-model", "printer-uuid", "document-format-supported", "color-supported", "sides-supported", "copies-supported",
        "media-supported", "media-type-supported", "media-top-margin-supported", "media-bottom-margin-supported", "media-left-margin-supported", "media-right-margin-supported",
        "print-quality-supported", "print-scaling-supported", "print-content-optimize-supported",
        "pwg-raster-document-type-supported", "pwg-raster-document-resolution-supported", "pwg-raster-document-sheet-back"), ct);

    async Task<Dictionary<string, List<object>>> First(IppWriter w, CancellationToken ct)
    {
        var r = await Send(w, null, TimeSpan.FromSeconds(8), ct);
        return r.Of(4).FirstOrDefault() ?? throw new UserError("L'imprimante n'a pas donné son état.");
    }

    IppWriter JobWriter(int op, PrintOptions o)
    {
        var size = PrintOptions.Sizes[o.Size];
        var c = o.Caps;
        var w = Op(op).Str(0x42, "requesting-user-name", "PipouScan").Str(0x42, "job-name", o.JobName)
            .Str(0x49, "document-format", "image/pwg-raster").Tag(2)
            .Int("copies", o.Copies).Keyword("sides", o.IppSides).Keyword("print-color-mode", o.Mono ? "monochrome" : "color");
        // On n'envoie que les réglages que ce modèle dit comprendre.
        if (c.Quality.Contains(o.IppQuality)) w.Enum("print-quality", o.IppQuality);
        if (c.Optimize.Contains(o.IppOptimize)) w.Keyword("print-content-optimize", o.IppOptimize);
        if (c.ScaleNone) w.Keyword("print-scaling", "none");
        w.Begin("media-col").Member("media-size").Begin("")
            .Member("x-dimension").Int("", size.W).Member("y-dimension").Int("", size.H).End();
        var sides = new[] { "top", "bottom", "left", "right" };
        for (int i = 0; i < 4; i++) w.Member($"media-{sides[i]}-margin").Int("", o.Borderless ? 0 : c.Margins[i]);
        if (c.MediaType) w.Member("media-type").Keyword("", PrintOptions.Medias[o.Media]);
        return w.End();
    }

    /// <summary>Demande à l'imprimante si elle accepterait ce travail, sans rien imprimer.</summary>
    public async Task<int> Validate(PrintOptions o) => (await Send(JobWriter(4, o), null, TimeSpan.FromSeconds(10))).Status;

    public async Task<int> Print(PrintOptions o, Stream raster)
    {
        Check(await Validate(o));
        var r = await Send(JobWriter(2, o), raster, TimeSpan.FromMinutes(20));
        Check(r.Status);
        return r.Of(2).FirstOrDefault()?.TryGetValue("job-id", out var id) == true ? (int)id[0] : 0;
    }

    static void Check(int s)
    {
        if (s < 0x100) return;
        throw new UserError(s switch
        {
            0x0507 => "L'imprimante est occupée. Réessaie dans un instant.",
            0x0506 => "L'imprimante refuse les travaux pour le moment. Regarde son écran.",
            0x040B => "L'imprimante n'accepte pas cette combinaison de papier, format et recto verso.",
            0x0401 or 0x0402 or 0x0403 => "L'imprimante refuse l'accès. Vérifie ses réglages de sécurité.",
            _ => $"L'imprimante a refusé l'impression (code {s:X4})."
        });
    }

    public async Task<List<PrintJobInfo>> Jobs()
    {
        var r = await Send(Op(0x000A).Str(0x42, "requesting-user-name", "PipouScan")
            .Keyword("requested-attributes", "job-id", "job-name", "job-state").Keyword("which-jobs", "not-completed"), null, TimeSpan.FromSeconds(8));
        return r.Of(2).Where(a => a.ContainsKey("job-id")).Select(a =>
        {
            int st = a.TryGetValue("job-state", out var s) ? (int)s[0] : 3;
            return new PrintJobInfo((int)a["job-id"][0], a.TryGetValue("job-name", out var n) ? $"{n[0]}" : "Impression", st,
                st switch { 3 => "En attente", 4 => "Suspendu", 5 => "Impression en cours", 6 => "Arrêté, regarde l'imprimante", _ => "Terminé" });
        }).ToList();
    }

    public async Task Cancel(int id)
    {
        var r = await Send(Op(8).Int("job-id", id).Str(0x42, "requesting-user-name", "PipouScan"), null, TimeSpan.FromSeconds(8));
        if (r.Status >= 0x100) throw new UserError("Ce travail ne peut plus être annulé.");
    }

    /// <summary>Met bout à bout l'en-tête IPP et le document.</summary>
    class JoinStream(Stream a, Stream b) : Stream
    {
        public override int Read(byte[] buf, int off, int n) { int r = a.Read(buf, off, n); return r > 0 ? r : b.Read(buf, off, n); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buf, CancellationToken ct = default)
        { int r = await a.ReadAsync(buf, ct); return r > 0 ? r : await b.ReadAsync(buf, ct); }
        public override long Length => a.Length + b.Length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] x, int o, int c) => throw new NotSupportedException();
    }
}
