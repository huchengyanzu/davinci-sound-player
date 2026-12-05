using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DavinciMusic;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly List<Rectangle> _waveBars = new();
    private readonly string[] _args;
    private readonly Queue<double> _levelHistory = new();
    private readonly string? _diagnosticDirectory;
    private Forms.NotifyIcon? _tray;
    private DateTime _toastUntil;
    private bool _exitRequested;
    private bool _captureMode;

    public MainWindow(string[] args)
    {
        _args = args;
        _captureMode = args.Contains("--capture") || args.Contains("--diagnostics");
        var diagnosticIndex = Array.FindIndex(args, x => x is "--capture" or "--diagnostics");
        _diagnosticDirectory = diagnosticIndex >= 0 && diagnosticIndex + 1 < args.Length ? System.IO.Path.GetFullPath(args[diagnosticIndex + 1]) : null;
        if (_captureMode && _diagnosticDirectory == null) throw new ArgumentException("检查模式需要输出目录。");
        _model = new MainViewModel(_diagnosticDirectory == null ? null : System.IO.Path.Combine(_diagnosticDirectory, "profile"));
        if (_captureMode)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            ShowInTaskbar = false;
            Left = -15000;
            Top = -15000;
        }
        InitializeComponent();
        if (!_captureMode)
        {
            var workArea = SystemParameters.WorkArea;
            Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 40));
            Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 40));
        }
        DataContext = _model;
        _model.PropertyChanged += Model_Changed;
        _model.Tracks.CollectionChanged += (_, _) => RefreshPreview();
        _timer.Tick += (_, _) => { _model.Tick(); UpdateWave(); if (DateTime.Now > _toastUntil && _model.Toast.Length > 0) _model.ClearToast(); };
        Loaded += Window_Loaded;
        Microsoft.Win32.SystemEvents.PowerModeChanged += PowerMode_Changed;
        Closing += Window_Closing;
        RefreshPreview();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        for (var i = 0; i < 48; i++)
        {
            var bar = new Rectangle { Width = 3, RadiusX = 1.5, RadiusY = 1.5, Fill = new SolidColorBrush(Color.FromRgb(181, 154, 207)) };
            _waveBars.Add(bar);
            WaveCanvas.Children.Add(bar);
        }
        _timer.Start();
        UpdateWave();
        if (_captureMode)
        {
            await RunCaptureAsync();
            return;
        }
        await _model.InitializeAsync();
        _tray = new Forms.NotifyIcon
        {
            Text = "达文西的音乐播放器",
            Icon = LoadTrayIcon(),
            Visible = true,
        };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开达文西", null, (_, _) => RestoreWindow());
        menu.Items.Add("暂停 / 恢复监听", null, (_, _) => _model.ToggleListening());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出软件", null, (_, _) => ExitApplication());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => RestoreWindow();
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/davinci.ico")).Stream;
        using var icon = new System.Drawing.Icon(stream);
        return (System.Drawing.Icon)icon.Clone();
    }

    private void Model_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsListening))
        {
            ListeningDot.Fill = new SolidColorBrush(_model.IsListening ? Color.FromRgb(187, 227, 149) : Color.FromRgb(165, 154, 178));
        }
        if (e.PropertyName == nameof(MainViewModel.IsPlaying)) PlayButton.Content = _model.IsPlaying ? "\uE769" : "\uE768";
        if (e.PropertyName == nameof(MainViewModel.Toast))
        {
            ToastBorder.Visibility = string.IsNullOrWhiteSpace(_model.Toast) ? Visibility.Collapsed : Visibility.Visible;
            _toastUntil = DateTime.Now.AddSeconds(4);
        }
    }

    private void UpdateWave()
    {
        var width = WaveCanvas.ActualWidth;
        if (width <= 0) return;
        _levelHistory.Enqueue(_model.IsListening ? Math.Clamp((_model.RawDbfs + 100) / 100, 0, 1) : 0);
        while (_levelHistory.Count > _waveBars.Count) _levelHistory.Dequeue();
        var history = _levelHistory.ToArray();
        for (var i = 0; i < _waveBars.Count; i++)
        {
            var sampleIndex = i - (_waveBars.Count - history.Length);
            var h = sampleIndex >= 0 ? 2 + history[sampleIndex] * 28 : 2;
            h = Math.Min(WaveCanvas.ActualHeight, _model.CurrentLevel >= _model.Threshold ? h * 1.4 : h);
            _waveBars[i].Height = h;
            _waveBars[i].Opacity = 0.35 + 0.6 * i / _waveBars.Count;
            Canvas.SetLeft(_waveBars[i], i * (width - 3) / _waveBars.Count);
            Canvas.SetTop(_waveBars[i], (WaveCanvas.ActualHeight - h) / 2);
        }
    }

    private void RefreshPreview()
    {
        if (PreviewTracks is null) return;
        PreviewTracks.ItemsSource = _model.Tracks.Take(3).ToArray();
        EmptyLibrary.Visibility = _model.Tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (DashboardPage is null || PageScroll is null) return;
        var page = (sender as FrameworkElement)?.Tag as string ?? "dashboard";
        DashboardPage.Visibility = page == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
        LibraryPage.Visibility = page == "library" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPage.Visibility = page == "devices" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    private void Titlebar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
        {
            for (var current = source; current != null; current = VisualTreeHelper.GetParent(current))
                if (current is Button) return;
        }
        if (e.ClickCount == 2) ToggleMaximize();
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseToTray_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_exitRequested || _captureMode) return;
        e.Cancel = true;
        Hide();
        _tray?.ShowBalloonTip(1800, "达文西已收进托盘", "软件仍在运行。双击托盘图标打开，右键可退出。", Forms.ToolTipIcon.Info);
    }
    internal void RestoreWindow() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void ExitApplication()
    {
        _exitRequested = true;
        ReleaseResources();
        Application.Current.Shutdown();
    }
    private void OpenLibrary_Click(object sender, RoutedEventArgs e) => LibraryNav.IsChecked = true;
    private void OpenDevices_Click(object sender, RoutedEventArgs e) => DevicesNav.IsChecked = true;
    private void OpenSettings_Click(object sender, RoutedEventArgs e) => SettingsNav.IsChecked = true;
    private void Listen_Click(object sender, RoutedEventArgs e) => _model.ToggleListening();
    private void CloseToast_Click(object sender, RoutedEventArgs e) => _model.ClearToast();
    private void ClearQueueSearch_Click(object sender, RoutedEventArgs e) { _model.SearchQuery = ""; QueueSearchBox.Focus(); }
    private void Trigger_Click(object sender, RoutedEventArgs e) => _model.ManualTrigger();
    private void Stop_Click(object sender, RoutedEventArgs e) => _model.StopPlayback();
    private void Play_Click(object sender, RoutedEventArgs e) => _model.TogglePlayback();
    private void Next_Click(object sender, RoutedEventArgs e) => _model.NextTrack();
    private void Previous_Click(object sender, RoutedEventArgs e) => _model.PreviousTrack();
    private void TrackPlay_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is TrackItem t) _model.SelectTrack(t); }
    private void TrackUp_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is TrackItem t) _model.MoveTrack(t, -1); }
    private void TrackDown_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is TrackItem t) _model.MoveTrack(t, 1); }
    private void TrackRemove_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is TrackItem t) _model.RemoveTrack(t); }
    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "添加音乐或提示音", Filter = MainViewModel.AudioFileFilter, Multiselect = true };
        if (dialog.ShowDialog(this) == true) await _model.AddLocalFilesAsync(dialog.FileNames);
    }
    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择音频文件夹" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var extensions = new HashSet<string>(new[] { ".mp3", ".wav", ".m4a", ".aac", ".flac", ".wma", ".mp4", ".aif", ".aiff", ".ogg", ".opus" }, StringComparer.OrdinalIgnoreCase);
            var files = Directory.EnumerateFiles(dialog.FolderName).Where(path => extensions.Contains(System.IO.Path.GetExtension(path))).ToArray();
            await _model.AddLocalFilesAsync(files);
        }
        catch (Exception ex) { _model.NotifyError("读取文件夹失败", ex.Message); }
    }
    private async void Scan_Click(object sender, RoutedEventArgs e) => await _model.ScanDevices();
    private async void Device_Click(object sender, RoutedEventArgs e)
    {
        try { if ((sender as FrameworkElement)?.DataContext is DeviceItem d) await _model.SelectDeviceAsync(d); }
        catch (Exception ex) { _model.NotifyError("切换设备失败", ex.Message); }
    }
    private void CalibrationReset_Click(object sender, RoutedEventArgs e) => _model.ResetCalibration();
    private void Calibrate_Click(object sender, RoutedEventArgs e) => _model.Calibrate();
    private async void RefreshDevices_Click(object sender, RoutedEventArgs e) => await _model.RefreshAudioDevicesAsync();
    private void BluetoothSettings_Click(object sender, RoutedEventArgs e)
    { try { BluetoothService.OpenSettings(); } catch (Exception ex) { _model.NotifyError("打开蓝牙设置失败", ex.Message); } }
    private void MicrophoneSettings_Click(object sender, RoutedEventArgs e)
    { try { Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true }); } catch (Exception ex) { _model.NotifyError("打开麦克风设置失败", ex.Message); } }
    private void PowerMode_Changed(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume && !Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(() => _model.HandleResume());
    }
    internal void ReleaseResources()
    {
        _exitRequested = true;
        _timer.Stop();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerMode_Changed;
        _tray?.Dispose();
        _model.Dispose();
    }

    // This path uses real services and a separate settings directory, never production fixtures.
    private async Task RunCaptureAsync()
    {
        var directory = _diagnosticDirectory!;
        Directory.CreateDirectory(directory);
        var report = new StringBuilder();
        using var bindingLog = new StringWriter();
        using var trace = new TextWriterTraceListener(bindingLog);
        PresentationTraceSources.DataBindingSource.Listeners.Add(trace);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        try
        {
            if (_args.Contains("--diagnostics"))
            {
                await _model.InitializeAsync();
                await Task.Delay(1200);
                report.AppendLine("Power request accepted: " + _model.KeepAwake);
                report.AppendLine("Capture active: " + _model.IsListening + "; " + _model.InputStatus);
                report.AppendLine("Measured dBFS: " + _model.RawDbfs.ToString("0.00"));
                Require(_model.KeepAwake, "OS rejected the power request");
                if (_model.IsListening)
                {
                    ListeningToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(!_model.IsListening, "pause live capture");
                    ListeningToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(300);
                    Require(_model.IsListening, "resume live capture");
                }
                // End input before rendering/testing so environment sounds cannot start test tracks.
                if (_model.IsListening || _model.ListeningLabel.Contains("等待")) _model.ToggleListening();
                var fixtureDirectory = System.IO.Path.Combine(directory, "fixtures");
                if (Directory.Exists(fixtureDirectory))
                {
                    _model.Volume = 0;
                    foreach (var oldTrack in _model.Tracks.ToArray()) _model.RemoveTrack(oldTrack);
                    await _model.AddLocalFilesAsync(Directory.GetFiles(fixtureDirectory));
                    Require(_model.Tracks.Count >= 2, "fixture import");
                    _model.IsRandom = false; _model.PlayWholeList = false;
                    _model.SelectTrack(_model.Tracks[0]);
                    await Task.Delay(120);
                    Require(_model.IsPlaying, "real UI playback started");
                    PlayButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(!_model.IsPlaying, "pause playback via UI");
                    PlayButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(_model.IsPlaying, "resume playback via UI");
                    _model.StopPlayback();
                    var moved = _model.Tracks.Last(); _model.MoveTrack(moved, -1);
                    Require(_model.Tracks[^2] == moved, "reorder real imported audio");
                    _model.SaveSettings();
                    var saved = new SettingsStore(System.IO.Path.Combine(directory, "profile")).Load();
                    Require(saved.Tracks.Count == _model.Tracks.Count && saved.Volume == 0, "settings roundtrip");
                    report.AppendLine("PASS real import, playback, pause/resume, stop, reorder, persistence");
                }
            }
            else await _model.RefreshAudioDevicesAsync();
            _model.ClearToast();
            foreach (var (nav, name) in new[] { (DashboardNav, "01-dashboard"), (LibraryNav, "02-library"), (DevicesNav, "03-devices"), (SettingsNav, "04-settings") })
            {
                nav.IsChecked = true;
                await RenderAsync(directory, name);
                report.AppendLine($"PASS WPF render {name} {ActualWidth:0}x{ActualHeight:0}");
            }
            DashboardNav.IsChecked = true;
            Width = 1080; Height = 680;
            await RenderAsync(directory, "05-compact");
            trace.Flush();
            if (!string.IsNullOrWhiteSpace(bindingLog.ToString())) throw new InvalidOperationException("WPF binding warnings: " + bindingLog);
            report.AppendLine("PASS WPF bindings");
            report.AppendLine("Runtime: " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
            report.AppendLine("Runtime directory: " + System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            report.AppendLine("Scope: live local services; other PCs, 24-hour operation and physical Bluetooth routing require separate verification.");
            ReleaseResources();
            report.AppendLine("Services disposed; power request released.");
            File.WriteAllText(System.IO.Path.Combine(directory, "verification.txt"), report.ToString(), Encoding.UTF8);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            report.AppendLine("FAIL " + ex);
            File.WriteAllText(System.IO.Path.Combine(directory, "verification.txt"), report.ToString(), Encoding.UTF8);
            ReleaseResources();
            Application.Current.Shutdown(1);
        }
        finally { PresentationTraceSources.DataBindingSource.Listeners.Remove(trace); }
    }

    private async Task RenderAsync(string directory, string name)
    {
        UpdateLayout();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(100);
        UpdateLayout();
        UpdateWave();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth), (int)Math.Ceiling(ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(this);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(System.IO.Path.Combine(directory, name + ".png"));
        encoder.Save(file);
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
