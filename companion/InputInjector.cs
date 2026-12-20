using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MobKeyCompanion
{
    public sealed class MousePacer
    {
        public const int DefaultSmoothingPct = 55;
        public const double DefaultTickMs = 3.0;
        private const double MinStepDtMs = 0.25;
        private const double MaxStepDtMs = 16.0;
        private const double SnapThreshold = 0.35;

        private int _smoothingPct;
        private double _pendingX;
        private double _pendingY;
        private double _fracX;
        private double _fracY;

        public MousePacer()
            : this(DefaultSmoothingPct)
        {
        }

        public MousePacer(int initialSmoothingPct)
        {
            _smoothingPct = ClampSmoothing(initialSmoothingPct);
        }

        public int SmoothingPct { get { return _smoothingPct; } }
        public double PendingX { get { return _pendingX; } }
        public double PendingY { get { return _pendingY; } }
        public double FracX { get { return _fracX; } }
        public double FracY { get { return _fracY; } }

        public bool HasPending
        {
            get
            {
                return _pendingX != 0.0 || _pendingY != 0.0 ||
                       _fracX != 0.0 || _fracY != 0.0;
            }
        }

        public static int ClampSmoothing(int pct)
        {
            if (pct < 0) return 0;
            if (pct > 100) return 100;
            return pct;
        }

        public void SetSmoothingPct(int pct)
        {
            _smoothingPct = ClampSmoothing(pct);
        }

        public void Enqueue(int dx, int dy)
        {
            _pendingX += dx;
            _pendingY += dy;
        }

        public void Reset()
        {
            _pendingX = 0.0;
            _pendingY = 0.0;
            _fracX = 0.0;
            _fracY = 0.0;
        }

        public void FlushAll(out int emitX, out int emitY)
        {
            emitX = TruncateToInt32(_pendingX);
            emitY = TruncateToInt32(_pendingY);
            _pendingX -= emitX;
            _pendingY -= emitY;
            if (_pendingX == 0.0) _fracX = 0.0;
            if (_pendingY == 0.0) _fracY = 0.0;
        }

        public double ComputeStepAlpha(double dtMs)
        {
            if (_smoothingPct <= 0) return 1.0;

            double clampedDt = dtMs;
            if (double.IsNaN(clampedDt) || double.IsInfinity(clampedDt) || clampedDt < MinStepDtMs)
            {
                clampedDt = MinStepDtMs;
            }
            else if (clampedDt > MaxStepDtMs)
            {
                clampedDt = MaxStepDtMs;
            }

            // Time constant tau: ~2.16ms at 1%, ~10.8ms at 55%, ~18.0ms at 100%
            double tauMs = 2.0 + (_smoothingPct * 0.16);
            double alpha = 1.0 - Math.Exp(-clampedDt / tauMs);
            if (alpha <= 0.0) return 0.01;
            if (alpha > 1.0) return 1.0;
            return alpha;
        }

        public void Step(double dtMs, out int emitX, out int emitY)
        {
            if (_smoothingPct <= 0)
            {
                FlushAll(out emitX, out emitY);
                return;
            }

            double alpha = ComputeStepAlpha(dtMs);
            emitX = StepAxis(ref _pendingX, ref _fracX, alpha);
            emitY = StepAxis(ref _pendingY, ref _fracY, alpha);
        }

        private static int StepAxis(ref double pending, ref double frac, double alpha)
        {
            if (pending == 0.0)
            {
                frac = 0.0;
                return 0;
            }

            double rem = pending - frac;
            if (Math.Abs(rem) <= SnapThreshold || alpha >= 1.0)
            {
                frac = pending;
            }
            else
            {
                frac += rem * alpha;
            }

            int emit = TruncateToInt32(frac);
            if (emit != 0)
            {
                frac -= emit;
                pending -= emit;
            }

            if (pending == 0.0)
            {
                frac = 0.0;
            }

            return emit;
        }

        private static int TruncateToInt32(double value)
        {
            double t = Math.Truncate(value);
            if (t >= int.MaxValue) return int.MaxValue;
            if (t <= int.MinValue) return int.MinValue;
            return (int)t;
        }
    }

    public static class InputInjector
    {
        private const int INPUT_MOUSE = 0;
        private const int INPUT_KEYBOARD = 1;

        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_HWHEEL = 0x1000;

        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;
        private const uint KEYEVENTF_SCANCODE = 0x0008;

        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_MENU = 0x12; // Alt
        private const ushort VK_LWIN = 0x5B;
        private const ushort VK_RWIN = 0x5C;

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public int type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public int mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

        private static readonly object _lock = new object();
        private static readonly HashSet<ushort> _heldKeys = new HashSet<ushort>();
        private static readonly bool[] _heldMouse = new bool[3];

        private static readonly object _moveSendLock = new object();
        private static readonly INPUT[] _moveInputBuf = new INPUT[1];
        private static readonly int _inputSize = Marshal.SizeOf(typeof(INPUT));

        private static readonly object _pacerLock = new object();
        private static readonly ManualResetEvent _pacerShutdownEvent = new ManualResetEvent(false);
        private static readonly MousePacer _mousePacer = new MousePacer(MousePacer.DefaultSmoothingPct);
        private static Thread _pacerThread;
        private static bool _pacerStarted;
        private static bool _pacerShuttingDown;

        internal static Action<int, int> TestMoveSink;
        internal static Action<ushort, bool, uint> TestKeySink;

        public static int SmoothingPct
        {
            get
            {
                lock (_pacerLock)
                {
                    return _mousePacer.SmoothingPct;
                }
            }
        }

        public static bool HasPendingMotion
        {
            get
            {
                lock (_pacerLock)
                {
                    return _mousePacer.HasPending;
                }
            }
        }

        public static void ExecutePacket(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            byte op = data[0];
            switch (op)
            {
                case 0x01: // Mouse move: [0x01, int16 dx, int16 dy]
                    if (data.Length >= 5)
                    {
                        short dx = BitConverter.ToInt16(data, 1);
                        short dy = BitConverter.ToInt16(data, 3);
                        MouseMove(dx, dy);
                    }
                    break;

                case 0x02: // Mouse button: [0x02, btn(0=L,1=R,2=M), action(0=up,1=down,2=click,3=dblclick)]
                    if (data.Length >= 3)
                    {
                        MouseButton(data[1], data[2]);
                    }
                    break;

                case 0x03: // Wheel: [0x03, int16 dx, int16 dy, uint8 flags(bit0=ctrlZoom)]
                    if (data.Length >= 6)
                    {
                        short dx = BitConverter.ToInt16(data, 1);
                        short dy = BitConverter.ToInt16(data, 3);
                        byte flags = data[5];
                        MouseWheel(dx, dy, (flags & 1) != 0);
                    }
                    break;

                case 0x04: // Key: [0x04, uint16 vk, uint8 action(0=up,1=down,2=tap), uint8 mods]
                    if (data.Length >= 5)
                    {
                        ushort vk = BitConverter.ToUInt16(data, 1);
                        byte action = data[3];
                        byte mods = data[4];
                        SendKey(vk, action, mods);
                    }
                    break;

                case 0x05: // UTF-8 Text: [0x05, ...utf8]
                    if (data.Length > 1)
                    {
                        string text = Encoding.UTF8.GetString(data, 1, data.Length - 1);
                        SendUnicodeText(text);
                    }
                    break;

                case 0x06: // Media / Special shortcut: [0x06, uint8 code]
                    if (data.Length >= 2)
                    {
                        ExecuteSpecialAction(data[1]);
                    }
                    break;

                case 0x07: // Config: [0x07, uint8 smoothingPct]
                    if (data.Length >= 2)
                    {
                        SetSmoothingPct(data[1]);
                    }
                    break;

                case 0x08: // Gamepad state: [0x08, uint16 buttons, uint8 lt, uint8 rt, int16 lx, int16 ly, int16 rx, int16 ry]
                    if (data.Length >= 13)
                    {
                        ushort buttons = BitConverter.ToUInt16(data, 1);
                        byte lt = data[3];
                        byte rt = data[4];
                        short lx = BitConverter.ToInt16(data, 5);
                        short ly = BitConverter.ToInt16(data, 7);
                        short rx = BitConverter.ToInt16(data, 9);
                        short ry = BitConverter.ToInt16(data, 11);
                        ViGEmGamepad.SubmitReport(buttons, lt, rt, lx, ly, rx, ry);
                    }
                    break;

                case 0x09: // Gamepad enable/disable: [0x09, uint8 enabled]
                    if (data.Length >= 2)
                    {
                        ViGEmGamepad.SetEnabled(data[1] != 0);
                    }
                    break;
            }
        }

        public static void SetSmoothingPct(int smoothingPct)
        {
            int flushX = 0;
            int flushY = 0;
            lock (_pacerLock)
            {
                _mousePacer.SetSmoothingPct(smoothingPct);
                if (_mousePacer.SmoothingPct == 0 && _mousePacer.HasPending)
                {
                    _mousePacer.FlushAll(out flushX, out flushY);
                }
            }

            if (flushX != 0 || flushY != 0)
            {
                SendMouseMoveImmediate(flushX, flushY);
            }
        }

        public static void MouseMove(int dx, int dy)
        {
            if (dx == 0 && dy == 0) return;

            bool sendImmediate = false;
            int flushX = 0;
            int flushY = 0;

            lock (_pacerLock)
            {
                if (_mousePacer.SmoothingPct == 0)
                {
                    if (_mousePacer.HasPending)
                    {
                        _mousePacer.FlushAll(out flushX, out flushY);
                    }
                    sendImmediate = true;
                }
                else if (!_pacerShuttingDown)
                {
                    EnsurePacerThreadStartedLocked();
                    _mousePacer.Enqueue(dx, dy);
                    Monitor.Pulse(_pacerLock);
                }
            }

            if (sendImmediate)
            {
                if (flushX != 0 || flushY != 0)
                {
                    SendMouseMoveImmediate(flushX, flushY);
                }
                SendMouseMoveImmediate(dx, dy);
            }
        }

        public static void Shutdown()
        {
            ViGEmGamepad.Shutdown();
            Thread threadToJoin = null;
            lock (_pacerLock)
            {
                _pacerShuttingDown = true;
                _mousePacer.Reset();
                _pacerShutdownEvent.Set();
                Monitor.PulseAll(_pacerLock);
                if (_pacerStarted && _pacerThread != null)
                {
                    threadToJoin = _pacerThread;
                }
            }

            if (threadToJoin != null && threadToJoin.IsAlive && Thread.CurrentThread != threadToJoin)
            {
                threadToJoin.Join(500);
            }
        }

        private static void EnsurePacerThreadStartedLocked()
        {
            if (_pacerStarted || _pacerShuttingDown) return;
            _pacerShutdownEvent.Reset();
            _pacerThread = new Thread(PacerLoop)
            {
                Name = "MobKey-PointerPacer",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _pacerStarted = true;
            _pacerThread.Start();
        }

        private static void BeginHighRes(ref bool active)
        {
            if (!active)
            {
                timeBeginPeriod(1);
                active = true;
            }
        }

        private static void EndHighRes(ref bool active)
        {
            if (active)
            {
                timeEndPeriod(1);
                active = false;
            }
        }

        private static void PacerLoop()
        {
            bool highResActive = false;
            long lastTickTimestamp = 0;
            double ticksToMs = 1000.0 / Stopwatch.Frequency;

            try
            {
                while (true)
                {
                    int emitX = 0;
                    int emitY = 0;
                    bool shouldSleepActive = false;

                    lock (_pacerLock)
                    {
                        if (_pacerShuttingDown)
                        {
                            break;
                        }

                        if (!_mousePacer.HasPending)
                        {
                            EndHighRes(ref highResActive);
                            lastTickTimestamp = 0;
                            Monitor.Wait(_pacerLock);
                            continue;
                        }

                        BeginHighRes(ref highResActive);

                        long now = Stopwatch.GetTimestamp();
                        double dtMs;
                        if (lastTickTimestamp == 0)
                        {
                            dtMs = MousePacer.DefaultTickMs;
                            lastTickTimestamp = now;
                            _mousePacer.Step(dtMs, out emitX, out emitY);
                            shouldSleepActive = _mousePacer.HasPending;
                        }
                        else
                        {
                            dtMs = (now - lastTickTimestamp) * ticksToMs;
                            if (dtMs < 1.0)
                            {
                                shouldSleepActive = true;
                            }
                            else
                            {
                                lastTickTimestamp = now;
                                _mousePacer.Step(dtMs, out emitX, out emitY);
                                shouldSleepActive = _mousePacer.HasPending;
                            }
                        }

                        if (!shouldSleepActive)
                        {
                            EndHighRes(ref highResActive);
                            lastTickTimestamp = 0;
                        }
                    }

                    if (emitX != 0 || emitY != 0)
                    {
                        SendMouseMoveImmediate(emitX, emitY);
                    }

                    if (shouldSleepActive)
                    {
                        if (_pacerShutdownEvent.WaitOne(2))
                        {
                            break;
                        }
                    }
                }
            }
            finally
            {
                EndHighRes(ref highResActive);
            }
        }

        private static void SendMouseMoveImmediate(int dx, int dy)
        {
            if (dx == 0 && dy == 0) return;

            Action<int, int> sink = TestMoveSink;
            if (sink != null)
            {
                sink(dx, dy);
                return;
            }

            lock (_moveSendLock)
            {
                _moveInputBuf[0].type = INPUT_MOUSE;
                _moveInputBuf[0].u.mi.dx = dx;
                _moveInputBuf[0].u.mi.dy = dy;
                _moveInputBuf[0].u.mi.mouseData = 0;
                _moveInputBuf[0].u.mi.dwFlags = MOUSEEVENTF_MOVE;
                _moveInputBuf[0].u.mi.time = 0;
                _moveInputBuf[0].u.mi.dwExtraInfo = IntPtr.Zero;
                SendInput(1, _moveInputBuf, _inputSize);
            }
        }

        public static void MouseButton(byte button, byte action)
        {
            uint downFlag, upFlag;
            int idx;
            switch (button)
            {
                case 1: idx = 1; downFlag = MOUSEEVENTF_RIGHTDOWN; upFlag = MOUSEEVENTF_RIGHTUP; break;
                case 2: idx = 2; downFlag = MOUSEEVENTF_MIDDLEDOWN; upFlag = MOUSEEVENTF_MIDDLEUP; break;
                default: idx = 0; downFlag = MOUSEEVENTF_LEFTDOWN; upFlag = MOUSEEVENTF_LEFTUP; break;
            }

            lock (_lock)
            {
                var list = new List<INPUT>(4);
                if (action == 1) // down
                {
                    _heldMouse[idx] = true;
                    list.Add(MakeMouseBtn(downFlag));
                }
                else if (action == 0) // up
                {
                    _heldMouse[idx] = false;
                    list.Add(MakeMouseBtn(upFlag));
                }
                else if (action == 2) // click
                {
                    list.Add(MakeMouseBtn(downFlag));
                    list.Add(MakeMouseBtn(upFlag));
                }
                else if (action == 3) // double click
                {
                    list.Add(MakeMouseBtn(downFlag));
                    list.Add(MakeMouseBtn(upFlag));
                    list.Add(MakeMouseBtn(downFlag));
                    list.Add(MakeMouseBtn(upFlag));
                }
                if (list.Count > 0) SendBatch(list.ToArray());
            }
        }

        public static void MouseWheel(int dx, int dy, bool ctrlZoom)
        {
            var list = new List<INPUT>(4);
            if (ctrlZoom) list.Add(MakeKey(VK_CONTROL, false));
            if (dy != 0)
            {
                list.Add(new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion { mi = new MOUSEINPUT { mouseData = dy, dwFlags = MOUSEEVENTF_WHEEL } }
                });
            }
            if (dx != 0)
            {
                list.Add(new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion { mi = new MOUSEINPUT { mouseData = dx, dwFlags = MOUSEEVENTF_HWHEEL } }
                });
            }
            if (ctrlZoom) list.Add(MakeKey(VK_CONTROL, true));
            if (list.Count > 0) SendBatch(list.ToArray());
        }

        public static void SendKey(ushort vk, byte action, byte mods)
        {
            if (vk == 0) return;
            lock (_lock)
            {
                var list = new List<INPUT>(10);
                if (action == 2) // tap with optional transient modifiers
                {
                    if ((mods & 1) != 0) list.Add(MakeKey(VK_CONTROL, false));
                    if ((mods & 2) != 0) list.Add(MakeKey(VK_MENU, false));
                    if ((mods & 4) != 0) list.Add(MakeKey(VK_SHIFT, false));
                    if ((mods & 8) != 0) list.Add(MakeKey(VK_LWIN, false));

                    list.Add(MakeKey(vk, false));
                    list.Add(MakeKey(vk, true));

                    if ((mods & 8) != 0) list.Add(MakeKey(VK_LWIN, true));
                    if ((mods & 4) != 0) list.Add(MakeKey(VK_SHIFT, true));
                    if ((mods & 2) != 0) list.Add(MakeKey(VK_MENU, true));
                    if ((mods & 1) != 0) list.Add(MakeKey(VK_CONTROL, true));
                }
                else if (action == 1) // down
                {
                    _heldKeys.Add(vk);
                    list.Add(MakeKey(vk, false));
                }
                else if (action == 0) // up
                {
                    _heldKeys.Remove(vk);
                    list.Add(MakeKey(vk, true));
                }

                if (list.Count > 0) SendBatch(list.ToArray());
            }
        }

        public static void SendUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var list = new List<INPUT>(text.Length * 2);
            foreach (char ch in text)
            {
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    list.Add(MakeKey(0x0D, false));
                    list.Add(MakeKey(0x0D, true));
                    continue;
                }
                if (ch == '\t')
                {
                    list.Add(MakeKey(0x09, false));
                    list.Add(MakeKey(0x09, true));
                    continue;
                }
                list.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE }
                    }
                });
                list.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP }
                    }
                });
            }
            if (list.Count > 0) SendBatch(list.ToArray());
        }

        public static void ExecuteSpecialAction(byte code)
        {
            switch (code)
            {
                case 1: TapVk(0xAD); break; // Volume Mute
                case 2: TapVk(0xAE); break; // Volume Down
                case 3: TapVk(0xAF); break; // Volume Up
                case 4: TapVk(0xB3); break; // Media Play/Pause
                case 5: TapVk(0xB1); break; // Media Prev
                case 6: TapVk(0xB0); break; // Media Next
                case 7: TapVk(0xB2); break; // Media Stop
                case 8: SendKey(0x09, 2, 8); break; // Win + Tab (Task View)
                case 9: SendKey(0x44, 2, 8); break; // Win + D (Show Desktop)
                case 10: SendKey(0x09, 2, 2); break; // Alt + Tab
                case 11: SendKey(0x73, 2, 2); break; // Alt + F4
                case 12: SendKey(0x53, 2, 1 | 4); break; // Ctrl + Shift + S
                case 13: SendKey(0x53, 2, 4 | 8); break; // Win + Shift + S (Snip)
                case 14: TapVk(0xA6); break; // Browser Back
                case 15: TapVk(0xA7); break; // Browser Forward
                case 16: TapVk(0xAC); break; // Browser Home
            }
        }

        private static void TapVk(ushort vk)
        {
            SendBatch(new[] { MakeKey(vk, false), MakeKey(vk, true) });
        }

        public static void ReleaseAllHeldInputs()
        {
            lock (_pacerLock)
            {
                _mousePacer.Reset();
            }

            lock (_lock)
            {
                var list = new List<INPUT>();
                foreach (ushort vk in _heldKeys)
                {
                    list.Add(MakeKey(vk, true));
                }
                _heldKeys.Clear();

                if (_heldMouse[0]) { list.Add(MakeMouseBtn(MOUSEEVENTF_LEFTUP)); _heldMouse[0] = false; }
                if (_heldMouse[1]) { list.Add(MakeMouseBtn(MOUSEEVENTF_RIGHTUP)); _heldMouse[1] = false; }
                if (_heldMouse[2]) { list.Add(MakeMouseBtn(MOUSEEVENTF_MIDDLEUP)); _heldMouse[2] = false; }

                // Safety: also release common sticky modifiers if ever left down
                if (list.Count > 0) SendBatch(list.ToArray());
            }
        }

        private static INPUT MakeMouseBtn(uint flag)
        {
            return new INPUT
            {
                type = INPUT_MOUSE,
                u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag } }
            };
        }

        private static INPUT MakeKey(ushort vk, bool keyUp)
        {
            uint scan = MapVirtualKey(vk, 0);
            uint flags = 0;
            if (IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
            if (keyUp) flags |= KEYEVENTF_KEYUP;
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = (ushort)scan,
                        dwFlags = flags
                    }
                }
            };
        }

        private static bool IsExtendedKey(ushort vk)
        {
            switch (vk)
            {
                case 0x21: // PageUp
                case 0x22: // PageDown
                case 0x23: // End
                case 0x24: // Home
                case 0x25: // Left
                case 0x26: // Up
                case 0x27: // Right
                case 0x28: // Down
                case 0x2C: // PrintScreen
                case 0x2D: // Insert
                case 0x2E: // Delete
                case 0x5B: // LWin
                case 0x5C: // RWin
                case 0x5D: // Apps
                case 0x6F: // Numpad Divide
                case 0x90: // NumLock
                case 0xA3: // RCtrl
                case 0xA5: // RAlt
                    return true;
                default:
                    return false;
            }
        }

        private static void SendBatch(INPUT[] inputs)
        {
            Action<ushort, bool, uint> keySink = TestKeySink;
            if (keySink != null)
            {
                for (int i = 0; i < inputs.Length; i++)
                {
                    if (inputs[i].type == INPUT_KEYBOARD)
                    {
                        keySink(
                            inputs[i].u.ki.wVk,
                            (inputs[i].u.ki.dwFlags & KEYEVENTF_KEYUP) != 0,
                            inputs[i].u.ki.dwFlags);
                    }
                }
                return;
            }
            SendInput((uint)inputs.Length, inputs, _inputSize);
        }
    }
}
