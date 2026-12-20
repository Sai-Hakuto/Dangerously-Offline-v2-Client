using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DangerouslyOffline.Launcher;

public partial class LauncherApp : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var smoke = e.Args.Length >= 2 && e.Args[0] == "--self-check";
        var interaction = e.Args.Length == 2 && e.Args[0] == "--interaction-check";
        var isolated = smoke || interaction;
        bool? theme = e.Args.Contains("--dark") ? true : e.Args.Contains("--light") ? false : null;
        BpTheme.Apply(Resources, theme);
        var profiles = isolated ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(e.Args[1]))!, "ui-profile-" + Guid.NewGuid().ToString("N"), "profiles.json")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EDO Launcher", "profiles.json");
        var window = new LauncherWindow(profiles, smoke); MainWindow = window;
        if (!isolated) { window.Show(); return; }
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -10000; window.Top = -10000;
        window.ShowActivated = false; window.ShowInTaskbar = false;
        if(interaction)
        {
            window.Show();
            try { File.WriteAllText(e.Args[1],JsonSerializer.Serialize(await window.RunInteractionCheckAsync())); }
            catch(Exception error) { File.WriteAllText(e.Args[1],JsonSerializer.Serialize(new {failed=error.Message,gameStarted=false}));window.Close();Shutdown(1);return; }
            window.Close();Shutdown();return;
        }
        var state = e.Args.Skip(2).FirstOrDefault(x => !x.StartsWith("--", StringComparison.Ordinal)) ?? "idle";
        if (state == "register")
        {
            // Registration dialog fixture: sample choices, no network call, no game start.
            var dialog = new RegisterWindow("https://solo.example.invalid:48081/game/", new string('a', 64))
                { WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowActivated = false, MaxHeight = 2000 };
            dialog.PreparePreview(new RegistrationOptions("invite", true, ["M", "F"],
                [new("deciat-garay", "Deciat (docked, Garay Terminal)", true, null, "Deciat · Garay Terminal"),
                 new("diso-shifnalport", "Diso (docked, Shifnalport)", true, null, "Diso · Shifnalport"),
                 new("soyota-gohar", "Soyota (docked, Gohar Hub)", false, "The server's galaxy data does not list this station's market in this system.", "Soyota · Gohar Hub")],
                [new("sidewinder", "Sidewinder", true, null, null),
                 new("hauler", "Hauler", false, "The server price list is not loaded, so only the Sidewinder can be built.", null)],
                30000, 3, 32, null, 8, 256));
            dialog.Show(); Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); dialog.UpdateLayout();
            var (dialogWidth, dialogHeight) = Render((FrameworkElement)dialog.Content, Path.ChangeExtension(e.Args[1], ".png"));
            File.WriteAllText(e.Args[1], JsonSerializer.Serialize(new { renderer = "WPF", state, width = dialogWidth, height = dialogHeight, visualFixture = true, gameStarted = false }));
            dialog.Close(); window.Close(); Shutdown(); return;
        }
        window.PreparePreview(state);
        window.Show(); Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
        Render((FrameworkElement)window.Content, Path.ChangeExtension(e.Args[1], ".png"));
        File.WriteAllText(e.Args[1], JsonSerializer.Serialize(new { renderer = "WPF", state, width = window.ActualWidth, height = window.ActualHeight,
            visualFixture = true, gameStarted = false, referenceSha256 = "21ef48356e7fb9cbf0e51570f2db8d63e0d4fb786d29143f1985df254ccf4836" }));
        window.Close(); Shutdown();
    }

    private (int Width, int Height) Render(FrameworkElement content, string png)
    {
        var width=(int)Math.Ceiling(content.ActualWidth);var height=(int)Math.Ceiling(content.ActualHeight);
        var image = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        var drawing=new DrawingVisual();
        using(var context=drawing.RenderOpen())
        {
            context.DrawRectangle((Brush)Resources["CanvasBrush"],null,new Rect(0,0,width,height));
            context.DrawRectangle(new VisualBrush(content),null,new Rect(0,0,width,height));
        }
        image.Render(drawing);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = File.Create(png)) encoder.Save(stream);
        return (width, height);
    }
}
