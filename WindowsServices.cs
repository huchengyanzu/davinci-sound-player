using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DavinciMusic;

public record BluetoothDeviceInfo(string Id, string Name, bool IsPaired, bool IsConnected, bool IsAudioDevice);

public sealed class BluetoothUnavailableException : InvalidOperationException
{
    public BluetoothUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}

public static class BluetoothService
{
    private const int NoMoreItems = 259;
    private static readonly SemaphoreSlim ScanGate = new(1, 1);

    /// <summary>
    /// Discovers classic Bluetooth audio devices and unknown device classes. A connected
    /// Bluetooth device is not necessarily an active Windows audio playback endpoint.
    /// LE-only devices are managed through Windows Bluetooth settings.
    /// </summary>
    public static async Task<IReadOnlyList<BluetoothDeviceInfo>> ScanAsync(CancellationToken cancellationToken = default)
    {
        await ScanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Native inquiry is blocking and cannot be interrupted. Cancellation is observed
            // before/after the bounded 8 x 1.28 second inquiry; never block the UI thread.
            return await Task.Run(() => Scan(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (DllNotFoundException ex)
        {
            throw new BluetoothUnavailableException("Windows 蓝牙组件不可用，请检查系统蓝牙驱动。", ex);
        }
        finally { ScanGate.Release(); }
    }

    public static void OpenSettings()
    {
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException("无法打开蓝牙设置，请手动打开 Windows 设置 → 蓝牙和设备。", ex);
        }
    }

    private static IReadOnlyList<BluetoothDeviceInfo> Scan(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureRadioAvailable();
        var search = new DeviceSearchParameters
        {
            Size = (uint)Marshal.SizeOf<DeviceSearchParameters>(),
            ReturnAuthenticated = true,
            ReturnRemembered = true,
            ReturnUnknown = true,
            ReturnConnected = true,
            IssueInquiry = true,
            TimeoutMultiplier = 8,
            Radio = IntPtr.Zero
        };
        var native = NewDeviceInfo();
        IntPtr find = BluetoothFindFirstDevice(ref search, ref native);
        int error = Marshal.GetLastWin32Error();
        if (find == IntPtr.Zero)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (error == NoMoreItems) return Array.Empty<BluetoothDeviceInfo>();
            throw NativeFailure("蓝牙扫描失败，请确认蓝牙已开启、设备处于配对模式", error);
        }

        var found = new Dictionary<string, BluetoothDeviceInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Major class 4 is Audio/Video; the Audio service bit also identifies
                // audio-capable devices. Keep class 0 because some headsets omit CoD.
                bool audio = ((native.ClassOfDevice >> 8) & 0x1f) == 4 || (native.ClassOfDevice & 0x200000) != 0;
                if (audio || native.ClassOfDevice == 0)
                {
                    string id = native.Address.ToString("X12");
                    string name = string.IsNullOrWhiteSpace(native.Name) ? $"未命名蓝牙设备 ({id})" : native.Name.Trim();
                    var device = new BluetoothDeviceInfo(id, name, native.Authenticated, native.Connected, audio);
                    if (found.TryGetValue(id, out BluetoothDeviceInfo? previous))
                        device = device with { IsConnected = device.IsConnected || previous.IsConnected, IsPaired = device.IsPaired || previous.IsPaired };
                    found[id] = device;
                }
                native = NewDeviceInfo();
                if (BluetoothFindNextDevice(find, ref native)) continue;
                error = Marshal.GetLastWin32Error();
                if (error != NoMoreItems) throw NativeFailure("读取蓝牙设备列表失败，请重新扫描", error);
                break;
            }
        }
        finally { BluetoothFindDeviceClose(find); }

        cancellationToken.ThrowIfCancellationRequested();
        return found.Values.OrderByDescending(d => d.IsConnected).ThenByDescending(d => d.IsPaired)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static void EnsureRadioAvailable()
    {
        var parameters = new RadioSearchParameters { Size = (uint)Marshal.SizeOf<RadioSearchParameters>() };
        IntPtr find = BluetoothFindFirstRadio(ref parameters, out IntPtr radio);
        int error = Marshal.GetLastWin32Error();
        if (find == IntPtr.Zero)
        {
            if (radio != IntPtr.Zero) CloseHandle(radio);
            if (error is NoMoreItems or 1168 or 21)
                throw new BluetoothUnavailableException("未检测到可用的蓝牙适配器。请开启电脑蓝牙；没有内置蓝牙的电脑需要 USB 蓝牙适配器。", new Win32Exception(error));
            throw NativeFailure("无法访问电脑蓝牙，请检查蓝牙开关和驱动", error);
        }
        try
        {
            if (radio == IntPtr.Zero)
                throw new BluetoothUnavailableException("未检测到可用的蓝牙适配器，请在 Windows 设置中检查蓝牙。 ");
        }
        finally
        {
            if (radio != IntPtr.Zero) CloseHandle(radio);
            BluetoothFindRadioClose(find);
        }
    }

    private static InvalidOperationException NativeFailure(string action, int code) =>
        new($"{action}（Windows 错误 {code}：{new Win32Exception(code).Message}）。", new Win32Exception(code));

    private static NativeDeviceInfo NewDeviceInfo() => new() { Size = (uint)Marshal.SizeOf<NativeDeviceInfo>(), Name = string.Empty };

    [StructLayout(LayoutKind.Sequential)]
    private struct RadioSearchParameters { public uint Size; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSearchParameters
    {
        public uint Size;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool IssueInquiry;
        public byte TimeoutMultiplier;
        public IntPtr Radio;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeDeviceInfo
    {
        public uint Size;
        public ulong Address;
        public uint ClassOfDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool Connected;
        [MarshalAs(UnmanagedType.Bool)] public bool Remembered;
        [MarshalAs(UnmanagedType.Bool)] public bool Authenticated;
        public NativeSystemTime LastSeen, LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref RadioSearchParameters parameters, out IntPtr radio);
    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindRadioClose(IntPtr find);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("bthprops.cpl", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr BluetoothFindFirstDevice(ref DeviceSearchParameters parameters, ref NativeDeviceInfo device);
    [DllImport("bthprops.cpl", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(IntPtr find, ref NativeDeviceInfo device);
    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr find);
}

/// <summary>Prevents idle system sleep while active, without changing power plans or display sleep.</summary>
public sealed class PowerAwakeService : IDisposable
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;
    private readonly object _gate = new();
    private Thread? _thread;
    private ManualResetEventSlim? _stop;
    private volatile bool _active;
    private volatile string _status = "未启用防休眠";
    private Exception? _workerError;
    private bool _disposed;

    public bool IsActive => _active;
    public string Status => _status;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null) return;
            _workerError = null;
            _stop = new ManualResetEventSlim(false);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ManualResetEventSlim stop = _stop;
            _thread = new Thread(() => Run(stop, ready)) { IsBackground = true, Name = "Davinci 防休眠" };
            try
            {
                _thread.Start();
                ready.Task.GetAwaiter().GetResult();
            }
            catch
            {
                if (_thread.IsAlive) _thread.Join();
                _thread = null;
                _stop.Dispose();
                _stop = null;
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_gate) { StopCore(); }
    }

    private void StopCore()
    {
        if (_thread is null) return;
        _stop!.Set();
        _thread.Join();
        _thread = null;
        _stop.Dispose();
        _stop = null;
        if (_workerError is not null) throw new InvalidOperationException(_status, _workerError);
    }

    private void Run(ManualResetEventSlim stop, TaskCompletionSource ready)
    {
        bool acquired = false;
        try
        {
            if (SetThreadExecutionState(Continuous | SystemRequired) == 0)
                throw new InvalidOperationException("Windows 未接受防休眠请求，请检查系统电源策略。 ");
            acquired = true;
            _active = true;
            _status = "已阻止系统自动休眠，允许屏幕熄灭";
            ready.TrySetResult();
            stop.Wait();
        }
        catch (Exception ex)
        {
            _workerError = ex;
            _status = "防休眠未生效：" + ex.Message;
            ready.TrySetException(ex);
        }
        finally
        {
            // SetThreadExecutionState is thread-scoped: release on this very same thread.
            // Thread exit also removes its request. Manual sleep and lid actions remain OS policy.
            if (acquired)
            {
                if (SetThreadExecutionState(Continuous) == 0)
                {
                    _workerError = new InvalidOperationException("Windows 未接受防休眠释放请求；请求所属线程现已退出。");
                    _status = _workerError.Message;
                }
                else if (_workerError is null) _status = "已释放防休眠，使用系统原有策略";
            }
            _active = false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopCore();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint executionState);
}
