using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace PipouScan;

/// <summary>
/// Le logiciel est son propre installateur, sans droits administrateur.
/// Tout tient dans un dossier, propre à chaque compte Windows : le programme, et « Donnees » pour les réglages et les fichiers sensibles.
/// Les documents scannés restent dans le dossier choisi par l'utilisateur et ne sont jamais touchés ici.
/// </summary>
public static class Installer
{
    const string Name = "PipouScan", Publisher = "Shyria";

    /// <summary>Essais : tout est placé dans ce dossier, et le registre dans une clé à part.</summary>
    public static readonly string? TestRoot = Environment.GetEnvironmentVariable("PIPOUSCAN_ESSAI_RACINE") is { Length: > 0 } t ? Path.GetFullPath(t) : null;

    static string ListKey => TestRoot is null ? @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PipouScan" : @"Software\PipouScanEssai\Uninstall";
    static string RunKey => TestRoot is null ? @"Software\Microsoft\Windows\CurrentVersion\Run" : @"Software\PipouScanEssai\Run";
    static string Place(Environment.SpecialFolder f) => TestRoot is null ? Environment.GetFolderPath(f) : Path.Combine(TestRoot, f.ToString());

    public static string Dir => Path.Combine(Place(Environment.SpecialFolder.LocalApplicationData), "Programs", Name);
    public static string InstalledExe => Path.Combine(Dir, Name + ".exe");
    static string Data => Path.Combine(Dir, "Donnees");
    /// <summary>Emplacement d'avant la version 2.2, encore utilisé sans installation.</summary>
    static string OldData => Path.Combine(Place(Environment.SpecialFolder.LocalApplicationData), Name);
    static string[] Shortcuts => [Path.Combine(Place(Environment.SpecialFolder.Programs), Name + ".lnk"), Path.Combine(Place(Environment.SpecialFolder.DesktopDirectory), Name + ".lnk")];
    static string Exe => Environment.ProcessPath!;

    public static bool IsInstalled => Same(Exe, InstalledExe);
    /// <summary>Une mise à jour téléchargée, ouverte depuis le dossier d'installation, utilise les mêmes données.</summary>
    public static string DataDir => Path.GetFullPath(Exe).StartsWith(Dir + @"\", StringComparison.OrdinalIgnoreCase) ? Data : OldData;
    public static string UpdateDir => Path.Combine(DataDir, "MiseAJour");
    public static Version Current { get; } = VersionOf(Environment.ProcessPath!) ?? new(0, 0, 0);
    public static Version? InstalledVersion => VersionOf(InstalledExe);

    static bool Same(string a, string b) => Path.GetFullPath(a).Equals(Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    static bool Disk(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    /// <summary>Version de ce logiciel, ou null pour un fichier absent, incomplet ou étranger.</summary>
    static Version? VersionOf(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return null;
            var v = FileVersionInfo.GetVersionInfo(exe);
            return v.ProductName == Name && v.CompanyName == Publisher ? new(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart) : null;
        }
        catch (Exception e) when (Disk(e)) { return null; }
    }

    // ---------- Installation ----------
    /// <summary>Installe ou met à jour. Null si tout va bien, sinon l'explication à afficher.</summary>
    public static string? Install()
    {
        if (IsInstalled) return null;
        bool fresh = InstalledVersion == null;
        if (!CloseRunning()) return "PipouScan est encore ouvert. Enregistre ton travail, puis quitte-le par un clic droit sur son icône près de l'horloge.";
        try
        {
            Put();
            Migrate();
        }
        catch (Exception e) when (Disk(e)) { return "Copie impossible : " + e.Message; }
        var icon = WriteIcon(Chosen());
        // En mise à jour, un raccourci supprimé par l'utilisateur n'est pas recréé.
        foreach (var link in Shortcuts.Where(l => fresh || File.Exists(l))) Shortcut(link, icon);
        Register();
        return null;
    }

    /// <summary>Met ce fichier à la place du logiciel installé. En cas d'échec, l'ancien est remis.</summary>
    static void Put()
    {
        Directory.CreateDirectory(Dir);
        var next = Path.Combine(Dir, Name + ".nouveau.exe");
        // Copie du contenu seul : la marque « vient d'Internet » ne suit pas.
        using (var from = new FileStream(Exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var to = File.Create(next)) from.CopyTo(to);
        if (VersionOf(next) is null) { File.Delete(next); throw new IOException("le fichier est incomplet, télécharge-le à nouveau."); }
        string? old = null;
        if (File.Exists(InstalledExe)) File.Move(InstalledExe, old = Path.Combine(Dir, $"{Name}.{DateTime.UtcNow.Ticks}.ancien.exe"));
        try { File.Move(next, InstalledExe); }
        catch { if (old != null) File.Move(old, InstalledExe); throw; }
        if (old != null) try { File.Delete(old); } catch (Exception e) when (Disk(e)) { }
    }

    static readonly string[] Files = ["reglages.json", "textes.dat", "textes.json", "journal.txt"];

    /// <summary>Reprend les réglages de l'ancien emplacement, puis l'efface pour ne pas laisser de copie.</summary>
    static void Migrate()
    {
        Directory.CreateDirectory(Data);
        if (!Directory.Exists(OldData) || File.Exists(Path.Combine(Data, Files[0]))) return;
        var found = Files.Where(f => File.Exists(Path.Combine(OldData, f))).ToList();
        foreach (var f in found) File.Copy(Path.Combine(OldData, f), Path.Combine(Data, f), true);
        Wipe(OldData);
    }

    /// <summary>N'efface que ce que PipouScan a créé, jamais un fichier inconnu.</summary>
    static void Wipe(string data)
    {
        foreach (var f in Files.SelectMany(f => new[] { f, f + ".tmp" })) try { File.Delete(Path.Combine(data, f)); } catch (Exception e) when (Disk(e)) { }
        foreach (var d in new[] { "WebView2", "Temporaire", "MiseAJour" }) try { Directory.Delete(Path.Combine(data, d), true); } catch (Exception e) when (Disk(e)) { }
        try { Directory.Delete(data); } catch (Exception e) when (Disk(e)) { }
    }

    // ---------- Icône ----------
    /// <summary>Icône intégrée au programme. Un choix inconnu donne celle à fond noir.</summary>
    public static string IconFile(string choice) => choice switch { "Blanc" => "icone-blanc.ico", "Sans fond" => "icone-sans.ico", _ => "pipouscan.ico" };
    public static Uri IconUri(string choice) => new("pack://application:,,,/" + IconFile(choice));

    /// <summary>Choix déjà fait, lu dans les réglages du logiciel installé : ce fichier-ci peut être ailleurs.</summary>
    static string Chosen()
    {
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(Data, Files[0])));
            return d.RootElement.GetProperty("Icon").GetString() ?? "";
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException || Disk(e)) { return ""; }
    }

    /// <summary>Change l'icône des raccourcis encore présents. Sans installation, il n'y en a pas.</summary>
    public static void SetIcon(string choice)
    {
        if (!IsInstalled) return;
        var icon = WriteIcon(choice);
        foreach (var link in Shortcuts.Where(File.Exists)) Shortcut(link, icon);
    }

    /// <summary>Windows garde en mémoire l'icône d'un .exe remplacé : le nom de ce fichier change donc avec le logo.</summary>
    static string WriteIcon(string choice)
    {
        try
        {
            using var s = Application.GetResourceStream(IconUri(choice)).Stream;
            var m = new MemoryStream();
            s.CopyTo(m);
            var file = Path.Combine(Dir, $"logo-{Convert.ToHexString(SHA256.HashData(m.ToArray()))[..8]}.ico");
            if (!File.Exists(file) || new FileInfo(file).Length != m.Length) File.WriteAllBytes(file, m.ToArray());
            return file;
        }
        catch (Exception e) when (Disk(e)) { return InstalledExe; }
    }

    static dynamic Open(string link) => ((dynamic)Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!).CreateShortcut(link);
    static bool Ours(dynamic link) => (string)link.TargetPath is { Length: > 0 } t && Same(t, InstalledExe);

    static void Shortcut(string path, string icon)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var link = Open(path);
            // Un raccourci du même nom a pu être fait vers l'exe d'origine : il mène désormais au logiciel installé.
            if (File.Exists(path) && !Ours(link) && !((string)link.TargetPath).EndsWith(@"\PipouScan.exe", StringComparison.OrdinalIgnoreCase)) return;
            link.TargetPath = InstalledExe;
            link.WorkingDirectory = Dir;
            link.IconLocation = icon + ",0";
            link.Description = "Scanner, imprimer et copier";
            link.Save();
            SHChangeNotify(0x2000, 0x1005, path, 0);
        }
        catch (Exception e) when (e is COMException or ArgumentException || Disk(e)) { Log.Write(e); }
    }

    /// <summary>Inscrit le logiciel dans Paramètres Windows, Applications installées.</summary>
    static void Register()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(ListKey);
            k.SetValue("DisplayName", Name);
            k.SetValue("DisplayVersion", InstalledVersion?.ToString() ?? "");
            k.SetValue("Publisher", Publisher);
            k.SetValue("DisplayIcon", InstalledExe);
            k.SetValue("InstallLocation", Dir);
            k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
            k.SetValue("QuietUninstallString", $"\"{InstalledExe}\" --uninstall --quiet");
            k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            // Le lancement avec Windows, s'il était activé, suit le logiciel installé.
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (run?.GetValue(Name) != null) run.SetValue(Name, $"\"{InstalledExe}\" --tray");
        }
        catch (Exception e) when (Disk(e)) { Log.Write(e); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern void SHChangeNotify(int change, uint flags, string? path, nint other);

    // ---------- Lancement ----------
    /// <summary>Lancement avec Windows, seulement si l'utilisateur le demande.</summary>
    public static bool Startup
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(Name) != null; }
        set { using var k = Registry.CurrentUser.CreateSubKey(RunKey); if (value) k.SetValue(Name, $"\"{Exe}\" --tray"); else k.DeleteValue(Name, false); }
    }

    public static bool Launch(IEnumerable<string> args)
    {
        try
        {
            var start = new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = Dir };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            return p != null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception || Disk(e)) { return false; }
    }

    static readonly string Suffix = Environment.GetEnvironmentVariable("PIPOUSCAN_INVISIBLE") == "1" ? ".essai" : "";
    public static string MutexName => "PipouScan.instance" + Suffix;
    public static string ShowName => "PipouScan.show" + Suffix;
    public static string QuitName => "PipouScan.quit" + Suffix;

    /// <summary>Demande au logiciel ouvert de se fermer. Il refuse s'il reste du travail non enregistré.</summary>
    static bool CloseRunning()
    {
        for (int i = 0; i < 80; i++)
        {
            if (!Mutex.TryOpenExisting(MutexName, out var m)) return true;
            m.Dispose();
            if (i == 0 && EventWaitHandle.TryOpenExisting(QuitName, out var q)) using (q) q.Set();
            Thread.Sleep(100);
        }
        return false;
    }

    /// <summary>À chaque démarrage : efface les restes d'une mise à jour ou d'un arrêt brutal.</summary>
    public static void Tidy()
    {
        if (IsInstalled)
            foreach (var f in Directory.GetFiles(Dir, Name + ".*.exe")) try { File.Delete(f); } catch (Exception e) when (Disk(e)) { }
        // Le fichier d'une mise à jour, qui finit peut-être de se fermer.
        if (Directory.Exists(UpdateDir)) _ = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++) { try { Directory.Delete(UpdateDir, true); return; } catch (Exception e) when (Disk(e)) { await Task.Delay(1000); } }
        });
        // Avant la 2.2, les pages en cours étaient dans le dossier temporaire de Windows.
        if (TestRoot is null)
            foreach (var d in Directory.GetDirectories(Path.GetTempPath(), Name + "-*"))
                if (int.TryParse(Path.GetFileName(d)[(Name.Length + 1)..], out int id) && !Alive(id)) try { Directory.Delete(d, true); } catch (Exception e) when (Disk(e)) { }
    }
    static bool Alive(int id) { try { using var p = Process.GetProcessById(id); return p.ProcessName == Name; } catch (ArgumentException) { return false; } }

    // ---------- Désinstallation ----------
    public static int Uninstall(bool quiet)
    {
        if (!IsInstalled) return 1;
        if (!quiet && MessageBox.Show("Désinstaller PipouScan ?\n\nTes imprimantes, tes réglages et tes raccourcis de scan seront effacés. Tes documents scannés sont gardés.", Name, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return 1;
        if (!CloseRunning())
        {
            if (!quiet) MessageBox.Show("PipouScan est encore ouvert avec un travail en cours. Termine-le, puis recommence.", Name, MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
        foreach (var link in Shortcuts)
            try { if (File.Exists(link) && Ours(Open(link))) File.Delete(link); } catch (Exception e) when (e is COMException || Disk(e)) { }
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
            if (run?.GetValue(Name) is string cmd && cmd.Contains(InstalledExe, StringComparison.OrdinalIgnoreCase)) run.DeleteValue(Name, false);
        Registry.CurrentUser.DeleteSubKeyTree(ListKey, false);
        Wipe(Data);

        // Ce programme est encore ouvert : Windows efface nos fichiers juste après, puis les dossiers s'ils sont vides.
        string sys = Environment.SystemDirectory, wait = $"\"{Path.Combine(sys, "ping.exe")}\" -n 3 127.0.0.1 >nul";
        string erase = $"del /f /q \"{InstalledExe}\" \"{Path.Combine(Dir, Name + ".*.exe")}\" \"{Path.Combine(Dir, "logo-*.ico")}\" & rd /s /q \"{Path.Combine(Data, "WebView2")}\" & rd \"{Data}\" & rd \"{Dir}\"";
        Process.Start(new ProcessStartInfo(Path.Combine(sys, "cmd.exe"), $"/d /c \"{wait} & {erase} & {wait} & {erase}\"") { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = sys })?.Dispose();
        if (!quiet) MessageBox.Show("PipouScan est désinstallé.", Name, MessageBoxButton.OK, MessageBoxImage.Information);
        return 0;
    }
}
