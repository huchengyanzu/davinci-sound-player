using System;
using System.IO;
using System.Linq;

namespace DavinciMusic;

public static class BundledAudio
{
    public static void EnsureAvailable(PlayerSettings settings, string settingsDirectory)
    {
        var names = new[] { "敲门声.mp3", "咳嗽声.mp3", "滴滴滴.mp3" };
        var directory = Path.Combine(settingsDirectory, "DefaultAudio");
        Directory.CreateDirectory(directory);
        var paths = names.Select(name => Path.Combine(directory, name)).ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            if (File.Exists(paths[i])) continue;
            using var resource = typeof(BundledAudio).Assembly.GetManifestResourceStream("DefaultAudio." + names[i])
                ?? throw new InvalidDataException("缺少内置音频：" + names[i]);
            var temporary = paths[i] + ".tmp";
            using (var output = File.Create(temporary)) resource.CopyTo(output);
            File.Move(temporary, paths[i], true);
        }

        // Seed once, including upgrades; a user's later playlist removals must persist.
        if (settings.DefaultAudioAdded) return;
        var tracks = paths.Select(path => new SavedTrack(path, AudioEngine.Probe(path).DurationSeconds)).ToArray();
        foreach (var track in tracks)
            if (!settings.Tracks.Any(existing => existing != null && string.Equals(existing.Path, track.Path, StringComparison.OrdinalIgnoreCase)))
                settings.Tracks.Add(track);
        settings.DefaultAudioAdded = true;
    }
}
