using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DavinciMusic;

public record AudioDevice(string Id, string Name, bool IsDefault);
public record AudioFileInfo(double DurationSeconds, string Format);

public sealed class AudioEngine : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _captureCancel, _playCancel;
    private Task? _captureTask, _playTask;
    private IntPtr _output;
    private bool _paused, _playing, _disposed;
    private double _level = -100, _duration, _positionBase, _volume = 70;
    private uint _bytesPerSecond;
    private uint _lastPositionBytes;
    private ulong _positionWrapBytes;
    private long _captureTicks;
    private long _playGeneration, _captureGeneration;
    private double? _seek;
    public event Action? PlaybackEnded;
    public event Action<string>? PlaybackError;
    public event Action<string>? CaptureError;
    public double LevelDbfs => Volatile.Read(ref _level);
    public DateTime LastCaptureUtc => new(Interlocked.Read(ref _captureTicks), DateTimeKind.Utc);
    public double DurationSeconds { get { lock (_gate) return _duration; } }
    public bool IsPlaying { get { lock (_gate) return _playing && !_paused; } }
    public double PositionSeconds
    {
        get
        {
            lock (_gate)
            {
                if (_seek.HasValue) return _seek.Value;
                double position = _positionBase;
                if (_output != IntPtr.Zero && _bytesPerSecond > 0)
                {
                    var time = new AudioNative.MultimediaTime { Type = 4 };
                    if (AudioNative.waveOutGetPosition(_output, ref time, 12) == 0)
                    {
                        if (time.Type == 4)
                        {
                            if (time.Value < _lastPositionBytes && _lastPositionBytes - time.Value > 0x80000000) _positionWrapBytes += 0x100000000;
                            _lastPositionBytes = time.Value;
                            position += (_positionWrapBytes + time.Value) / (double)_bytesPerSecond;
                        }
                        else if (time.Type == 1) position += time.Value / 1000d;
                    }
                }
                return _duration > 0 ? Math.Min(_duration, position) : position;
            }
        }
    }
    public static IReadOnlyList<AudioDevice> GetInputDevices() => Devices(true).Select(x => x.Device).ToList();
    public static IReadOnlyList<AudioDevice> GetOutputDevices() => Devices(false).Select(x => x.Device).ToList();
    // Windows endpoint IDs survive device index reordering. Older driver fallback uses name+ordinal.
    // The empty ID always follows the Windows default device when a new stream is opened.
    private static List<(AudioDevice Device, uint Index)> Devices(bool input)
    {
        var result = new List<(AudioDevice, uint)>();
        var seen = new Dictionary<string, int>();
        uint count = input ? AudioNative.waveInGetNumDevs() : AudioNative.waveOutGetNumDevs();
        for (uint index = 0; index < count; index++)
        {
            string name;
            if (input)
            {
                if (AudioNative.waveInGetDevCapsW((UIntPtr)index, out var caps, (uint)Marshal.SizeOf<AudioNative.WaveInCaps>()) != 0) continue;
                name = caps.Name;
            }
            else
            {
                if (AudioNative.waveOutGetDevCapsW((UIntPtr)index, out var caps, (uint)Marshal.SizeOf<AudioNative.WaveOutCaps>()) != 0) continue;
                name = caps.Name;
            }
            int ordinal = seen.TryGetValue(name, out int previous) ? previous + 1 : 1;
            seen[name] = ordinal;
            string id = AudioNative.EndpointId(index, input) ?? Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) + ":" + ordinal;
            result.Add((new AudioDevice(id, name, false), index));
        }
        if (result.Count > 0) result.Insert(0, (new AudioDevice("", input ? "系统默认麦克风" : "系统默认播放设备", true), AudioNative.Mapper));
        return result;
    }
    private static uint Resolve(string? id, bool input)
    {
        if (string.IsNullOrEmpty(id)) return AudioNative.Mapper;
        foreach (var item in Devices(input)) if (item.Device.Id == id) return item.Index;
        throw new InvalidOperationException(input ? "所选麦克风已断开，请重新选择输入设备。" : "所选播放设备已断开，请重新连接或选择其他设备。");
    }
    public static AudioFileInfo Probe(string path)
    {
        using var decoder = new AudioDecoder(path);
        return new AudioFileInfo(decoder.Duration, Path.GetExtension(path).TrimStart('.').ToUpperInvariant());
    }
    public void StartMonitoring(string? deviceId)
    {
        ThrowIfDisposed();
        StopMonitoring();
        uint device = Resolve(deviceId, true);
        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            _captureCancel = cancellation;
            long generation = ++_captureGeneration;
            _captureTask = Task.Factory.StartNew(() => CaptureLoop(device, cancellation.Token, generation), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }
    public void StopMonitoring()
    {
        CancellationTokenSource? cancel;
        Task? task;
        lock (_gate)
        {
            cancel = _captureCancel;
            task = _captureTask;
            _captureCancel = null;
            _captureTask = null;
            _captureGeneration++;
        }
        cancel?.Cancel();
        if (task != null && Task.CurrentId != task.Id) task.GetAwaiter().GetResult();
        cancel?.Dispose();
        Volatile.Write(ref _level, -100);
        Interlocked.Exchange(ref _captureTicks, 0);
    }
    private void CaptureLoop(uint device, CancellationToken cancel, long generation)
    {
        IntPtr handle = IntPtr.Zero;
        var buffers = new List<AudioBuffer>();
        string? failure = null;
        try
        {
            var format = AudioNative.WaveFormat.Pcm(44100, 1);
            AudioNative.Check(AudioNative.waveInOpen(out handle, device, ref format, IntPtr.Zero, IntPtr.Zero, 0), "打开麦克风");
            for (int n = 0; n < 4; n++)
            {
                var buffer = new AudioBuffer(4096);
                buffers.Add(buffer);
                AudioNative.Check(AudioNative.waveInPrepareHeader(handle, buffer.Header, AudioBuffer.HeaderSize), "准备麦克风缓冲");
                AudioNative.Check(AudioNative.waveInAddBuffer(handle, buffer.Header, AudioBuffer.HeaderSize), "提交麦克风缓冲");
            }
            AudioNative.Check(AudioNative.waveInStart(handle), "开始监听");
            var samples = new byte[4096];
            long lastData = Environment.TickCount64;
            while (!cancel.IsCancellationRequested)
            {
                foreach (var buffer in buffers)
                {
                    var header = buffer.State;
                    if ((header.Flags & AudioNative.Done) == 0) continue;
                    int length = checked((int)header.BytesRecorded);
                    if (length > 0)
                    {
                        Marshal.Copy(buffer.Data, samples, 0, length);
                        double sum = 0;
                        for (int i = 0; i + 1 < length; i += 2)
                        { double sample = (short)(samples[i] | samples[i + 1] << 8) / 32768d; sum += sample * sample; }
                        double rms = Math.Sqrt(sum / (length / 2));
                        Volatile.Write(ref _level, Math.Clamp(20 * Math.Log10(Math.Max(0.00001, rms)), -100, 0));
                        Interlocked.Exchange(ref _captureTicks, DateTime.UtcNow.Ticks);
                        lastData = Environment.TickCount64;
                    }
                    AudioNative.Check(AudioNative.waveInAddBuffer(handle, buffer.Header, AudioBuffer.HeaderSize), "继续监听");
                }
                if (Environment.TickCount64 - lastData > 10000) throw new InvalidOperationException("麦克风已超过 10 秒未返回数据，请检查设备连接和麦克风权限。");
                cancel.WaitHandle.WaitOne(10);
            }
        }
        catch (Exception ex) { if (!cancel.IsCancellationRequested) failure = ex.Message; }
        finally
        {
            if (handle != IntPtr.Zero) AudioNative.waveInReset(handle);
            foreach (var buffer in buffers)
            {
                if (handle != IntPtr.Zero) AudioNative.waveInUnprepareHeader(handle, buffer.Header, AudioBuffer.HeaderSize);
                buffer.Dispose();
            }
            if (handle != IntPtr.Zero) AudioNative.waveInClose(handle);
            Volatile.Write(ref _level, -100);
        }
        lock (_gate) if (generation != _captureGeneration || cancel.IsCancellationRequested) return;
        if (failure != null) CaptureError?.Invoke(failure);
    }
    public void Play(string path, string? outputDeviceId, double volumePercent)
    {
        ThrowIfDisposed();
        Stop();
        uint device = Resolve(outputDeviceId, false);
        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            _playCancel = cancellation;
            _volume = Math.Clamp(volumePercent, 0, 100);
            _playing = true;
            _paused = false;
            _duration = _positionBase = 0;
            _lastPositionBytes = 0;
            _positionWrapBytes = 0;
            _seek = null;
            long generation = ++_playGeneration;
            _playTask = Task.Factory.StartNew(() => PlaybackLoop(path, device, cancellation.Token, generation), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }
    private void PlaybackLoop(string path, uint device, CancellationToken cancel, long generation)
    {
        IntPtr handle = IntPtr.Zero;
        var buffers = new List<AudioBuffer>();
        bool completed = false;
        string? failure = null;
        try
        {
            using var decoder = new AudioDecoder(path);
            if (cancel.IsCancellationRequested) return;
            var format = decoder.Format;
            AudioNative.Check(AudioNative.waveOutOpen(out handle, device, ref format, IntPtr.Zero, IntPtr.Zero, 0), "打开播放设备");
            lock (_gate)
            {
                _output = handle;
                _duration = decoder.Duration;
                _bytesPerSecond = format.AverageBytesPerSecond;
                ApplyVolume();
                if (_paused) AudioNative.Check(AudioNative.waveOutPause(handle), "暂停播放");
            }
            bool eof = false;
            long lastProgress = Environment.TickCount64;
            while (!cancel.IsCancellationRequested)
            {
                double? seek;
                bool paused;
                lock (_gate) { seek = _seek; _seek = null; paused = _paused; }
                if (seek.HasValue)
                {
                    double destination = decoder.Duration > 0 ? Math.Clamp(seek.Value, 0, decoder.Duration) : Math.Max(0, seek.Value);
                    lock (_gate)
                    {
                        AudioNative.Check(AudioNative.waveOutReset(handle), "定位播放位置");
                        ClearOutputBuffers(handle, buffers);
                        decoder.Seek(destination);
                        _positionBase = destination;
                        _lastPositionBytes = 0;
                        _positionWrapBytes = 0;
                        if (_paused) AudioNative.Check(AudioNative.waveOutPause(handle), "暂停播放");
                    }
                    eof = false;
                    lastProgress = Environment.TickCount64;
                }
                for (int i = buffers.Count - 1; i >= 0; i--)
                {
                    if ((buffers[i].State.Flags & AudioNative.Done) == 0) continue;
                    AudioNative.Check(AudioNative.waveOutUnprepareHeader(handle, buffers[i].Header, AudioBuffer.HeaderSize), "释放播放缓冲");
                    buffers[i].Dispose();
                    buffers.RemoveAt(i);
                    lastProgress = Environment.TickCount64;
                }
                if (!paused)
                {
                    // At most four decoder samples are queued. Even long playlists use bounded memory.
                    while (buffers.Count < 4 && !eof && !cancel.IsCancellationRequested)
                    {
                        byte[]? data = decoder.Read();
                        if (data == null) { eof = true; break; }
                        if (data.Length == 0) continue;
                        var buffer = new AudioBuffer(data.Length, data);
                        buffers.Add(buffer);
                        AudioNative.Check(AudioNative.waveOutPrepareHeader(handle, buffer.Header, AudioBuffer.HeaderSize), "准备播放缓冲");
                        AudioNative.Check(AudioNative.waveOutWrite(handle, buffer.Header, AudioBuffer.HeaderSize), "播放音频");
                    }
                    if (eof && buffers.Count == 0) { completed = true; break; }
                    if (Environment.TickCount64 - lastProgress > 15000) throw new InvalidOperationException("播放设备长时间没有响应，请检查蓝牙或扬声器连接。");
                }
                else lastProgress = Environment.TickCount64;
                cancel.WaitHandle.WaitOne(5);
            }
        }
        catch (Exception ex) { if (!cancel.IsCancellationRequested) failure = ex.Message; }
        finally
        {
            lock (_gate)
            {
                if (handle != IntPtr.Zero) AudioNative.waveOutReset(handle);
                ClearOutputBuffers(handle, buffers);
                if (handle != IntPtr.Zero) AudioNative.waveOutClose(handle);
                _output = IntPtr.Zero;
                _playing = _paused = false;
                if (completed) _positionBase = _duration;
            }
        }
        lock (_gate) if (generation != _playGeneration || cancel.IsCancellationRequested) return;
        if (!cancel.IsCancellationRequested)
        {
            if (failure != null) PlaybackError?.Invoke(failure);
            else if (completed) PlaybackEnded?.Invoke();
        }
    }
    private static void ClearOutputBuffers(IntPtr handle, List<AudioBuffer> buffers)
    {
        foreach (var buffer in buffers)
        {
            if (handle != IntPtr.Zero) AudioNative.waveOutUnprepareHeader(handle, buffer.Header, AudioBuffer.HeaderSize);
            buffer.Dispose();
        }
        buffers.Clear();
    }
    public void Pause()
    {
        lock (_gate) { _paused = true; if (_output != IntPtr.Zero) AudioNative.Check(AudioNative.waveOutPause(_output), "暂停播放"); }
    }
    public void Resume()
    {
        lock (_gate) { _paused = false; if (_output != IntPtr.Zero) AudioNative.Check(AudioNative.waveOutRestart(_output), "继续播放"); }
    }
    public void Stop()
    {
        CancellationTokenSource? cancel;
        Task? task;
        lock (_gate) { cancel = _playCancel; task = _playTask; _playCancel = null; _playTask = null; _playGeneration++; }
        cancel?.Cancel();
        if (task != null && Task.CurrentId != task.Id) task.GetAwaiter().GetResult();
        cancel?.Dispose();
        lock (_gate) { _playing = _paused = false; _positionBase = 0; _seek = null; }
    }
    public void Seek(double seconds)
    {
        lock (_gate)
        {
            if (!_playing) return;
            double requested = Math.Max(0, double.IsFinite(seconds) ? seconds : 0);
            // Decoder initialization is asynchronous. Preserve seeks issued immediately after Play
            // (for example, changing the output device) and clamp when metadata is available.
            _seek = _duration > 0 ? Math.Min(requested, _duration) : requested;
        }
    }
    public void SetVolume(double percent)
    {
        lock (_gate) { _volume = Math.Clamp(double.IsFinite(percent) ? percent : 0, 0, 100); ApplyVolume(); }
    }
    private void ApplyVolume()
    {
        if (_output == IntPtr.Zero) return;
        uint value = (uint)(_volume * 65535 / 100);
        AudioNative.Check(AudioNative.waveOutSetVolume(_output, value | value << 16), "设置播放音量");
    }
    private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(AudioEngine)); }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopMonitoring();
        Stop();
    }
}
