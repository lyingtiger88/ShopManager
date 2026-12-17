using System.Threading;
using System.Windows;

namespace ShopManager.Desktop;

public partial class App : Application
{
    private Mutex? _singleInstance;
    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance=new Mutex(true,@"Local\ShopManager.Desktop.Singleton",out var created);
        if(!created)
        {
            MessageBox.Show("ShopManager از قبل اجرا شده است.","ShopManager",MessageBoxButton.OK,MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        try{_singleInstance?.ReleaseMutex();}catch{}
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
