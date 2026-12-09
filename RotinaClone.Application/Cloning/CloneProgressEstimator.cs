using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RotinaClone.Application.Cloning
{
    /// <summary>
    /// Computes smooth, monotonically well-behaved transfer speed and remaining time (ETA)
    /// using a sliding rolling window blended with overall throughput and smooth per-second countdown.
    /// </summary>
    public class CloneProgressEstimator
    {
        private readonly Queue<(double ElapsedSec, long Bytes)> _window = new Queue<(double, long)>();
        private const double WindowSeconds = 12.0;

        private long _lastBytes;
        private double _lastElapsedSec;
        private double _smoothedSpeedBps;
        private double _smoothedRemainingSec = -1;

        private static readonly Regex RobocopyByteLineRegex =
            new Regex(@"^\s*(\d+)\s+\S", RegexOptions.Compiled);

        public double CurrentSpeedBytesPerSecond => _smoothedSpeedBps;

        public TimeSpan EstimatedTimeRemaining =>
            _smoothedRemainingSec >= 0
                ? TimeSpan.FromSeconds(Math.Min(_smoothedRemainingSec, 359999)) // cap at 99:59:59
                : TimeSpan.Zero;

        public bool HasEstimate => _smoothedRemainingSec >= 0;

        public void Update(long bytesCopied, long totalBytes, double elapsedSeconds)
        {
            if (elapsedSeconds <= 0.1 || totalBytes <= 0)
            {
                return;
            }

            long clampedCopied = Math.Clamp(bytesCopied, 0, totalBytes);
            long remainingBytes = Math.Max(0, totalBytes - clampedCopied);

            if (remainingBytes == 0 && clampedCopied > 0)
            {
                _smoothedRemainingSec = 0;
                _lastBytes = clampedCopied;
                _lastElapsedSec = elapsedSeconds;
                return;
            }

            double deltaSec = Math.Max(0, elapsedSeconds - _lastElapsedSec);
            bool bytesAdvanced = clampedCopied > _lastBytes;

            // Keep rolling window samples
            _window.Enqueue((elapsedSeconds, clampedCopied));
            while (_window.Count > 2 && (elapsedSeconds - _window.Peek().ElapsedSec) > WindowSeconds)
            {
                _window.Dequeue();
            }

            if (bytesAdvanced)
            {
                double overallSpeed = clampedCopied / elapsedSeconds;
                double recentSpeed = overallSpeed;

                if (_window.Count >= 2)
                {
                    var oldest = _window.Peek();
                    double dt = elapsedSeconds - oldest.ElapsedSec;
                    long db = clampedCopied - oldest.Bytes;
                    if (dt >= 0.8 && db > 0)
                    {
                        recentSpeed = db / dt;
                    }
                }

                // Blend recent rolling speed with overall average for responsiveness + stability
                double instantBlended = (recentSpeed * 0.65) + (overallSpeed * 0.35);
                if (_smoothedSpeedBps <= 0)
                {
                    _smoothedSpeedBps = instantBlended;
                }
                else
                {
                    _smoothedSpeedBps = (_smoothedSpeedBps * 0.70) + (instantBlended * 0.30);
                }

                if (_smoothedSpeedBps > 1024) // > 1 KB/s
                {
                    double rawEta = remainingBytes / _smoothedSpeedBps;
                    if (_smoothedRemainingSec < 0)
                    {
                        _smoothedRemainingSec = rawEta;
                    }
                    else
                    {
                        // Smooth transition towards updated ETA
                        _smoothedRemainingSec = (_smoothedRemainingSec * 0.65) + (rawEta * 0.35);
                    }
                }
            }
            else if (_smoothedRemainingSec > 1.0 && deltaSec > 0)
            {
                // Between flush intervals, count down smoothly instead of freezing or jumping upward
                _smoothedRemainingSec = Math.Max(1.0, _smoothedRemainingSec - deltaSec);
            }

            _lastBytes = clampedCopied;
            _lastElapsedSec = elapsedSeconds;
        }

        /// <summary>
        /// Parses a Robocopy line generated with /BYTES /NC /NDL /NJH /NJS /NP
        /// (e.g. "     1048576  C:\Windows\System32\example.dll") and returns the file size in bytes.
        /// </summary>
        public static long TryParseRobocopyFileBytes(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return 0;
            var match = RobocopyByteLineRegex.Match(line);
            if (match.Success && long.TryParse(match.Groups[1].Value, out long bytes) && bytes > 0)
            {
                return bytes;
            }
            return 0;
        }
    }
}
