using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PipouScan;

/// <summary>Un scan complet lancé en un clic, enregistré dans un sous-dossier du dossier des scans.</summary>
public class Shortcut
{
    public string Name { get; set; } = "";
    public string Source { get; set; } = "vitre";
    public string Color { get; set; } = "Couleur";
    public int Dpi { get; set; } = 300;
    public string Kind { get; set; } = "Texte et photo";
    public string Fmt { get; set; } = "PDF avec texte";
    public string DocName { get; set; } = "";
    public string Folder { get; set; } = "";
    public bool Fix { get; set; } = true;
}

public class Config
{
    public List<Printer> Printers { get; set; } = [];
    public string PrinterId { get; set; } = "";
    /// <summary>L'imprimante utilisée en ce moment.</summary>
    [JsonIgnore] public Printer? Printer => Printers.FirstOrDefault(p => p.Id == PrinterId) ?? Printers.FirstOrDefault();
    /// <summary>Adresse unique d'avant la version 2.1, reprise au premier lancement.</summary>
    [JsonPropertyName("Host"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OldHost { get; set; }
    public string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PipouScan");
    public string Theme { get; set; } = "Système";
    /// <summary>Icône de Windows : Noir, Blanc ou Sans fond.</summary>
    public string Icon { get; set; } = "Noir";
    public string Template { get; set; } = "{date} {nom}";
    public bool Tray { get; set; } = true;
    public bool TrayTold { get; set; }
    /// <summary>Chercher les nouvelles versions sur GitHub.</summary>
    public bool Updates { get; set; } = true;
    /// <summary>Dernière version annoncée près de l'horloge : une seule bulle par version.</summary>
    public string UpdateTold { get; set; } = "";
    public List<Shortcut> Shortcuts { get; set; } =
    [
        new() { Name = "Facture vers PDF", DocName = "Facture", Folder = "Factures" },
        new() { Name = "Pile de papiers", Source = "chargeur", Color = "Gris", Dpi = 200, DocName = "Papiers", Folder = "Archives" },
        new() { Name = "Photo", Dpi = 600, Kind = "Photo", Fmt = "JPEG", DocName = "Photo", Folder = "Photos", Fix = false }
    ];

    /// <summary>PIPOUSCAN_DIR sert aux essais : les vrais réglages ne sont alors ni lus ni modifiés.</summary>
    public static readonly string Dir = Environment.GetEnvironmentVariable("PIPOUSCAN_DIR") is { Length: > 0 } d ? d : Installer.DataDir;
    static string FilePath => Path.Combine(Dir, "reglages.json");
    public static Config Load()
    {
        // Les listes par défaut sont remplacées, pas complétées, par celles du fichier.
        Config c;
        try { c = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath)) ?? new(); } catch { c = new(); }
        if (c.Printers.Count == 0 && !string.IsNullOrEmpty(c.OldHost)) c.Printers.Add(new() { Host = c.OldHost });
        c.OldHost = null;
        return c;
    }
    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(FilePath + ".tmp", FilePath, true);
    }
}

public static class Log
{
    public static void Write(object o)
    {
        try
        {
            Directory.CreateDirectory(Config.Dir);
            var f = Path.Combine(Config.Dir, "journal.txt");
            if (File.Exists(f) && new FileInfo(f).Length > 1_000_000) File.Delete(f);
            File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {o}\n");
        }
        catch { }
    }
}
