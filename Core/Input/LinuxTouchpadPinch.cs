using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace MuOnlineConsole.Core.Input
{
    /// <summary>
    /// Reads the Linux touchpad device directly and turns two-finger pinch gestures into zoom
    /// factors. Avalonia 11 runs through XWayland, where the compositor does not forward pinch
    /// gestures, so this is the only way to support a real touchpad pinch.
    /// </summary>
    public sealed class LinuxTouchpadPinch : IDisposable
    {
        private const ushort EV_SYN = 0;
        private const ushort EV_ABS = 3;
        private const ushort SYN_REPORT = 0;
        private const ushort ABS_MT_SLOT = 0x2f;
        private const ushort ABS_MT_TRACKING_ID = 0x39;
        private const ushort ABS_MT_POSITION_X = 0x35;
        private const ushort ABS_MT_POSITION_Y = 0x36;

        private readonly Action<double> _onPinch;
        private readonly Action<string>? _onInfo;
        private readonly Thread _thread;
        private volatile bool _running = true;
        private FileStream? _stream;

        public LinuxTouchpadPinch(Action<double> onPinch, Action<string>? onInfo = null)
        {
            _onPinch = onPinch;
            _onInfo = onInfo;
            _thread = new Thread(Run) { IsBackground = true, Name = "touchpad-pinch" };
        }

        public string? DevicePath { get; private set; }

        public void Start() => _thread.Start();

        public void Dispose()
        {
            _running = false;
            try { _stream?.Dispose(); } catch { }
        }

        private static string? FindTouchpadEvent()
        {
            try
            {
                if (!File.Exists("/proc/bus/input/devices")) return null;
                foreach (var block in File.ReadAllText("/proc/bus/input/devices").Split("\n\n"))
                {
                    if (!Regex.IsMatch(block, "touchpad|trackpad|touch pad", RegexOptions.IgnoreCase)) continue;
                    var handlers = Regex.Match(block, @"H: Handlers=([^\n]+)");
                    if (!handlers.Success) continue;
                    var ev = Regex.Match(handlers.Groups[1].Value, @"event\d+");
                    if (ev.Success) return "/dev/input/" + ev.Value;
                }
            }
            catch
            {
                // ignore
            }

            return null;
        }

        private void Run()
        {
            string? path = FindTouchpadEvent();
            DevicePath = path;
            if (path == null)
            {
                _onInfo?.Invoke("no touchpad device found");
                return;
            }

            _onInfo?.Invoke($"watching {path}");

            var slots = new Dictionary<int, (double X, double Y, bool Active)>();
            int currentSlot = 0;
            double previousDistance = 0;
            bool twoFingers = false;

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                _stream = stream;
                var buffer = new byte[24];
                while (_running)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read < 24) continue;

                    ushort type = BitConverter.ToUInt16(buffer, 16);
                    ushort code = BitConverter.ToUInt16(buffer, 18);
                    int value = BitConverter.ToInt32(buffer, 20);

                    if (type == EV_ABS)
                    {
                        switch (code)
                        {
                            case ABS_MT_SLOT:
                                currentSlot = value;
                                if (!slots.ContainsKey(currentSlot)) slots[currentSlot] = (0, 0, false);
                                break;
                            case ABS_MT_TRACKING_ID:
                                var slotState = slots.TryGetValue(currentSlot, out var existingSlot) ? existingSlot : (0, 0, false);
                                slots[currentSlot] = (slotState.Item1, slotState.Item2, value >= 0);
                                break;
                            case ABS_MT_POSITION_X:
                                var xState = slots.TryGetValue(currentSlot, out var sx) ? sx : (0, 0, true);
                                slots[currentSlot] = (value, xState.Item2, xState.Item3);
                                break;
                            case ABS_MT_POSITION_Y:
                                var yState = slots.TryGetValue(currentSlot, out var sy) ? sy : (0, 0, true);
                                slots[currentSlot] = (yState.Item1, value, yState.Item3);
                                break;
                        }
                    }
                    else if (type == EV_SYN && code == SYN_REPORT)
                    {
                        var active = slots.Values.Where(v => v.Active).Take(2).ToList();
                        if (active.Count == 2)
                        {
                            double dx = active[0].X - active[1].X;
                            double dy = active[0].Y - active[1].Y;
                            double distance = Math.Sqrt((dx * dx) + (dy * dy));

                            if (twoFingers && previousDistance > 10 && distance > 10)
                            {
                                double ratio = distance / previousDistance;
                                if (Math.Abs(ratio - 1) > 0.008)
                                {
                                    _onPinch(Math.Clamp(ratio, 0.85, 1.2));
                                }
                            }

                            previousDistance = distance;
                            twoFingers = true;
                        }
                        else
                        {
                            twoFingers = false;
                            previousDistance = 0;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _onInfo?.Invoke($"cannot read {path}: {ex.Message}");
            }
        }
    }
}
