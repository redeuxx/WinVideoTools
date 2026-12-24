using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace WinVideoTools;

public partial class App : Application
{
    public static MainWindow? MainWindow { get; private set; }

    public App() => InitializeComponent();

    // One instance only: a second would take over the first one's recovery file and overwrite its history and stats.
    // Starting the app again brings the running window forward instead.
    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var main = AppInstance.FindOrRegisterForKey("main");
        if (!main.IsCurrent)
        {
            await main.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Exit();
            return;
        }
        var window = new MainWindow();
        MainWindow = window;
        main.Activated += (_, _) => window.DispatcherQueue.TryEnqueue(window.BringToFront);
        window.Activate();
    }
}
