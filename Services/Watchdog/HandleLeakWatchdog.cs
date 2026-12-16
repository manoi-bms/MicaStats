using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;

namespace Kil0bitSystemMonitor.Services.Watchdog
{
    /// <summary>
    /// Background watchdog that watches for Windows kernel handle leaks and GDI/USER handle exhaustion
    /// using <see cref="ProcessSampler.SnapshotOnce"/> (a single kernel syscall every 30 seconds).
    /// Reports warnings via <see cref="Detected"/> and logs every event; never terminates processes on its own.
    /// </summary>
    public sealed class HandleLeakWatchdog : IDisposable
    {
        private const int ScanIntervalMs = 30_000;
        private const string Area = "handle-leak";
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint GrGdiObjects = 0;
        private const uint GrUserObjects = 1;

        private readonly HandleLeakDetector _detector = new();
        private readonly object _gate = new();
        private System.Threading.Timer? _timer;
        private IReadOnlyList<HandleLeakFinding> _activeFindings = Array.Empty<HandleLeakFinding>();
        private IReadOnlyList<ProcessSampler.RawProcess> _topHandles = Array.Empty<ProcessSampler.RawProcess>();
        private HandleLeakOptions _options = HandleLeakOptions.Defaults;
        private bool _enabled;
        private bool _disposed;

        public HandleLeakOptions Options
        {
            get { lock (_gate) return _options; }
            set { lock (_gate) _options = value ?? HandleLeakOptions.Defaults; }
        }

        public event Action<IReadOnlyList<HandleLeakFinding>>? Detected;

        public IReadOnlyList<HandleLeakFinding> ActiveFindings
        {
            get { lock (_gate) return _activeFindings; }
        }

        public IReadOnlyList<ProcessSampler.RawProcess> TopHandles
        {
            get { lock (_gate) return _topHandles; }
        }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_disposed || _enabled == value) return;
                _enabled = value;

                lock (_gate)
                {
                    if (_enabled)
                    {
                        _timer ??= new System.Threading.Timer(_ => Scan(), null,
                            System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                        _timer.Change(ScanIntervalMs, ScanIntervalMs);
                    }
                    else
                    {
                        _timer?.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                    }
                }
            }
        }

        /// <summary>Returns the current top processes by kernel handle count on demand for Diagnostics UI.</summary>
        public static IReadOnlyList<ProcessSampler.RawProcess> SnapshotTopHandles(int count = 5)
        {
            var snap = ProcessSampler.SnapshotOnce();
            if (snap.Count == 0) return Array.Empty<ProcessSampler.RawProcess>();
            return snap
                .Where(p => p.Pid > 0 && p.Handles > 0)
                .OrderByDescending(p => p.Handles)
                .Take(Math.Max(1, count))
                .ToArray();
        }

        private void Scan()
        {
            if (_disposed || !_enabled) return;

            try
            {
                var snapshot = ProcessSampler.SnapshotOnce();
                if (snapshot.Count == 0) return;

                IReadOnlyList<HandleLeakFinding> newlyDetected;
                lock (_gate)
                {
                    if (_disposed || !_enabled) return;
                    newlyDetected = _detector.Feed(snapshot, DateTime.UtcNow, _options, TryReadGuiObjects);
                    _activeFindings = _detector.ActiveFindings.ToArray();
                    _topHandles = snapshot
                        .Where(p => p.Pid > 0 && p.Handles > 0)
                        .OrderByDescending(p => p.Handles)
                        .Take(5)
                        .ToArray();
                }

                if (newlyDetected.Count > 0)
                {
                    foreach (var finding in newlyDetected)
                    {
                        DiagnosticsLog.Warn(Area,
                            $"pid={finding.Identity.Pid.ToString(CultureInfo.InvariantCulture)} " +
                            $"name={finding.Name} kind={finding.Kind} handles={finding.Handles.ToString(CultureInfo.InvariantCulture)} " +
                            $"baseline={finding.BaselineHandles.ToString(CultureInfo.InvariantCulture)} " +
                            $"growth=+{finding.Growth.ToString(CultureInfo.InvariantCulture)} " +
                            $"rate={finding.HandlesPerMinute.ToString("0.0", CultureInfo.InvariantCulture)}/min " +
                            $"gdi={finding.GdiObjects.ToString(CultureInfo.InvariantCulture)} " +
                            $"user={finding.UserObjects.ToString(CultureInfo.InvariantCulture)}");
                    }

                    Detected?.Invoke(newlyDetected);
                }
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error(Area, "Handle leak scan failed", ex);
            }
        }

        private static (int Gdi, int User) TryReadGuiObjects(int pid)
        {
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (handle == IntPtr.Zero) return (0, 0);
            try
            {
                int gdi = unchecked((int)GetGuiResources(handle, GrGdiObjects));
                int user = unchecked((int)GetGuiResources(handle, GrUserObjects));
                return (Math.Max(0, gdi), Math.Max(0, user));
            }
            catch
            {
                return (0, 0);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            lock (_gate)
            {
                _timer?.Dispose();
                _timer = null;
                _detector.Reset();
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
    }
}
