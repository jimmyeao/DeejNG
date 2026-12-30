using System;

namespace DeejNG.Services
{
    // Keeps only the newest serial slider frame and lets at most one UI update be queued for it.
    // Each frame holds every slider's absolute position, so skipping older ones loses nothing;
    // queueing every frame builds a backlog when volume calls into Audiosrv are slow.
    //
    // Button changes are a barrier: a hold layer must see the slider positions that arrived
    // before the press, and not those after it. TakeBeforeButton hands the caller the frames
    // up to that point and invalidates the update already queued, so a frame that arrives
    // after the button is applied by a new update queued behind the button's own.
    public sealed class SliderFrameCoalescer
    {
        private readonly object _lock = new();
        private string[]? _pending;
        private bool _drainQueued;
        private long _epoch;

        // Serial thread. Returns the token to queue a UI update with, or null when one is
        // already queued and will pick this frame up.
        public long? Offer(string[] frame)
        {
            ArgumentNullException.ThrowIfNull(frame);

            lock (_lock)
            {
                _pending = frame;
                if (_drainQueued) return null;

                _drainQueued = true;
                return _epoch;
            }
        }

        // UI thread, from the queued update. Null when there is nothing to apply, including
        // when a button change has since taken the frame and invalidated this update.
        public string[]? TakeForUpdate(long token)
        {
            lock (_lock)
            {
                if (token != _epoch) return null;

                _drainQueued = false;
                var frame = _pending;
                _pending = null;
                return frame;
            }
        }

        // Before queueing a button change: the frame (if any) that must be applied before it.
        public string[]? TakeBeforeButton()
        {
            lock (_lock)
            {
                _epoch++;
                _drainQueued = false;
                var frame = _pending;
                _pending = null;
                return frame;
            }
        }
    }
}
