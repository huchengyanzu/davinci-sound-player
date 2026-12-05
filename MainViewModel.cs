using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Windows.Data;

namespace DavinciMusic;

public abstract class ObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    { if (EqualityComparer<T>.Default.Equals(field, value)) return false; field = value; Raise(name); return true; }
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
public sealed class TrackItem : ObservableModel
{
    private PinyinSearch? _pinyinSearch;
    public bool MatchesSearch(string query) => Title.Contains(query, StringComparison.OrdinalIgnoreCase) || (_pinyinSearch ??= new PinyinSearch(Title)).Matches(query);
    private bool _isCurrent;
    private int _index;
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Duration => DurationSeconds > 0 ? MainViewModel.FormatTime(DurationSeconds) : "未知时长";
    public double DurationSeconds { get; set; }
    public string Source { get; init; } = "";
    public string Color { get; init; } = "#A78BFA";
    public int Index { get => _index; set => Set(ref _index, value); }
    public bool IsCurrent { get => _isCurrent; set => Set(ref _isCurrent, value); }
}
public sealed class DeviceItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Icon { get; init; } = "\uE7F5";
    public string Status { get; init; } = "";
    public bool IsSelected { get; init; }
    public bool IsConnected { get; init; }
    public bool IsBluetoothDiscovery { get; init; }
}
public sealed record ActivityItem(string Time, string Title, string Detail);

public sealed class MainViewModel : ObservableModel, IDisposable
{
    public static readonly string AudioFileFilter = "音频文件|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.wma;*.mp4;*.aif;*.aiff;*.ogg;*.opus|所有文件|*.*";
    private readonly Dispatcher _dispatcher;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly AudioEngine _audio = new();
    private readonly PowerAwakeService _power = new();
    private readonly SettingsStore _store;
    private readonly TriggerGate _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<TrackItem> _queue = new();
    private readonly Dictionary<string, double> _calibrations;
    private readonly List<BluetoothDeviceInfo> _bluetooth = new();
    private readonly Random _random = new();
    private string _inputId, _outputId, _toast = "", _captureError = "", _playerError = "", _saveError = "", _powerError = "", _deviceNotice = "";
    private double _threshold, _volume, _progress, _currentLevel, _referenceLevel = 65, _saveAt, _nextRefresh, _nextCaptureRetry;
    private int _cooldownSeconds, _triggerHoldMs, _triggerCount, _queuePosition;
    private bool _isListening, _isPlaying, _paused, _sessionActive, _isRandom, _playWholeList, _listenRequested = true;
    private bool _initialized, _disposed, _dirty, _scanning, _refreshing, _importing, _updatingDevices;
    private readonly bool _defaultAudioAdded;
    private TrackItem? _current;
    private long _playGeneration, _captureGeneration;
    private double _captureStarted;
    private AudioDevice? _selectedInputDevice;
    public ObservableCollection<TrackItem> Tracks { get; } = new();
    public ListCollectionView FilteredTracks { get; }
    private string _searchQuery = "";
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (!Set(ref _searchQuery, value ?? "")) return;
            FilteredTracks.Refresh();
            Raise(nameof(HasSearch));
        }
    }
    public bool HasSearch => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool NoSearchResults => Tracks.Count > 0 && FilteredTracks.Count == 0;
    public string SearchResultText => HasSearch ? $"找到 {FilteredTracks.Count} 首 / 共 {Tracks.Count} 首" : $"共 {Tracks.Count} 首";
    public ObservableCollection<DeviceItem> Devices { get; } = new();
    public ObservableCollection<AudioDevice> InputDevices { get; } = new();
    public ObservableCollection<ActivityItem> Activities { get; } = new();

    public MainViewModel(string? settingsDirectory = null)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        // A dedicated view keeps search separate from playback order and dashboard previews.
        FilteredTracks = new ListCollectionView(Tracks);
        FilteredTracks.Filter = item => item is TrackItem track && track.MatchesSearch(SearchQuery.Trim());
        ((System.Collections.Specialized.INotifyCollectionChanged)FilteredTracks).CollectionChanged += (_, _) => { Raise(nameof(SearchResultText)); Raise(nameof(NoSearchResults)); };
        _store = new(settingsDirectory);
        var settings = _store.Load();
        try { BundledAudio.EnsureAvailable(settings, Path.GetDirectoryName(_store.FilePath)!); }
        catch (Exception ex) { _saveError = "内置音频准备失败：" + ex.Message; Toast = _saveError; }
        _defaultAudioAdded = settings.DefaultAudioAdded;
        _threshold = settings.Threshold; _volume = settings.Volume; _isRandom = settings.IsRandom;
        _playWholeList = settings.PlayWholeList; _cooldownSeconds = settings.CooldownSeconds;
        _triggerHoldMs = settings.TriggerHoldMs; _inputId = settings.InputId; _outputId = settings.OutputId;
        _calibrations = settings.Calibrations.Where(x => double.IsFinite(x.Value)).ToDictionary(x => x.Key, x => x.Value);
        foreach (var track in settings.Tracks.Where(t => t != null && !string.IsNullOrWhiteSpace(t.Path)).DistinctBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
            Tracks.Add(CreateTrack(track.Path, double.IsFinite(track.DurationSeconds) ? Math.Max(0, track.DurationSeconds) : 0));
        Tracks.CollectionChanged += (_, _) => { UpdateTrackIndices(); ScheduleSave(); Raise(nameof(StateDescription)); Raise(nameof(SearchResultText)); Raise(nameof(NoSearchResults)); };
        UpdateTrackIndices();
        SelectCurrent(Tracks.FirstOrDefault(t => string.Equals(t.Source, settings.CurrentPath, StringComparison.OrdinalIgnoreCase)) ?? Tracks.FirstOrDefault());
        _audio.PlaybackEnded += () => { var generation = Interlocked.Read(ref _playGeneration); Dispatch(() => { if (generation == _playGeneration) PlaybackFinished(); }); };
        _audio.PlaybackError += message => { var generation = Interlocked.Read(ref _playGeneration); Dispatch(() => { if (generation == _playGeneration) PlaybackFailed(message); }); };
        _audio.CaptureError += message => { var generation = Interlocked.Read(ref _captureGeneration); Dispatch(() => { if (generation == _captureGeneration) CaptureFailed(message); }); };
        if (_store.LoadWarning.Length > 0) { _saveError = _store.LoadWarning; Toast = _saveError; }
    }

    public double Threshold { get => _threshold; set { if (Set(ref _threshold, Math.Clamp(value, 30, 100))) { _gate.ResetHold(); ScheduleSave(); Raise(nameof(ThresholdText)); Raise(nameof(StateDescription)); } } }
    public double CurrentLevel { get => _currentLevel; private set { if (Set(ref _currentLevel, value)) Raise(nameof(LevelText)); } }
    public string LevelText => IsListening ? CurrentLevel.ToString("0") : "—";
    public string ThresholdText => Threshold.ToString("0");
    public bool IsListening { get => _isListening; private set { if (Set(ref _isListening, value)) { Raise(nameof(ListeningLabel)); Raise(nameof(LevelText)); } } }
    public bool IsPlaying { get => _isPlaying; private set { if (Set(ref _isPlaying, value)) Raise(nameof(PlayerStatus)); } }
    public string ListeningLabel => IsListening ? "正在监听" : !_initialized ? "尚未开始" : _listenRequested ? "等待麦克风" : "监听已暂停";
    public string ListenButtonLabel => _listenRequested ? "暂停监听" : "开始监听";
    public bool IsCalibrated => _calibrations.ContainsKey(_inputId);
    public string MeterKind => IsCalibrated ? "估算分贝 · 已校准" : "相对音量 · 未校准";
    public double RawDbfs => _audio.LevelDbfs;
    public double CalibrationOffset => _calibrations.TryGetValue(_inputId, out var offset) ? offset : 100;
    public double ReferenceLevel { get => _referenceLevel; set => Set(ref _referenceLevel, Math.Clamp(value, 30, 110)); }
    public string CalibrationStatus => IsCalibrated ? $"当前麦克风已校准 · 偏移 {CalibrationOffset:0.0} dB" : "尚未校准 · 阈值使用相对音量刻度";
    public string StateDescription => _sessionActive ? (_paused ? "播放已暂停，可继续或停止本轮" : "正在播放 · 持续监听，不重复触发")
        : !IsListening ? (_captureError.Length > 0 ? "麦克风不可用 · 请在音频设备页检查输入" : "点击开始监听，等待下一次声音")
        : Tracks.Count == 0 ? "请先添加音乐或提示音，再开始声音触发"
        : _gate.CooldownRemaining(_clock.Elapsed.TotalSeconds) > 0 ? $"冷却中 · 还需 {Math.Ceiling(_gate.CooldownRemaining(_clock.Elapsed.TotalSeconds))} 秒"
        : !_gate.IsArmed ? "等待声音回落到阈值以下，再接受新触发"
        : $"达到 {Threshold:0} dB 并持续 {TriggerHoldMs} 毫秒后播放";
    public string NowTitle => _current?.Title ?? "等一首喜欢的声音";
    public string NowArtist => _current?.Artist ?? "添加音乐或提示音，开启声音回应";
    public string NowDuration => _current?.Duration ?? "00:00";
    public double DurationSeconds => Math.Max(1, _audio.DurationSeconds > 0 && _sessionActive ? _audio.DurationSeconds : _current?.DurationSeconds ?? 0);
    public bool CanSeek => _sessionActive && DurationSeconds > 1;
    public double Progress
    {
        get => _progress;
        set
        {
            if (!_sessionActive) return;
            try { _audio.Seek(Math.Clamp(value, 0, DurationSeconds)); UpdateProgress(value); }
            catch (Exception ex) { NotifyError("定位播放进度失败", ex.Message); }
        }
    }
    public string ElapsedText => FormatTime(_progress);
    public double Volume { get => _volume; set { if (Set(ref _volume, Math.Clamp(value, 0, 100))) { _audio.SetVolume(_volume); ScheduleSave(); } } }
    public bool IsRandom { get => _isRandom; set { if (Set(ref _isRandom, value)) ScheduleSave(); } }
    public bool PlayWholeList { get => _playWholeList; set { if (Set(ref _playWholeList, value)) ScheduleSave(); } }
    public int CooldownSeconds { get => _cooldownSeconds; set { if (Set(ref _cooldownSeconds, Math.Clamp(value, 1, 60))) ScheduleSave(); } }
    public int TriggerHoldMs { get => _triggerHoldMs; set { if (Set(ref _triggerHoldMs, Math.Clamp(value, 100, 5000))) { _gate.ResetHold(); ScheduleSave(); Raise(nameof(StateDescription)); } } }
    public string SelectedInput => _selectedInputDevice?.Name ?? "等待可用的麦克风";
    public AudioDevice? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (_updatingDevices || value == null) return;
            if (Set(ref _selectedInputDevice, value))
            {
                var changed = _inputId != value.Id; _inputId = value.Id; Raise(nameof(SelectedInput));
                Raise(nameof(MeterKind)); Raise(nameof(CalibrationStatus));
                if (changed) { _gate.ResetHold(); ScheduleSave(); if (_initialized && _listenRequested) StartListening(); }
            }
        }
    }
    public string SelectedOutput => Devices.FirstOrDefault(d => !d.IsBluetoothDiscovery && d.Id == _outputId)?.Name ?? "所选输出设备不可用";
    public string TrackCountText => $"{Tracks.Count} 首音频";
    public string TotalDurationText => $"共 {FormatTime(Tracks.Sum(t => t.DurationSeconds))}" + (Tracks.Any(t => t.DurationSeconds <= 0) ? " · 部分时长未知" : "");
    public string ScanLabel => _scanning ? "正在扫描…" : "扫描蓝牙设备";
    public string DeviceNotice => _deviceNotice.Length > 0 ? _deviceNotice : "选择已连接输出设备；未配对设备通过 Windows 蓝牙设置连接。";
    public string InputStatus => _captureError.Length > 0 ? _captureError : IsListening ? "麦克风已连接 · 实时声音仅用于计算音量，不保存录音" : "选择麦克风；权限关闭时可点击下方按钮打开设置";
    public string PowerStatus => _power.IsActive ? "已阻止电脑自动休眠" : _powerError.Length > 0 ? "防休眠请求失败" : "尚未启用防休眠";
    public bool KeepAwake => _power.IsActive;
    public string SessionText => $"本次运行 {(int)_clock.Elapsed.TotalHours:00}:{_clock.Elapsed:mm\\:ss}";
    public string TriggerCountText => $"{_triggerCount} 次触发";
    public string PlayerStatus => _playerError.Length > 0 ? "播放出错 · 请重新选择音频" : _sessionActive ? (_paused ? "播放已暂停" : "正在播放 · 本地音频") : "等待下一次声音";
    public string StatusSummary => _saveError.Length > 0 ? "设置尚未保存，请检查目录权限" : _powerError.Length > 0 ? _powerError : _captureError.Length > 0 ? "麦克风不可用 · 请检查设备与权限" : _listenRequested ? "本地运行 · 全天候声音监听" : "本地运行 · 监听已暂停";
    public string Toast { get => _toast; private set => Set(ref _toast, value); }
    public string SettingsPath => _store.FilePath;
    public bool IsImporting { get => _importing; private set => Set(ref _importing, value); }

    public async Task InitializeAsync()
    {
        if (_initialized || _disposed) return;
        _initialized = true;
        try { _power.Start(); } catch (Exception ex) { _powerError = ex.Message; NotifyError("无法阻止休眠", ex.Message); }
        Raise(nameof(PowerStatus)); Raise(nameof(KeepAwake)); Raise(nameof(StatusSummary));
        await RefreshAudioDevicesAsync();
        if (!_disposed && _listenRequested) StartListening();
    }
    public void ToggleListening()
    {
        _listenRequested = !_listenRequested;
        Raise(nameof(ListenButtonLabel));
        if (!_listenRequested) { Interlocked.Increment(ref _captureGeneration); _audio.StopMonitoring(); IsListening = false; _captureError = ""; _gate.ResetHold(); }
        else StartListening();
        Raise(nameof(ListeningLabel)); Raise(nameof(StateDescription)); Raise(nameof(InputStatus)); Raise(nameof(StatusSummary));
    }
    private void StartListening()
    {
        if (_disposed) return;
        _nextCaptureRetry = _clock.Elapsed.TotalSeconds + 5;
        try
        {
            Interlocked.Increment(ref _captureGeneration);
            _captureStarted = _clock.Elapsed.TotalSeconds;
            _audio.StartMonitoring(_inputId);
            IsListening = true; _gate.ResetHold();
        }
        catch (Exception ex) { CaptureFailed(ex.Message); }
        Raise(nameof(InputStatus)); Raise(nameof(StateDescription)); Raise(nameof(StatusSummary));
    }
    private void CaptureFailed(string message)
    {
        IsListening = false; _gate.ResetHold();
        // A retry is still the same outage until fresh microphone data arrives.
        var firstFailure = _captureError.Length == 0;
        _captureError = message;
        if (firstFailure) NotifyError("麦克风不可用", message);
        _nextCaptureRetry = _clock.Elapsed.TotalSeconds + 5;
        Raise(nameof(InputStatus)); Raise(nameof(StateDescription)); Raise(nameof(StatusSummary));
    }
    public void ManualTrigger()
    {
        if (_sessionActive) { Toast = "本轮仍在播放，可先点击停止，再开始新一轮。"; return; }
        if (Tracks.Count == 0) { Toast = "请先添加音乐或提示音。"; return; }
        StartSession(ChooseTriggerTrack(), false);
    }
    private TrackItem ChooseTriggerTrack()
    {
        if (IsRandom) return Tracks[_random.Next(Tracks.Count)];
        if (PlayWholeList || _current == null) return Tracks[0];
        return _current;
    }
    public void TogglePlayback()
    {
        if (!_sessionActive) { if (_current != null) StartSession(_current, false); else Toast = "请先添加音频。"; return; }
        try { if (_paused) _audio.Resume(); else _audio.Pause(); _paused = !_paused; IsPlaying = !_paused; Raise(nameof(StateDescription)); Raise(nameof(PlayerStatus)); }
        catch (Exception ex) { PlaybackFailed(ex.Message); }
    }
    public void StopPlayback()
    {
        Interlocked.Increment(ref _playGeneration);
        _audio.Stop(); _sessionActive = false; IsPlaying = false; _paused = false;
        _queue.Clear(); UpdateProgress(0); _gate.PlaybackFinished(_clock.Elapsed.TotalSeconds, CooldownSeconds);
        RaisePlaybackState();
    }
    public void NextTrack() => Navigate(1);
    public void PreviousTrack() => Navigate(-1);
    private void Navigate(int direction)
    {
        if (Tracks.Count == 0) { Toast = "请先添加音频。"; return; }
        var index = _current == null ? 0 : Tracks.IndexOf(_current);
        TrackItem next;
        if (IsRandom && Tracks.Count > 1) { var choices = Tracks.Where(t => t != _current).ToList(); next = choices[_random.Next(choices.Count)]; }
        else next = Tracks[(Math.Max(0, index) + direction + Tracks.Count) % Tracks.Count];
        StartSession(next, false);
    }
    public void SelectTrack(TrackItem track, bool play = true) { if (!Tracks.Contains(track)) return; if (play) StartSession(track, false); else { StopPlayback(); SelectCurrent(track); } }
    private void StartSession(TrackItem first, bool automatic)
    {
        if (!Devices.Any(d => !d.IsBluetoothDiscovery && d.Id == _outputId)) { NotifyError("输出不可用", "请在音频设备页选择一个已连接的扬声器或耳机。"); return; }
        Interlocked.Increment(ref _playGeneration);
        _audio.Stop(); _queue.Clear(); _queue.Add(first);
        if (PlayWholeList)
        {
            if (IsRandom)
            {
                var remaining = Tracks.Where(t => t != first).ToList();
                for (var i = remaining.Count - 1; i > 0; i--) { var j = _random.Next(i + 1); (remaining[i], remaining[j]) = (remaining[j], remaining[i]); }
                _queue.AddRange(remaining);
            }
            else { var start = Tracks.IndexOf(first); for (var i = 1; i < Tracks.Count; i++) _queue.Add(Tracks[(start + i) % Tracks.Count]); }
        }
        _queuePosition = 0; _sessionActive = true; _paused = false; _gate.PlaybackStarted();
        if (automatic) { _triggerCount++; Raise(nameof(TriggerCountText)); AddActivity("声音触发", $"{CurrentLevel:0} dB / 阈值 {Threshold:0} dB"); }
        PlayQueuedTrack();
    }
    private void PlayQueuedTrack()
    {
        if (!_sessionActive || _disposed) return;
        while (_queuePosition < _queue.Count)
        {
            var track = _queue[_queuePosition];
            if (!Tracks.Contains(track)) { _queuePosition++; continue; }
            try
            {
                if (!File.Exists(track.Source)) throw new FileNotFoundException("文件已移动或删除，请重新添加。", track.Source);
                Interlocked.Increment(ref _playGeneration);
                SelectCurrent(track); _playerError = "";
                _audio.Play(track.Source, _outputId, Volume); IsPlaying = true; RaisePlaybackState(); return;
            }
            catch (Exception ex) { _playerError = ex.Message; NotifyError("无法播放「" + track.Title + "」", ex.Message); _queuePosition++; }
        }
        FinishSession();
    }
    private void PlaybackFinished()
    {
        if (!_sessionActive || _paused || _audio.IsPlaying) return;
        _queuePosition++; PlayQueuedTrack();
    }
    private void PlaybackFailed(string message)
    {
        if (!_sessionActive) return;
        _playerError = message; NotifyError("播放失败", message);
        // Device loss is never followed by automatic fallback to an unexpected speaker.
        _audio.Stop(); _sessionActive = false; IsPlaying = false; _paused = false; _queue.Clear();
        _gate.PlaybackFinished(_clock.Elapsed.TotalSeconds, CooldownSeconds); RaisePlaybackState();
    }
    private void FinishSession()
    {
        _audio.Stop(); _sessionActive = false; IsPlaying = false; _paused = false;
        var finishedIndex = _current == null ? -1 : Tracks.IndexOf(_current);
        _queue.Clear(); _gate.PlaybackFinished(_clock.Elapsed.TotalSeconds, CooldownSeconds);
        if (Tracks.Count > 0 && !PlayWholeList && !IsRandom) SelectCurrent(Tracks[(finishedIndex + 1) % Tracks.Count]);
        else UpdateProgress(0);
        RaisePlaybackState(); ScheduleSave();
    }
    private void SelectCurrent(TrackItem? track)
    {
        _current = track; foreach (var t in Tracks) t.IsCurrent = t == track;
        UpdateProgress(0); Raise(nameof(NowTitle)); Raise(nameof(NowArtist)); Raise(nameof(NowDuration)); Raise(nameof(DurationSeconds)); ScheduleSave();
    }
    private void RaisePlaybackState() { Raise(nameof(StateDescription)); Raise(nameof(PlayerStatus)); Raise(nameof(CanSeek)); Raise(nameof(DurationSeconds)); }
    private void UpdateProgress(double value) { if (Set(ref _progress, Math.Max(0, value), nameof(Progress))) Raise(nameof(ElapsedText)); }
    public void RemoveTrack(TrackItem track)
    {
        if (!Tracks.Contains(track)) return;
        var index = Tracks.IndexOf(track);
        if (_current == track) { StopPlayback(); Tracks.Remove(track); SelectCurrent(Tracks.Count > 0 ? Tracks[Math.Min(index, Tracks.Count - 1)] : null); }
        else { Tracks.Remove(track); var qi = _queue.IndexOf(track); if (qi >= 0) { _queue.RemoveAt(qi); if (qi < _queuePosition) _queuePosition--; } }
        Toast = "已从列表移除「" + track.Title + "」，音频文件保留。";
    }
    public void MoveTrack(TrackItem track, int delta) { var i = Tracks.IndexOf(track); if (i >= 0) Tracks.Move(i, Math.Clamp(i + delta, 0, Tracks.Count - 1)); }
    public async Task AddLocalFilesAsync(string[] paths)
    {
        if (IsImporting) { Toast = "正在读取音频，请稍候。"; return; }
        IsImporting = true;
        var added = 0; var failed = new List<string>();
        try
        {
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_disposed) break;
                if (Tracks.Any(t => string.Equals(t.Source, path, StringComparison.OrdinalIgnoreCase))) continue;
                try
                {
                    var info = await Task.Run(() => AudioEngine.Probe(path), _lifetime.Token);
                    if (_disposed) break;
                    var track = CreateTrack(Path.GetFullPath(path), info.DurationSeconds);
                    Tracks.Add(track); if (_current == null) SelectCurrent(track); added++;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { failed.Add(Path.GetFileName(path) + "：" + ex.Message); AddActivity("音频导入失败", failed[^1]); }
            }
            Toast = $"已添加 {added} 首音频。" + (failed.Count > 0 ? $" {failed.Count} 个文件不可用：{failed[0]}" : "");
        }
        finally { IsImporting = false; }
    }
    public async Task RefreshAudioDevicesAsync()
    {
        if (_refreshing || _disposed) return;
        _refreshing = true;
        try
        {
            var result = await Task.Run(() => (Inputs: AudioEngine.GetInputDevices(), Outputs: AudioEngine.GetOutputDevices()));
            if (_disposed) return;
            _updatingDevices = true;
            if (!InputDevices.SequenceEqual(result.Inputs)) { InputDevices.Clear(); foreach (var input in result.Inputs) InputDevices.Add(input); }
            _selectedInputDevice = InputDevices.FirstOrDefault(i => i.Id == _inputId);
            _updatingDevices = false;
            Raise(nameof(SelectedInputDevice)); Raise(nameof(SelectedInput));
            Devices.Clear();
            foreach (var output in result.Outputs) Devices.Add(new() { Id = output.Id, Name = output.Name, Description = output.IsDefault ? "跟随 Windows 默认音频输出" : "已连接的音频输出设备", IsConnected = true, IsSelected = output.Id == _outputId, Status = output.Id == _outputId ? "当前输出" : "选择输出" });
            foreach (var bluetooth in _bluetooth) Devices.Add(new() { Id = bluetooth.Id, Name = bluetooth.Name, Description = (bluetooth.IsConnected ? "蓝牙已连接" : bluetooth.IsPaired ? "已配对，等待音频连接" : "附近可发现设备") + " · 通过系统设置管理", IsConnected = bluetooth.IsConnected, IsBluetoothDiscovery = true, Icon = "\uE702", Status = "系统配对 / 连接" });
            if (_sessionActive && !result.Outputs.Any(d => d.Id == _outputId)) PlaybackFailed("当前输出设备已断开，请重新连接或选择其他输出设备。");
            Raise(nameof(SelectedOutput));
        }
        catch (Exception ex) { _deviceNotice = ex.Message; Raise(nameof(DeviceNotice)); }
        finally { _updatingDevices = false; _refreshing = false; _nextRefresh = _clock.Elapsed.TotalSeconds + 5; }
    }
    public async Task ScanDevices()
    {
        if (_scanning || _disposed) return;
        _scanning = true; Raise(nameof(ScanLabel));
        try
        {
            var found = await BluetoothService.ScanAsync(_lifetime.Token);
            if (_disposed) return;
            _bluetooth.Clear(); _bluetooth.AddRange(found);
            _deviceNotice = found.Count == 0 ? "没有发现设备。请让音箱或耳机进入配对模式，或打开 Windows 蓝牙设置。" : $"发现 {found.Count} 台蓝牙设备。连接后，上方音频输出列表会自动刷新。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _deviceNotice = ex.Message; Toast = ex.Message; }
        finally { _scanning = false; Raise(nameof(ScanLabel)); Raise(nameof(DeviceNotice)); await RefreshAudioDevicesAsync(); }
    }
    public async Task SelectDeviceAsync(DeviceItem device)
    {
        if (device.IsBluetoothDiscovery) { BluetoothService.OpenSettings(); return; }
        if (device.Id == _outputId) return;
        var position = _progress; var active = _sessionActive; var paused = _paused;
        _outputId = device.Id; ScheduleSave();
        if (active && _current != null)
        {
            try { Interlocked.Increment(ref _playGeneration); _audio.Play(_current.Source, _outputId, Volume); _audio.Seek(position); if (paused) _audio.Pause(); }
            catch (Exception ex) { PlaybackFailed(ex.Message); await RefreshAudioDevicesAsync(); return; }
        }
        await RefreshAudioDevicesAsync(); Toast = "输出已切换为「" + device.Name + "」。";
    }
    public void Calibrate()
    {
        if (!IsListening || DateTime.UtcNow - _audio.LastCaptureUtc > TimeSpan.FromSeconds(1) || _audio.LevelDbfs < -85) { Toast = "请先连接麦克风，并在稳定、可测量的环境声下校准。"; return; }
        _calibrations[_inputId] = ReferenceLevel - _audio.LevelDbfs;
        _gate.ResetHold(); ScheduleSave(); Raise(nameof(MeterKind)); Raise(nameof(CalibrationStatus));
        Toast = "已保存此麦克风的校准值；读数为环境声级估算。";
    }
    public void ResetCalibration() { _calibrations.Remove(_inputId); _gate.ResetHold(); ScheduleSave(); Raise(nameof(MeterKind)); Raise(nameof(CalibrationStatus)); Toast = "已清除校准，恢复相对音量刻度。"; }
    public void ClearToast() => Toast = "";
    public void NotifyError(string title, string message) { Toast = title + "：" + message; AddActivity(title, message); }
    private void AddActivity(string title, string detail) { Activities.Insert(0, new(DateTime.Now.ToString("HH:mm:ss"), title, detail)); while (Activities.Count > 30) Activities.RemoveAt(Activities.Count - 1); }
    public void Tick()
    {
        if (_disposed) return;
        var now = _clock.Elapsed.TotalSeconds;
        if (_initialized)
        {
            if (IsListening)
            {
                if (now - _captureStarted > 3 && DateTime.UtcNow - _audio.LastCaptureUtc > TimeSpan.FromSeconds(3)) { Interlocked.Increment(ref _captureGeneration); _audio.StopMonitoring(); CaptureFailed("麦克风没有返回声音数据，正在尝试重新连接。"); }
                else
                {
                    CurrentLevel = Math.Clamp(_audio.LevelDbfs + CalibrationOffset, 0, 120);
                    if (_captureError.Length > 0 && DateTime.UtcNow - _audio.LastCaptureUtc < TimeSpan.FromSeconds(1))
                    {
                        _captureError = "";
                        Raise(nameof(InputStatus)); Raise(nameof(StatusSummary));
                    }
                }
            }
            else if (_listenRequested && now >= _nextCaptureRetry) StartListening();
            if (now >= _nextRefresh) { _nextRefresh = now + 5; _ = RefreshAudioDevicesAsync(); }
            if (_gate.Evaluate(now, CurrentLevel, Threshold, TriggerHoldMs, IsListening && Tracks.Count > 0, _sessionActive)) StartSession(ChooseTriggerTrack(), true);
            if (_sessionActive) UpdateProgress(_audio.PositionSeconds);
        }
        if (_dirty && now >= _saveAt) SaveSettings();
        Raise(nameof(SessionText)); Raise(nameof(StateDescription));
    }
    public void HandleResume() { if (_disposed) return; StopPlayback(); if (_listenRequested) StartListening(); _ = RefreshAudioDevicesAsync(); }
    private void UpdateTrackIndices() { for (var i = 0; i < Tracks.Count; i++) Tracks[i].Index = i + 1; Raise(nameof(TrackCountText)); Raise(nameof(TotalDurationText)); }
    private void ScheduleSave() { if (_disposed) return; _dirty = true; _saveAt = _clock.Elapsed.TotalSeconds + 0.75; }
    public void SaveSettings()
    {
        if (!_dirty) return;
        try
        {
            _store.Save(new() { Threshold = Threshold, Volume = Volume, IsRandom = IsRandom, PlayWholeList = PlayWholeList, CooldownSeconds = CooldownSeconds, TriggerHoldMs = TriggerHoldMs, InputId = _inputId, OutputId = _outputId, CurrentPath = _current?.Source ?? "", Tracks = Tracks.Select(t => new SavedTrack(t.Source, t.DurationSeconds)).ToList(), DefaultAudioAdded = _defaultAudioAdded, Calibrations = new(_calibrations) });
            _dirty = false; _saveError = ""; Raise(nameof(StatusSummary));
        }
        catch (Exception ex) { _saveAt = _clock.Elapsed.TotalSeconds + 10; _saveError = ex.Message; Raise(nameof(StatusSummary)); Toast = "设置保存失败：" + ex.Message; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        SaveSettings(); _disposed = true; _lifetime.Cancel();
        try { _audio.Dispose(); }
        finally { try { _power.Dispose(); } finally { _lifetime.Dispose(); } }
    }
    private void Dispatch(Action action) { if (!_disposed && !_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(() => { if (!_disposed) action(); }); }
    private static TrackItem CreateTrack(string path, double duration) => new() { Title = Path.GetFileNameWithoutExtension(path), Artist = Path.GetExtension(path).TrimStart('.').ToUpperInvariant() + " · 本地音频", DurationSeconds = duration, Source = path, Color = new[] { "#A78BFA", "#66BFA0", "#EAB774", "#72AADB" }[(StringComparer.OrdinalIgnoreCase.GetHashCode(path) & int.MaxValue) % 4] };
    public static string FormatTime(double seconds) => $"{(int)Math.Max(0, seconds) / 60:00}:{(int)Math.Max(0, seconds) % 60:00}";
}
