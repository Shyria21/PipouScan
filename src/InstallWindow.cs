using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PipouScan;

/// <summary>Propose d'installer le programme téléchargé, ou de mettre à jour celui déjà installé.</summary>
public class InstallWindow : Window
{
    public enum Choice { Close, Later, Done }
    public Choice Result { get; private set; } = Choice.Close;
    bool working;

    static SolidColorBrush C(uint v) { var b = new SolidColorBrush(Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v)); b.Freeze(); return b; }
    static readonly Brush Back = C(0x101229), Ink = C(0xeef0ff), Soft = C(0xa9b0d6), Main = C(0x6f7cff), OnMain = C(0x0b0d20), Second = C(0x272c5e), Bad = C(0xff9c9c);

    static TextBlock Text(string t, double size, Brush b, double top, FontWeight? w = null) => new() { Text = t, FontSize = size, Foreground = b, FontWeight = w ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new(0, top, 0, 0), LineHeight = size * 1.4 };

    static Button Btn(string t, Brush back, Brush ink, double h, double top)
    {
        // Gabarit simple : fond arrondi, plus clair au survol, contour visible au clavier.
        var border = new FrameworkElementFactory(typeof(Border), "b");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(2));
        border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = border };
        void When(DependencyProperty p, object v, DependencyProperty set, object to, string? on) { var g = new Trigger { Property = p, Value = v }; g.Setters.Add(on == null ? new Setter(set, to) : new Setter(set, to, on)); tpl.Triggers.Add(g); }
        When(IsMouseOverProperty, true, OpacityProperty, .88, null);
        When(IsKeyboardFocusedProperty, true, Border.BorderBrushProperty, Ink, "b");
        When(IsEnabledProperty, false, OpacityProperty, .5, null);
        return new Button { Content = t, Background = back, Foreground = ink, FontSize = 16, FontWeight = FontWeights.SemiBold, MinHeight = h, Margin = new(0, top, 0, 0), Template = tpl, FocusVisualStyle = null, Cursor = System.Windows.Input.Cursors.Hand };
    }

    public InstallWindow(bool update, Func<Task<string?>> install)
    {
        Title = update ? "Mettre à jour PipouScan" : "Installer PipouScan";
        Width = 480; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Back; FontFamily = new("Segoe UI"); UseLayoutRounding = true;
        var ico = BitmapDecoder.Create(new Uri("pack://application:,,,/pipouscan.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        Icon = ico.Frames[0];
        var logo = new Border { Width = 84, Height = 84, CornerRadius = new(20), Background = new ImageBrush(ico.Frames.MaxBy(f => f.PixelWidth)) { Stretch = Stretch.UniformToFill } };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        string label = update ? "Mettre à jour" : "Installer";
        var go = Btn(label, Main, OnMain, 52, 22); go.IsDefault = true;
        var later = Btn(update ? "Plus tard" : "Continuer sans installer", Second, Ink, 46, 10);
        var error = Text("", 14, Bad, 14); error.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(error, System.Windows.Automation.AutomationLiveSetting.Assertive);
        var p = new StackPanel { Margin = new(36, 32, 36, 32), Background = Back };
        p.Children.Add(logo);
        p.Children.Add(Text(Title, 25, Ink, 16, FontWeights.SemiBold));
        p.Children.Add(Text(update ? "Tes imprimantes, tes réglages et tes documents sont gardés." : "Scanner, imprimer et copier avec ton imprimante réseau, sans le logiciel du fabricant.", 15, Ink, 10));
        p.Children.Add(Text(update ? $"Version {Installer.InstalledVersion} vers {Installer.Current}." : "Le programme et ses réglages sont rangés dans un seul dossier, réservé à ton compte Windows. Aucun droit administrateur n'est nécessaire.", 14, Soft, 10));
        p.Children.Add(error); p.Children.Add(go); p.Children.Add(later);
        Content = p;

        go.Click += async (_, _) =>
        {
            working = true; go.IsEnabled = later.IsEnabled = false; go.Content = "Installation…"; error.Visibility = Visibility.Collapsed;
            var problem = await install();
            working = false;
            if (problem == null) { Result = Choice.Done; Close(); return; }
            error.Text = problem; error.Visibility = Visibility.Visible;
            go.IsEnabled = later.IsEnabled = true; go.Content = label;
        };
        later.Click += (_, _) => { Result = Choice.Later; Close(); };
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); };
        Closing += (_, e) => e.Cancel = working;
        if (Program.Hidden) { WindowStartupLocation = WindowStartupLocation.Manual; ShowActivated = false; ShowInTaskbar = false; Left = Top = -20000; }
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            int on = 1;
            DwmSetWindowAttribute(h, 20, ref on, 4);
            if (Program.Hidden) SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000080);
        };
    }

    [DllImport("user32")] static extern int GetWindowLong(nint h, int i);
    [DllImport("user32")] static extern int SetWindowLong(nint h, int i, int v);
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(nint h, int a, ref int v, int s);
}
