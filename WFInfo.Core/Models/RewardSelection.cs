using System;
using System.Diagnostics;
using System.Threading.Tasks;
using SkiaSharp;

namespace WFInfo
{
    // One immutable hit area and one independent click lifetime per reward screen.
    public sealed class RewardSelection
    {
        private static readonly TimeSpan ClosingGrace = TimeSpan.FromMilliseconds(600);
        private readonly RewardSlotLayout _layout;
        private readonly SKRectI _window;
        private readonly int _width, _top, _height;
        private readonly object _gate = new();
        private long _issued, _latestValid, _closingSince;
        private int _pending;
        private short _index; // No captured selection means reward A.
        private bool _closed;
        private TaskCompletionSource _drained;

        internal RewardSelection(RewardSlotLayout layout, SKRectI window, int width, int top, int height)
        {
            _layout = layout;
            _window = window;
            _width = width;
            _top = top;
            _height = height;
        }

        public int HitTest(int clickX, int clickY)
        {
            clickX -= _window.Left;
            clickY -= _window.Top;
            const int margin = 20;
            if (clickY < _top - margin || clickY >= _top + _height + margin)
                return -1;
            return _layout.HitTest(_window.Width / 2, _width, clickX);
        }

        public bool TryReserveClick(out long reservation)
        {
            lock (_gate)
            {
                reservation = 0;
                if (_closed) return false;
                reservation = ++_issued;
                _pending++;
                return true;
            }
        }

        public void CompleteClick(long reservation, int index)
        {
            lock (_gate)
            {
                if ((!_closed || (_drained != null && Stopwatch.GetElapsedTime(_closingSince) < ClosingGrace))
                    && reservation > _latestValid && index >= 0 && index < _layout.Count)
                {
                    _latestValid = reservation;
                    _index = (short)index;
                }
                if (--_pending == 0)
                    _drained?.TrySetResult();
            }
        }

        internal short CloseNow()
        {
            lock (_gate)
            {
                _closed = true;
                return _index;
            }
        }

        internal async Task<short> CloseAsync()
        {
            Task completion;
            lock (_gate)
            {
                _closed = true;
                if (_pending == 0) return _index;
                _closingSince = Stopwatch.GetTimestamp();
                _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = _drained.Task;
            }

            // DBMON must stay free to read the query replies while this completes.
            try { await completion.WaitAsync(ClosingGrace).ConfigureAwait(false); }
            catch (TimeoutException) { }

            lock (_gate)
            {
                _drained = null;
                return _index;
            }
        }
    }

    // Odd layouts use three centred candidate crops and even layouts use four.
    // Narrow the layout only when the filtered image, not OCR, shows blank outer crops.
    internal readonly record struct RewardSlotLayout(int FirstCrop, int Count, int CandidateCount)
    {
        public static RewardSlotLayout FromInk(int candidateCount, bool leftHasInk, bool rightHasInk) =>
            !leftHasInk && !rightHasInk
                ? new(1, candidateCount - 2, candidateCount)
                : new(0, candidateCount, candidateCount);

        public int GetLeft(int center, int fullWidth, int slot)
        {
            int offset = CandidateCount == 3 ? fullWidth / 8 : 0;
            return center - fullWidth / 2 + offset + (FirstCrop + slot) * (fullWidth / 4);
        }

        public int HitTest(int center, int fullWidth, int x)
        {
            int width = fullWidth / 4;
            int left = GetLeft(center, fullWidth, 0);
            return width <= 0 || x < left || x >= left + Count * width ? -1 : (x - left) / width;
        }
    }
}
