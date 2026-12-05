using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Data;

namespace DavinciMusic;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _activationWait;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            try
            {
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DavinciMusic");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "error.log"), DateTime.Now + " " + error.Exception + Environment.NewLine);
            }
            catch { }
            MessageBox.Show("软件遇到异常，将安全退出。已保存的设置不受影响。\n" + error.Exception.Message, "达文西", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        };
        if (!e.Args.Any(a => a is "--capture" or "--diagnostics"))
        {
            _instanceMutex = new Mutex(true, @"Local\DavinciMusic.Player.v1", out _ownsMutex);
            if (!_ownsMutex)
            {
                try { using var existing = EventWaitHandle.OpenExisting(@"Local\DavinciMusic.Activate.v1"); existing.Set(); }
                catch { MessageBox.Show("达文西已在运行，请从系统托盘打开。", "达文西"); }
                Shutdown(); return;
            }
            _activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DavinciMusic.Activate.v1");
            _activationWait = ThreadPool.RegisterWaitForSingleObject(_activation, (_, _) =>
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => (MainWindow as DavinciMusic.MainWindow)?.RestoreWindow());
            }, null, Timeout.Infinite, false);
        }
        var window = new MainWindow(e.Args);
        MainWindow = window;
        window.Show();
    }
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        (MainWindow as DavinciMusic.MainWindow)?.ReleaseResources();
        base.OnSessionEnding(e);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        (MainWindow as DavinciMusic.MainWindow)?.ReleaseResources();
        _activationWait?.Unregister(null); _activation?.Dispose();
        if (_ownsMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b && !b;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b && !b;
}
