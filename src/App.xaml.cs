using System.Threading;
using System.Windows;

namespace KiriVoice;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        const string mutexName = @"Local\KIRI_Voice_Single_Instance";
        _singleInstanceMutex = new Mutex(true, mutexName, out bool createdNew);

        _ownsMutex = createdNew;

        if (!createdNew)
        {
            MessageBox.Show(
                "KIRI Voice уже запущено. Найди открытое окно приложения.",
                "KIRI Voice",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsMutex) _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
