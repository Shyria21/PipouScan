using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Forms = System.Windows.Forms;

namespace PipouScan;

public class Program : Application
{
    /// <summary>Mode d'essai : fenêtre hors écran, sans prise de focus, sans icône ni message. Demande un dossier de réglages séparé.</summary>
    public static readonly bool Hidden = Environment.GetEnvironmentVariable("PIPOUSCAN_INVISIBLE") == "1" && (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PIPOUSCAN_DIR")) || Installer.TestRoot != null);

    [STAThread]
    public static int Main(string[] args)
    {
        bool quiet = args.Contains("--quiet");
        if (args.Contains("--uninstall")) return Installer.Uninstall(quiet);
        var app = new Program { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (args.Contains("--install") && quiet)
        {
            var why = Installer.Install();
            // Mise à jour demandée depuis le logiciel : il est rouvert, même si elle a échoué.
            if (args.Contains("--ouvrir")) Installer.Launch([why == null ? "--maj-faite" : "--maj-ratee"]);
            return why == null ? 0 : Fail(why);
        }
        if (!Installer.IsInstalled && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PIPOUSCAN_DIR")))
        {
            var there = Installer.InstalledVersion;
            if (there != null && there >= Installer.Current) return Installer.Launch(args) ? 0 : 1;
            var w = new InstallWindow(there != null, () => Task.Factory.StartNew(Installer.Install, default, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            w.ShowDialog();
            if (w.Result == InstallWindow.Choice.Close) return 0;
            if (w.Result == InstallWindow.Choice.Done || there != null) return Installer.Launch([]) ? 0 : 1;
        }
        return Run(app, args);
    }
    static int Fail(string why) { Log.Write("Installation : " + why); return 1; }

    static int Run(Program app, string[] args)
    {
        using var one = new Mutex(true, Installer.MutexName, out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.ShowName);
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitName);
        if (!first) { show.Set(); return 0; } // déjà lancé : on demande à l'autre de s'afficher
        Installer.Tidy();
        app.DispatcherUnhandledException += (_, e) => { Log.Write(e.Exception); e.Handled = true; };
        var win = new MainWindow(Config.Load()) { Note = args.Contains("--maj-faite") ? "faite" : args.Contains("--maj-ratee") ? "ratee" : "" };
        var reg = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => app.Dispatcher.BeginInvoke(win.ShowFull), null, -1, false);
        var bye = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => app.Dispatcher.BeginInvoke(win.QuitIfIdle), null, -1, false);
        if (!args.Contains("--tray") || !win.Cfg.Tray) win.ShowFull();
        app.Run();
        reg.Unregister(null); bye.Unregister(null);
        return 0;
    }
}

public class MainWindow : Window
{
    public const string Origin = "https://pipouscan.example/";
    public Config Cfg { get; }
    public bool Mini { get; private set; }
    WebView2 web = new();
    readonly List<DateTime> restarts = [];
    Bridge? bridge;
    Forms.NotifyIcon? tray;
    bool quitting, aboutWanted;
    Rect normal;
    WindowState normalState;

    public MainWindow(Config cfg)
    {
        Cfg = cfg;
        Title = "PipouScan";
        Width = 1200; Height = Math.Min(780, SystemParameters.WorkArea.Height); MinWidth = 640; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0x2b, 0x25, 0x9c));
        Icon = BitmapFrame.Create(Installer.IconUri(cfg.Icon));
        Content = web;
        if (Program.Hidden) { WindowStartupLocation = WindowStartupLocation.Manual; ShowActivated = false; ShowInTaskbar = false; Offscreen(); }
        Loaded += async (_, _) => await Start();
        SyncTray();
        Dispatcher.BeginInvoke(WatchUpdates); // une fois la boucle de la fenêtre lancée, pour rester sur son thread
    }

    // ---- Nouvelles versions ----
    /// <summary>Résultat d'une mise à jour, à dire une fois à l'ouverture.</summary>
    public string Note { get; set; } = "";
    public Updater Upd { get; } = new(Installer.Current, Installer.UpdateDir, Program.Hidden ? Environment.GetEnvironmentVariable("PIPOUSCAN_MAJ_TEST") : null);

    async Task WatchUpdates()
    {
        await Task.Delay(Program.Hidden ? 1000 : 5000);
        while (true)
        {
            var wait = TimeSpan.FromHours(12);
            if (Cfg.Updates) try { await CheckUpdate(); } catch { wait = TimeSpan.FromMinutes(15); } // souvent pas encore de réseau : on réessaie sans déranger
            await Task.Delay(wait);
        }
    }

    public async Task<bool> CheckUpdate()
    {
        bool found = await Upd.Check();
        bridge?.TellUpdate();
        if (found && !IsVisible && tray != null && Cfg.UpdateTold != Upd.Available!.Version.ToString())
        {
            tray.ShowBalloonTip(8000, $"PipouScan {Upd.Available.Version} est disponible", "Clique ici pour voir les nouveautés et mettre à jour.", Forms.ToolTipIcon.None);
            Cfg.UpdateTold = Upd.Available.Version.ToString(); Cfg.Save();
        }
        return found;
    }

    const double Away = -20000;
    void Offscreen() { if (Program.Hidden) { Left = Away; Top = Away; } }
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Fenêtre d'outil non activable : absente d'Alt+Tab, elle ne prend jamais le clavier.
        if (Program.Hidden) { var h = new WindowInteropHelper(this).Handle; SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000080); }
    }
    MessageBoxResult Say(string text, MessageBoxButton b = MessageBoxButton.OK, MessageBoxImage i = MessageBoxImage.None)
    {
        if (Program.Hidden) { Log.Write("Message : " + text); return b == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK; }
        return MessageBox.Show(this, text, "PipouScan", b, i, b == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.OK);
    }

    /// <summary>Applique l'icône choisie à la fenêtre, près de l'horloge et aux raccourcis.</summary>
    public void SetIcon(string choice)
    {
        Cfg.Icon = choice is "Blanc" or "Sans fond" ? choice : "Noir";
        Icon = BitmapFrame.Create(Installer.IconUri(Cfg.Icon));
        if (tray != null) { var old = tray.Icon; tray.Icon = TrayIcon(); old?.Dispose(); }
        Installer.SetIcon(Cfg.Icon);
    }
    System.Drawing.Icon TrayIcon() { using var s = Application.GetResourceStream(Installer.IconUri(Cfg.Icon)).Stream; return new(s, Forms.SystemInformation.SmallIconSize); }

    // ---- Icône près de l'horloge ----
    public void SyncTray()
    {
        if (Program.Hidden || Cfg.Tray == (tray != null)) return;
        if (!Cfg.Tray) { tray!.Dispose(); tray = null; return; }
        tray = new Forms.NotifyIcon { Icon = TrayIcon(), Text = "PipouScan", Visible = true, ContextMenuStrip = new() };
        tray.ContextMenuStrip.Items.Add("Ouvrir PipouScan", null, (_, _) => ShowFull());
        tray.ContextMenuStrip.Items.Add("Ouvrir le Mini", null, (_, _) => ShowMini());
        tray.ContextMenuStrip.Items.Add(new Forms.ToolStripSeparator());
        tray.ContextMenuStrip.Items.Add("À propos", null, (_, _) => { ShowFull(); if (bridge != null) bridge.About(); else aboutWanted = true; });
        tray.ContextMenuStrip.Items.Add("Quitter", null, (_, _) => Quit());
        tray.BalloonTipClicked += (_, _) => ShowFull();
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) { if (Mini && IsVisible) Hide(); else ShowMini(); } };
    }

    public void ShowFull()
    {
        if (Mini)
        {
            Mini = false;
            Topmost = false; ShowInTaskbar = !Program.Hidden;
            WindowStyle = WindowStyle.SingleBorderWindow; ResizeMode = ResizeMode.CanResize;
            MinWidth = 640; MinHeight = 560;
            if (normal.Width > 0) { Left = normal.X; Top = normal.Y; Width = normal.Width; Height = normal.Height; }
            else { Width = 1200; Height = Math.Min(780, SystemParameters.WorkArea.Height); var a = SystemParameters.WorkArea; Left = a.X + (a.Width - Width) / 2; Top = a.Y + (a.Height - Height) / 2; }
            WindowState = normalState;
            bridge?.ModeChanged();
        }
        Offscreen();
        Show();
        if (Program.Hidden) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void ShowMini()
    {
        if (!Mini)
        {
            if (IsLoaded) { normal = WindowState == WindowState.Normal ? new(Left, Top, Width, Height) : RestoreBounds; normalState = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal; }
            Mini = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
            MinWidth = MinHeight = 0;
            Topmost = !Program.Hidden; ShowInTaskbar = false;
            bridge?.ModeChanged();
        }
        var w = SystemParameters.WorkArea;
        Width = 404; Height = Math.Min(596, w.Height - 24);
        Left = w.Right - Width - 12; Top = w.Bottom - Height - 12;
        Offscreen();
        Show();
        if (Program.Hidden) return;
        int round = 2; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, 4);
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!quitting && Cfg.Tray)
        {
            e.Cancel = true;
            Hide();
            if (!Cfg.TrayTold)
            {
                tray?.ShowBalloonTip(6000, "PipouScan reste à portée de main", "Clique sur l'icône près de l'horloge pour ouvrir le Mini. Clic droit pour quitter.", Forms.ToolTipIcon.None);
                Cfg.TrayTold = true; Cfg.Save();
            }
        }
        else if (!Leave()) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        bridge?.Dispose();
        tray?.Dispose();
        Application.Current.Shutdown();
        base.OnClosed(e);
    }

    bool Leave() => bridge?.Unsaved is not > 0 || Say("Des pages scannées ne sont pas enregistrées. Quitter quand même ?", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    /// <summary>Une mise à jour ou une désinstallation demande la fermeture : refusée s'il reste un travail à enregistrer.</summary>
    public void QuitIfIdle()
    {
        if (bridge != null && (bridge.Unsaved > 0 || bridge.Working)) { ShowFull(); return; }
        Quit();
    }

    void Quit()
    {
        if (!IsLoaded) { OnClosed(EventArgs.Empty); return; } // jamais affichée depuis le démarrage de Windows
        if (bridge?.Unsaved > 0) ShowFull();
        quitting = true;
        Close();
        quitting = false;
    }

    /// <summary>Un autre programme (RivaTuner par exemple) peut faire tomber WebView2 : on recrée l'affichage, le reste est conservé.</summary>
    async Task Restart()
    {
        restarts.RemoveAll(t => DateTime.Now - t > TimeSpan.FromMinutes(1));
        if (restarts.Count >= 3)
        {
            Say("L'affichage de PipouScan s'arrête sans cesse. Un logiciel de superposition, comme RivaTuner, peut en être la cause : ferme-le, puis relance PipouScan.");
            return;
        }
        restarts.Add(DateTime.Now);
        var old = web;
        Content = web = new WebView2();
        try { old.Dispose(); } catch (Exception e) { Log.Write(e); }
        await Start();
    }

    async Task Start()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Config.Dir, "WebView2"));
            await web.EnsureCoreWebView2Async(env);
        }
        catch (Exception e)
        {
            Log.Write(e);
            if (e is WebView2RuntimeNotFoundException)
            {
                if (Say("Il manque un composant gratuit de Microsoft, « WebView2 », déjà présent sur la plupart des PC.\n\nOuvrir la page de Microsoft pour le télécharger ? Relance ensuite PipouScan.", MessageBoxButton.YesNo) == MessageBoxResult.Yes && !Program.Hidden)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true });
            }
            else Say("L'affichage de PipouScan n'a pas pu démarrer.\n\n" + e.Message);
            quitting = true;
            Close();
            return;
        }
        var c = web.CoreWebView2;
        c.Settings.AreDevToolsEnabled = false;
        c.Settings.IsStatusBarEnabled = false;
        c.Settings.AreBrowserAcceleratorKeysEnabled = false;
        c.Settings.IsZoomControlEnabled = false;
        c.Settings.IsGeneralAutofillEnabled = false;
        // La page vit entièrement dans l'exe : toute autre navigation est refusée.
        c.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith(Origin, StringComparison.Ordinal);
        c.NewWindowRequested += (_, e) => e.Handled = true;
        c.ProcessFailed += (_, e) => { Log.Write($"WebView2 : {e.ProcessFailedKind} {e.Reason}"); if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) c.Reload(); else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) Dispatcher.BeginInvoke(Restart); };
        bridge ??= new Bridge(this);
        bridge.Attach(c);
        c.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        c.WebResourceRequested += async (_, e) =>
        {
            using var d = e.GetDeferral();
            var (body, type) = e.Request.Uri.StartsWith(Origin, StringComparison.Ordinal) ? await bridge.Resource(new Uri(e.Request.Uri)) : (null, "");
            e.Response = body == null ? c.Environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                : c.Environment.CreateWebResourceResponse(new MemoryStream(body), 200, "OK", $"Content-Type: {type}\nCache-Control: no-store");
        };
        c.NavigationCompleted += (_, _) => { if (aboutWanted) { aboutWanted = false; bridge.About(); } };
        c.Navigate(Origin + "index.html");
    }

    [DllImport("user32", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(nint h, int i);
    [DllImport("user32", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(nint h, int i, int v);
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(nint h, int a, ref int v, int s);
    public void ApplyTheme(string theme)
    {
        bool dark = theme == "Sombre" || theme != "Clair" && Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        int v = dark ? 1 : 0;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref v, 4);
    }
}
