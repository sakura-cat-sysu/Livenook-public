using System.Text;
using Microsoft.UI.Xaml;

namespace Livenook.App;

public partial class App : Application
{
    private MainWindow? _mainWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _mainWindow = new MainWindow();
        _mainWindow.Activate();
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Livenook"
            );
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "last-error.log");
            var msg = $"[{DateTimeOffset.Now:O}] {e.Message}\n{e.Exception}\n";
            File.WriteAllText(path, msg, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
