using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RotinaClone.Application.Cloning
{
    /// <summary>
    /// Computes real-time transfer speed (5-second rolling window for responsive live MB/s & chart)
    /// and accurate, smooth remaining time (ETA) using weighted progress (bytes + file count)
    /// so small-file bursts and large files both produce reliable live ETAs and never prematurely hit 00:00:00.
    /// </summary>
    public class CloneProgressEstimator
    {
        private readonly Queue<(double ElapsedSec, long Bytes)> _speedWindow = new Queue<(double, long)>();
        private readonly Queue<(double ElapsedSec, double Progress)> _etaWindow = new Queue<(double, double)>();
        private const double SpeedWindowSeconds = 5.0;
        private const double EtaWindowSeconds = 20.0;

        private long _lastBytes;
        private double _lastProgress;
        private double _lastElapsedSec;
        private double _liveSpeedBps;
        private double _smoothedRemainingSec = -1;

        private static readonly Regex RobocopyByteLineRegex =
            new Regex(@"^\s*(\d+)\s+\S", RegexOptions.Compiled);

        public double CurrentSpeedBytesPerSecond => _liveSpeedBps;

        public TimeSpan EstimatedTimeRemaining =>
            _smoothedRemainingSec >= 0
                ? TimeSpan.FromSeconds(Math.Min(_smoothedRemainingSec, 359999)) // cap at 99:59:59
                : TimeSpan.Zero;

        public bool HasEstimate => _smoothedRemainingSec >= 0;

        public void Update(long bytesCopied, long totalBytes, double elapsedSeconds)
        {
            double progress = totalBytes > 0
                ? Math.Clamp((double)bytesCopied / totalBytes, 0.0, 1.0)
                : 0.0;
            UpdateWithProgress(bytesCopied, totalBytes, progress, elapsedSeconds);
        }

        public void UpdateWithProgress(long bytesCopied, long totalBytes, double progressFraction, double elapsedSeconds)
        {
            if (elapsedSeconds <= 0.1)
            {
                return;
            }

            long safeBytes = Math.Max(0, bytesCopied);
            double clampedProgress = Math.Clamp(progressFraction, 0.0, 1.0);

            if (clampedProgress >= 0.9999 && totalBytes > 0 && safeBytes >= totalBytes)
            {
                _smoothedRemainingSec = 0;
                _lastBytes = safeBytes;
                _lastProgress = 1.0;
                _lastElapsedSec = elapsedSeconds;
                return;
            }

            double deltaSec = Math.Max(0, elapsedSeconds - _lastElapsedSec);

            // 1. Live Speed (5-second rolling window for responsive real-time MB/s and speed chart)
            _speedWindow.Enqueue((elapsedSeconds, safeBytes));
            while (_speedWindow.Count > 2 && (elapsedSeconds - _speedWindow.Peek().ElapsedSec) > SpeedWindowSeconds)
            {
                _speedWindow.Dequeue();
            }

            if (_speedWindow.Count >= 2)
            {
                var oldest = _speedWindow.Peek();
                double dt = elapsedSeconds - oldest.ElapsedSec;
                long db = Math.Max(0, safeBytes - oldest.Bytes);
                if (dt >= 0.4)
                {
                    double instantRate = db / dt;
                    _liveSpeedBps = _liveSpeedBps <= 0
                        ? instantRate
                        : (_liveSpeedBps * 0.45) + (instantRate * 0.55);
                }
            }
            else if (safeBytes > 0)
            {
                _liveSpeedBps = safeBytes / elapsedSeconds;
            }

            // 2. Real-time ETA (20-second rolling progress rate blended with overall progress rate)
            _etaWindow.Enqueue((elapsedSeconds, clampedProgress));
            while (_etaWindow.Count > 2 && (elapsedSeconds - _etaWindow.Peek().ElapsedSec) > EtaWindowSeconds)
            {
                _etaWindow.Dequeue();
            }

            bool progressAdvanced = clampedProgress > _lastProgress + 1e-7;
            double remainingFraction = Math.Max(0.0, 1.0 - clampedProgress);

            if (progressAdvanced && clampedProgress > 0.0005)
            {
                double overallRate = clampedProgress / elapsedSeconds;
                double recentRate = overallRate;

                if (_etaWindow.Count >= 2)
                {
                    var oldestP = _etaWindow.Peek();
                    double dt = elapsedSeconds - oldestP.ElapsedSec;
                    double dp = clampedProgress - oldestP.Progress;
                    if (dt >= 1.5 && dp > 1e-6)
                    {
                        recentRate = dp / dt;
                    }
                }

                // Blend 60% recent rolling pace + 40% overall pace for responsive yet stable ETA
                double blendedRate = (recentRate * 0.60) + (overallRate * 0.40);
                if (blendedRate > 1e-9)
                {
                    double rawEta = remainingFraction / blendedRate;
                    if (_smoothedRemainingSec < 0)
                    {
                        _smoothedRemainingSec = rawEta;
                    }
                    else
                    {
                        _smoothedRemainingSec = (_smoothedRemainingSec * 0.60) + (rawEta * 0.40);
                    }
                    // Never display 00:00:00 while work still remains
                    if (remainingFraction > 0.0005 && _smoothedRemainingSec < 1.0)
                    {
                        _smoothedRemainingSec = 1.0;
                    }
                }
            }
            else if (_smoothedRemainingSec > 1.0 && deltaSec > 0)
            {
                // Smooth 1-second countdown between progress updates
                _smoothedRemainingSec = Math.Max(1.0, _smoothedRemainingSec - deltaSec);
            }

            _lastBytes = safeBytes;
            _lastProgress = clampedProgress;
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
