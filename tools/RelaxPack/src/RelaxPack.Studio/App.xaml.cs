using System.Windows;

namespace RelaxPack.Studio;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        if (e.Args.Length != 0)
            window.OpenStartupProject(e.Args);
        window.Show();
    }
}
