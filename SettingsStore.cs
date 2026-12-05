using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace DavinciMusic;

public sealed class PlayerSettings
{
    public int Version { get; set; } = 1;
    public double Threshold { get; set; } = 65;
    public double Volume { get; set; } = 65;
    public bool IsRandom { get; set; }
    public bool PlayWholeList { get; set; }
    public int CooldownSeconds { get; set; } = 3;
    public int TriggerHoldMs { get; set; } = 200;
    public string InputId { get; set; } = "";
    public string OutputId { get; set; } = "";
    public string CurrentPath { get; set; } = "";
    public List<SavedTrack> Tracks { get; set; } = new();
    public bool DefaultAudioAdded { get; set; }
    public Dictionary<string, double> Calibrations { get; set; } = new();
}
public sealed record SavedTrack(string Path, double DurationSeconds);

public sealed class SettingsStore
{
    private readonly string _path;
    private bool _safeToSave = true;
    public string LoadWarning { get; private set; } = "";
    public string FilePath => _path;
    public SettingsStore(string? directory = null) => _path = Path.Combine(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DavinciMusic"), "settings.json");

    public PlayerSettings Load()
    {
        if (!File.Exists(_path)) return new();
        try
        {
            var settings = JsonSerializer.Deserialize<PlayerSettings>(File.ReadAllText(_path)) ?? throw new InvalidDataException("设置内容为空");
            if (settings.Version != 1) throw new InvalidDataException("设置版本不兼容");
            settings.Tracks ??= new(); settings.Calibrations ??= new();
            settings.InputId ??= ""; settings.OutputId ??= ""; settings.CurrentPath ??= "";
            settings.Threshold = double.IsFinite(settings.Threshold) ? Math.Clamp(settings.Threshold, 30, 100) : 65;
            settings.Volume = double.IsFinite(settings.Volume) ? Math.Clamp(settings.Volume, 0, 100) : 65;
            settings.CooldownSeconds = Math.Clamp(settings.CooldownSeconds, 1, 60);
            settings.TriggerHoldMs = Math.Clamp(settings.TriggerHoldMs, 100, 5000);
            return settings;
        }
        catch (Exception ex)
        {
            // Keep the original bytes before permitting a replacement settings file.
            try { File.Copy(_path, _path + ".backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"), false); }
            catch { _safeToSave = false; }
            LoadWarning = "设置读取失败，已使用默认值。" + (_safeToSave ? "原设置已备份。" : "原文件保留；为防止覆盖，暂不保存新设置。") + " " + ex.Message;
            return new();
        }
    }

    public void Save(PlayerSettings settings)
    {
        if (!_safeToSave) throw new IOException("无法备份原设置，请检查设置目录权限后重新打开软件。");
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, settings, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(true);
        }
        File.Move(temporary, _path, true);
    }
}
