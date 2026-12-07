using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;

namespace MonitorBrightness
{
    public enum ControlBackend
    {
        DdcCi,
        DdcCiVcp,
        WmiInternal
    }

    public sealed class MonitorDevice
    {
        public string Id { get; internal set; }
        public string Name { get; internal set; }
        public string DeviceName { get; internal set; }
        public bool IsPrimary { get; internal set; }
        public bool IsExternal { get; internal set; }
        public ControlBackend Backend { get; internal set; }
        public int CurrentPercent { get; internal set; }
        public uint RawMin { get; internal set; }
        public uint RawMax { get; internal set; }

        internal IntPtr PhysicalHandle;
        internal string WmiInstanceName;

        public string BackendLabel
        {
            get
            {
                switch (Backend)
                {
                    case ControlBackend.DdcCi:
                    case ControlBackend.DdcCiVcp:
                        return "DDC/CI";
                    case ControlBackend.WmiInternal:
                        return "Internal";
                    default:
                        return "Display";
                }
            }
        }
    }

    public sealed class DisplayController : IDisposable
    {
        private const byte VcpBrightness = 0x10;
        private const uint MonitorInfoPrimary = 0x00000001;
        private static readonly long LocalEchoSuppressTicks = TimeSpan.FromMilliseconds(450).Ticks;

        private readonly object _sync = new object();
        private readonly List<MonitorDevice> _monitors = new List<MonitorDevice>();
        private readonly List<PHYSICAL_MONITOR[]> _ownedArrays = new List<PHYSICAL_MONITOR[]>();
        private readonly Dictionary<string, int> _pendingTargets = new Dictionary<string, int>();
        private readonly Dictionary<string, long> _lastLocalWriteTicks = new Dictionary<string, long>();
        private readonly AutoResetEvent _workSignal = new AutoResetEvent(false);
        private readonly Thread _workerThread;
        private ManagementEventWatcher _wmiWatcher;
        private volatile bool _syncRequested;
        private volatile bool _disposed;

        public event Action<string, string> ErrorOccurred;
        public event Action<string, int> ExternalBrightnessChanged;

        public DisplayController()
        {
            _workerThread = new Thread(WorkerLoop)
            {
                Name = "BrightnessApplyWorker",
                IsBackground = true
            };
            _workerThread.Start();
            StartWmiBrightnessWatcher();
        }

        public List<MonitorDevice> RefreshMonitors()
        {
            var discovered = new List<MonitorDevice>();
            var newArrays = new List<PHYSICAL_MONITOR[]>();

            // Query WMI internal brightness info once (optional; fails gracefully if restricted/unavailable).
            var wmiMonitors = QueryWmiBrightness();

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf(typeof(MONITORINFOEX)) };
                if (!GetMonitorInfo(hMon, ref mi))
                {
                    return true;
                }

                bool isPrimary = (mi.dwFlags & MonitorInfoPrimary) != 0;
                string friendlyName = mi.szDevice;
                string deviceId = "";

                var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
                if (EnumDisplayDevices(mi.szDevice, 0, ref dd, 0))
                {
                    if (!string.IsNullOrWhiteSpace(dd.DeviceString))
                    {
                        friendlyName = dd.DeviceString.Trim();
                    }
                    deviceId = dd.DeviceID ?? "";
                }

                bool addedDdc = false;
                uint count;
                if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out count) && count > 0)
                {
                    var pms = new PHYSICAL_MONITOR[count];
                    if (GetPhysicalMonitorsFromHMONITOR(hMon, count, pms))
                    {
                        newArrays.Add(pms);
                        for (uint i = 0; i < count; i++)
                        {
                            IntPtr hPhys = pms[i].hPhysicalMonitor;
                            string pmDesc = (pms[i].szPhysicalMonitorDescription ?? "").Trim();
                            string displayName = PickBestName(friendlyName, pmDesc, mi.szDevice);
                            string monId = string.Format("{0}#PM{1}#{2}", mi.szDevice, i, deviceId);

                            uint minB, curB, maxB;
                            if (GetMonitorBrightness(hPhys, out minB, out curB, out maxB) && maxB > minB)
                            {
                                discovered.Add(new MonitorDevice
                                {
                                    Id = monId,
                                    Name = displayName,
                                    DeviceName = mi.szDevice,
                                    IsPrimary = isPrimary,
                                    IsExternal = true,
                                    Backend = ControlBackend.DdcCi,
                                    CurrentPercent = ToPercent(curB, minB, maxB),
                                    RawMin = minB,
                                    RawMax = maxB,
                                    PhysicalHandle = hPhys
                                });
                                addedDdc = true;
                            }
                            else
                            {
                                uint vcpType;
                                if (GetVCPFeatureAndVCPFeatureReply(hPhys, VcpBrightness, out vcpType, out curB, out maxB) && maxB > 0)
                                {
                                    discovered.Add(new MonitorDevice
                                    {
                                        Id = monId,
                                        Name = displayName,
                                        DeviceName = mi.szDevice,
                                        IsPrimary = isPrimary,
                                        IsExternal = true,
                                        Backend = ControlBackend.DdcCiVcp,
                                        CurrentPercent = ToPercent(curB, 0, maxB),
                                        RawMin = 0,
                                        RawMax = maxB,
                                        PhysicalHandle = hPhys
                                    });
                                    addedDdc = true;
                                }
                            }
                        }
                    }
                }

                // Fallback to WMI for internal laptop panels when DDC/CI is unavailable.
                if (!addedDdc && wmiMonitors.Count > 0)
                {
                    WmiMonitorInfo match = FindMatchingWmiMonitor(wmiMonitors, deviceId);
                    if (match != null)
                    {
                        wmiMonitors.Remove(match);
                        string displayName = IsGenericName(friendlyName) ? "Built-in Display" : friendlyName;
                        discovered.Add(new MonitorDevice
                        {
                            Id = "WMI#" + match.InstanceName,
                            Name = displayName,
                            DeviceName = mi.szDevice,
                            IsPrimary = isPrimary,
                            IsExternal = false,
                            Backend = ControlBackend.WmiInternal,
                            CurrentPercent = match.CurrentBrightness,
                            RawMin = 0,
                            RawMax = 100,
                            WmiInstanceName = match.InstanceName
                        });
                    }
                }

                return true;
            }, IntPtr.Zero);

            // External DDC/CI monitors first, then internal panels.
            discovered.Sort((a, b) =>
            {
                int extCmp = b.IsExternal.CompareTo(a.IsExternal);
                if (extCmp != 0) return extCmp;
                int priCmp = b.IsPrimary.CompareTo(a.IsPrimary);
                if (priCmp != 0) return priCmp;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            List<PHYSICAL_MONITOR[]> oldArrays;
            lock (_sync)
            {
                oldArrays = new List<PHYSICAL_MONITOR[]>(_ownedArrays);
                _ownedArrays.Clear();
                _ownedArrays.AddRange(newArrays);

                _monitors.Clear();
                _monitors.AddRange(discovered);
                _pendingTargets.Clear();
            }

            ReleasePhysicalMonitorArrays(oldArrays);
            return new List<MonitorDevice>(discovered);
        }

        public void SetBrightnessAsync(string monitorId, int percent)
        {
            if (_disposed) return;
            percent = ClampPercent(percent);

            lock (_sync)
            {
                for (int i = 0; i < _monitors.Count; i++)
                {
                    if (_monitors[i].Id == monitorId)
                    {
                        _monitors[i].CurrentPercent = percent;
                        break;
                    }
                }
                _pendingTargets[monitorId] = percent;
                _lastLocalWriteTicks[monitorId] = DateTime.UtcNow.Ticks;
            }
            _workSignal.Set();
        }

        public void SyncAllBrightnessAsync()
        {
            if (_disposed) return;
            _syncRequested = true;
            _workSignal.Set();
        }

        public bool SetBrightnessSync(string monitorId, int percent)
        {
            percent = ClampPercent(percent);
            MonitorDevice dev = null;
            lock (_sync)
            {
                for (int i = 0; i < _monitors.Count; i++)
                {
                    if (_monitors[i].Id == monitorId)
                    {
                        dev = _monitors[i];
                        dev.CurrentPercent = percent;
                        break;
                    }
                }
                _lastLocalWriteTicks[monitorId] = DateTime.UtcNow.Ticks;
            }
            if (dev == null) return false;
            return ApplyBrightness(dev, percent);
        }

        private void WorkerLoop()
        {
            while (!_disposed)
            {
                _workSignal.WaitOne();
                if (_disposed) break;

                // Small coalescing window so rapid slider drags collapse into one I2C write.
                Thread.Sleep(20);

                while (!_disposed)
                {
                    KeyValuePair<string, int>? nextJob = null;
                    MonitorDevice targetMonitor = null;

                    lock (_sync)
                    {
                        foreach (var kv in _pendingTargets)
                        {
                            nextJob = kv;
                            break;
                        }
                        if (nextJob.HasValue)
                        {
                            _pendingTargets.Remove(nextJob.Value.Key);
                            for (int i = 0; i < _monitors.Count; i++)
                            {
                                if (_monitors[i].Id == nextJob.Value.Key)
                                {
                                    targetMonitor = _monitors[i];
                                    break;
                                }
                            }
                            _lastLocalWriteTicks[nextJob.Value.Key] = DateTime.UtcNow.Ticks;
                        }
                    }

                    if (!nextJob.HasValue)
                    {
                        break;
                    }

                    if (targetMonitor != null)
                    {
                        bool ok = ApplyBrightness(targetMonitor, nextJob.Value.Value);
                        lock (_sync)
                        {
                            _lastLocalWriteTicks[targetMonitor.Id] = DateTime.UtcNow.Ticks;
                        }
                        if (!ok && !_disposed)
                        {
                            // Retry once after brief DDC/CI bus settle delay.
                            Thread.Sleep(35);
                            ok = ApplyBrightness(targetMonitor, nextJob.Value.Value);
                            if (!ok)
                            {
                                var handler = ErrorOccurred;
                                if (handler != null)
                                {
                                    handler(targetMonitor.Id, "Monitor did not respond to brightness command.");
                                }
                            }
                        }
                    }
                }

                if (_syncRequested && !_disposed)
                {
                    _syncRequested = false;
                    PerformBrightnessSync();
                }
            }
        }

        private void PerformBrightnessSync()
        {
            List<MonitorDevice> snapshot;
            lock (_sync)
            {
                snapshot = new List<MonitorDevice>(_monitors);
            }

            List<WmiMonitorInfo> wmiList = null;
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (_disposed) return;
                MonitorDevice dev = snapshot[i];

                lock (_sync)
                {
                    long lastTick;
                    if (_pendingTargets.ContainsKey(dev.Id) ||
                        (_lastLocalWriteTicks.TryGetValue(dev.Id, out lastTick) &&
                         DateTime.UtcNow.Ticks - lastTick < LocalEchoSuppressTicks))
                    {
                        continue;
                    }
                }

                int? actualPercent = null;
                if (dev.Backend == ControlBackend.WmiInternal)
                {
                    if (wmiList == null)
                    {
                        wmiList = QueryWmiBrightness();
                    }
                    for (int j = 0; j < wmiList.Count; j++)
                    {
                        if (string.Equals(wmiList[j].InstanceName, dev.WmiInstanceName, StringComparison.OrdinalIgnoreCase))
                        {
                            actualPercent = wmiList[j].CurrentBrightness;
                            break;
                        }
                    }
                }
                else if (dev.Backend == ControlBackend.DdcCi)
                {
                    uint minB, curB, maxB;
                    if (GetMonitorBrightness(dev.PhysicalHandle, out minB, out curB, out maxB) && maxB > minB)
                    {
                        actualPercent = ToPercent(curB, minB, maxB);
                    }
                }
                else if (dev.Backend == ControlBackend.DdcCiVcp)
                {
                    uint vcpType, curB, maxB;
                    if (GetVCPFeatureAndVCPFeatureReply(dev.PhysicalHandle, VcpBrightness, out vcpType, out curB, out maxB) && maxB > 0)
                    {
                        actualPercent = ToPercent(curB, 0, maxB);
                    }
                }

                if (actualPercent.HasValue)
                {
                    bool changed = false;
                    lock (_sync)
                    {
                        if (dev.CurrentPercent != actualPercent.Value && !_pendingTargets.ContainsKey(dev.Id))
                        {
                            dev.CurrentPercent = actualPercent.Value;
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        var handler = ExternalBrightnessChanged;
                        if (handler != null)
                        {
                            handler(dev.Id, actualPercent.Value);
                        }
                    }
                }
            }
        }

        private void StartWmiBrightnessWatcher()
        {
            try
            {
                _wmiWatcher = new ManagementEventWatcher("root\\wmi", "SELECT * FROM WmiMonitorBrightnessEvent");
                _wmiWatcher.EventArrived += OnWmiBrightnessEventArrived;
                _wmiWatcher.Start();
            }
            catch
            {
                // WMI event watching unavailable or restricted; manual sync still works.
                if (_wmiWatcher != null)
                {
                    try { _wmiWatcher.Dispose(); } catch { }
                    _wmiWatcher = null;
                }
            }
        }

        private void OnWmiBrightnessEventArrived(object sender, EventArrivedEventArgs e)
        {
            if (_disposed) return;
            try
            {
                string inst = Convert.ToString(e.NewEvent["InstanceName"]) ?? "";
                int newPercent = ClampPercent(Convert.ToInt32(e.NewEvent["Brightness"]));

                string matchedId = null;
                bool changed = false;
                lock (_sync)
                {
                    for (int i = 0; i < _monitors.Count; i++)
                    {
                        MonitorDevice dev = _monitors[i];
                        if (dev.Backend != ControlBackend.WmiInternal) continue;
                        if (string.Equals(dev.WmiInstanceName, inst, StringComparison.OrdinalIgnoreCase) ||
                            inst.IndexOf(dev.WmiInstanceName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            long lastTick;
                            if (_pendingTargets.ContainsKey(dev.Id) ||
                                (_lastLocalWriteTicks.TryGetValue(dev.Id, out lastTick) &&
                                 DateTime.UtcNow.Ticks - lastTick < LocalEchoSuppressTicks))
                            {
                                return;
                            }

                            matchedId = dev.Id;
                            if (dev.CurrentPercent != newPercent)
                            {
                                dev.CurrentPercent = newPercent;
                                changed = true;
                            }
                            break;
                        }
                    }
                }

                if (changed && matchedId != null)
                {
                    var handler = ExternalBrightnessChanged;
                    if (handler != null)
                    {
                        handler(matchedId, newPercent);
                    }
                }
            }
            catch
            {
            }
        }

        private static bool ApplyBrightness(MonitorDevice dev, int percent)
        {
            try
            {
                if (dev.Backend == ControlBackend.DdcCi)
                {
                    uint raw = FromPercent(percent, dev.RawMin, dev.RawMax);
                    if (SetMonitorBrightness(dev.PhysicalHandle, raw))
                    {
                        return true;
                    }
                    // Some monitors fail high-level SetMonitorBrightness when capabilities string is incomplete,
                    // while direct VCP 0x10 (Luminance) still works.
                    return SetVCPFeature(dev.PhysicalHandle, VcpBrightness, raw);
                }
                if (dev.Backend == ControlBackend.DdcCiVcp)
                {
                    uint raw = FromPercent(percent, dev.RawMin, dev.RawMax);
                    return SetVCPFeature(dev.PhysicalHandle, VcpBrightness, raw);
                }
                if (dev.Backend == ControlBackend.WmiInternal)
                {
                    return SetWmiBrightness(dev.WmiInstanceName, (byte)percent);
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        private static string PickBestName(string deviceString, string pmDesc, string gdiName)
        {
            if (!IsGenericName(deviceString)) return deviceString;
            if (!IsGenericName(pmDesc)) return pmDesc;
            if (!string.IsNullOrWhiteSpace(deviceString)) return deviceString;
            if (!string.IsNullOrWhiteSpace(pmDesc)) return pmDesc;
            return gdiName;
        }

        private static bool IsGenericName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            return name.IndexOf("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Generic Non-PnP Monitor", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int ClampPercent(int p)
        {
            if (p < 0) return 0;
            if (p > 100) return 100;
            return p;
        }

        private static int ToPercent(uint value, uint min, uint max)
        {
            if (max <= min) return 0;
            if (value <= min) return 0;
            if (value >= max) return 100;
            return (int)Math.Round(((double)(value - min) / (max - min)) * 100.0);
        }

        private static uint FromPercent(int percent, uint min, uint max)
        {
            if (max <= min) return min;
            double scaled = min + (ClampPercent(percent) / 100.0) * (max - min);
            uint res = (uint)Math.Round(scaled);
            if (res < min) return min;
            if (res > max) return max;
            return res;
        }

        private sealed class WmiMonitorInfo
        {
            public string InstanceName;
            public int CurrentBrightness;
        }

        private static List<WmiMonitorInfo> QueryWmiBrightness()
        {
            var result = new List<WmiMonitorInfo>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("root\\wmi", "SELECT InstanceName, CurrentBrightness, Active FROM WmiMonitorBrightness"))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject obj in collection)
                    {
                        using (obj)
                        {
                            object activeObj = obj["Active"];
                            if (activeObj is bool && !(bool)activeObj) continue;
                            string inst = Convert.ToString(obj["InstanceName"]) ?? "";
                            int cur = Convert.ToInt32(obj["CurrentBrightness"]);
                            result.Add(new WmiMonitorInfo
                            {
                                InstanceName = inst,
                                CurrentBrightness = ClampPercent(cur)
                            });
                        }
                    }
                }
            }
            catch
            {
                // WMI unavailable or restricted; DDC/CI continues normally.
            }
            return result;
        }

        private static WmiMonitorInfo FindMatchingWmiMonitor(List<WmiMonitorInfo> list, string deviceId)
        {
            if (list.Count == 0) return null;
            if (!string.IsNullOrEmpty(deviceId))
            {
                // DeviceID looks like MONITOR\AUOAF90\{...}; WMI InstanceName looks like DISPLAY\AUOAF90\4&...
                string[] parts = deviceId.Split('\\');
                if (parts.Length >= 2 && !string.IsNullOrEmpty(parts[1]))
                {
                    string hwId = parts[1];
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i].InstanceName.IndexOf(hwId, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return list[i];
                        }
                    }
                }
            }
            return list.Count == 1 ? list[0] : null;
        }

        private static bool SetWmiBrightness(string instanceName, byte brightness)
        {
            try
            {
                string escaped = instanceName.Replace("\\", "\\\\").Replace("'", "\\'");
                string query = string.Format("SELECT * FROM WmiMonitorBrightnessMethods WHERE InstanceName = '{0}'", escaped);
                using (var searcher = new ManagementObjectSearcher("root\\wmi", query))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject obj in collection)
                    {
                        using (obj)
                        {
                            obj.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, brightness });
                            return true;
                        }
                    }
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        private static void ReleasePhysicalMonitorArrays(List<PHYSICAL_MONITOR[]> arrays)
        {
            for (int i = 0; i < arrays.Count; i++)
            {
                try
                {
                    DestroyPhysicalMonitors((uint)arrays[i].Length, arrays[i]);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_wmiWatcher != null)
            {
                try
                {
                    _wmiWatcher.EventArrived -= OnWmiBrightnessEventArrived;
                    _wmiWatcher.Stop();
                    _wmiWatcher.Dispose();
                }
                catch
                {
                }
                _wmiWatcher = null;
            }
            _workSignal.Set();
            try
            {
                _workerThread.Join(500);
            }
            catch
            {
            }

            List<PHYSICAL_MONITOR[]> arrays;
            lock (_sync)
            {
                arrays = new List<PHYSICAL_MONITOR[]>(_ownedArrays);
                _ownedArrays.Clear();
                _monitors.Clear();
                _pendingTargets.Clear();
            }
            ReleasePhysicalMonitorArrays(arrays);
            _workSignal.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left, top, right, bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szPhysicalMonitorDescription;
        }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr hMonitor, byte bVCPCode, out uint pvct, out uint pdwCurrentValue, out uint pdwMaximumValue);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool SetVCPFeature(IntPtr hMonitor, byte bVCPCode, uint dwNewValue);
    }
}
