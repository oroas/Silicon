using System.Windows;

namespace Silicon;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            MessageBox.Show(e.Exception.Message, "Silicon", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
    }
}
