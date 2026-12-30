using System;

namespace DeejNG.Services
{
    // Windows reports a session's mute state asynchronously, after every volume set as well as
    // after real mute changes. A report sent for a volume set made just before a local mute
    // (hardware button, inline mute, mute click) can arrive after it and carry the old state.
    // Taking it would flip the channel back, and the next slider frame would then write that
    // stale state to the session. So a report that contradicts a recent local change is ignored;
    // Windows sends a fresh report for the local change itself, which agrees with it.
    public sealed class ExternalMuteGuard
    {
        public static readonly TimeSpan DefaultWindow = TimeSpan.FromMilliseconds(750);

        private readonly TimeSpan _window;
        private DateTime _lastLocalChange = DateTime.MinValue;

        public ExternalMuteGuard(TimeSpan? window = null)
        {
            _window = window ?? DefaultWindow;
        }

        public void RecordLocalChange(DateTime now) => _lastLocalChange = now;

        public bool ShouldAccept(bool reportedMute, bool currentMute, DateTime now)
        {
            if (reportedMute == currentMute) return true;
            return now - _lastLocalChange >= _window;
        }
    }
}
