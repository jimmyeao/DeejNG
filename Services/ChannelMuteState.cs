using DeejNG.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DeejNG.Services
{
    // Mute state of every target on one slider. Muting from DeejNG covers the whole slider;
    // Windows reports mutes per app, and those must stay with that app. The slider only counts
    // as muted when all of its targets are.
    public sealed class ChannelMuteState
    {
        // State of any target without its own entry, including ones added later
        private bool _all;
        private readonly Dictionary<string, bool> _reported = new(StringComparer.OrdinalIgnoreCase);

        public void SetAll(bool muted)
        {
            _all = muted;
            _reported.Clear();
        }

        public void SetTarget(AudioTarget target, bool muted) => _reported[Key(target)] = muted;

        // Forgets targets that are no longer on the slider, so a stale state can't come back with them
        public void Retain(IEnumerable<AudioTarget> targets)
        {
            var keys = targets.Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in _reported.Keys.Where(k => !keys.Contains(k)).ToList())
            {
                _reported.Remove(key);
            }
        }

        public bool IsTargetMuted(AudioTarget target) =>
            _reported.TryGetValue(Key(target), out var muted) ? muted : _all;

        public int MutedCount(IReadOnlyCollection<AudioTarget> targets) => targets.Count(IsTargetMuted);

        public bool IsMuted(IReadOnlyCollection<AudioTarget> targets) =>
            targets.Count == 0 ? _all : targets.All(IsTargetMuted);

        // Mute state a slider move should write to a target; null leaves the target's own alone.
        // Apps on a slider that isn't fully muted keep whatever Windows has for them.
        public bool? ForSliderMove(AudioTarget target, IReadOnlyCollection<AudioTarget> targets)
        {
            if (IsMuted(targets)) return true;
            return IsNamedApp(target) ? null : IsTargetMuted(target);
        }

        public static bool IsNamedApp(AudioTarget target)
        {
            if (target.IsInputDevice || target.IsOutputDevice) return false;

            var name = target.Name?.Trim().ToLowerInvariant();
            return !string.IsNullOrEmpty(name) && name != "system" && name != "unmapped" && name != "current";
        }

        private static string Key(AudioTarget target)
        {
            var kind = target.IsInputDevice ? "in:" : target.IsOutputDevice ? "out:" : "app:";
            return kind + target.Name?.Trim();
        }
    }
}
