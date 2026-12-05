using System;

namespace DavinciMusic;

/// <summary>Monotonic-time trigger gate shared by live input and deterministic checks.</summary>
public sealed class TriggerGate
{
    private double? _aboveSince;
    private double _cooldownUntil;
    private bool _armed = true;
    public bool IsArmed => _armed;
    public double CooldownRemaining(double now) => Math.Max(0, _cooldownUntil - now);
    public void ResetHold() => _aboveSince = null;
    public void PlaybackStarted() { _armed = false; ResetHold(); }
    public void PlaybackFinished(double now, int cooldownSeconds) { _armed = false; _cooldownUntil = now + cooldownSeconds; ResetHold(); }
    public bool Evaluate(double now, double level, double threshold, int holdMilliseconds, bool listening, bool playbackBusy)
    {
        if (!listening || playbackBusy || now < _cooldownUntil || !double.IsFinite(level)) { ResetHold(); return false; }
        if (!_armed)
        {
            if (level < threshold) _armed = true;
            ResetHold(); return false;
        }
        if (level < threshold) { ResetHold(); return false; }
        _aboveSince ??= now;
        if (now - _aboveSince.Value + 0.00001 < holdMilliseconds / 1000.0) return false;
        PlaybackStarted();
        return true;
    }
}
