using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Accessibility;
using Microsoft.Win32;
using Media = System.Windows.Media;

namespace ImeCaretIndicator
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool diag = Environment.GetEnvironmentVariable("IMETIP_DIAG") == "1";
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--diag", StringComparison.OrdinalIgnoreCase))
                        diag = true;
                }
            }

            bool created;
            using (var mutex = new Mutex(true, "Local\\ImeCaretIndicator", out created))
            {
                if (!created) return;
                try
                {
                    if (!Native.SetProcessDpiAwarenessContext(new IntPtr(-4)))
                        Native.SetProcessDPIAware();
                }
                catch
                {
                    try { Native.SetProcessDPIAware(); } catch { }
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var app = new HintApp(diag)) Application.Run(app);
            }
        }
    }

    enum CaretSource
    {
        None,
        GuiInfo,
        MsaaCaret,
        UiaSelection,
        UiaEmptyEdit,
        ImeCandidate,
        Pointer
    }

    [Flags]
    enum WakeReason
    {
        None = 0,
        Foreground = 1 << 0,
        Focus = 1 << 1,
        CaretShow = 1 << 2,
        ClickDown = 1 << 3,
        ClickUp = 1 << 4,
        ShiftTap = 1 << 5,
        ImeHotkey = 1 << 6,
        CapsKey = 1 << 7,
        Typing = 1 << 8,
        EnterKey = 1 << 9,
        CandidateShow = 1 << 10,
        Startup = 1 << 11,
        CaretRetry = 1 << 12
    }

    // Worker-owned. A Shift release requests a reading; it is not evidence of a toggle.
    sealed class ShiftConfirmation
    {
        const int SampleGapMs = 12;
        const int GuardMs = 230;
        const int TimeoutMs = 480;

        int _released, _since;
        string _candidate;
        bool _following;

        public bool Pending { get; private set; }
        public int NextTick { get; private set; }

        public void Reset()
        {
            Pending = false;
            _following = false;
            _candidate = null;
        }

        public void Begin(int released)
        {
            Reset();
            _released = released;
            Pending = true;
            NextTick = released;
        }

        // A null result leaves the last confirmed label alone. Only the initial
        // confirmation schedules probes; subsequent checks reuse normal caret follow.
        public string Observe(string reading, string current, int now, out bool confirmed)
        {
            confirmed = false;
            if (!Pending && !_following) return reading;

            if (_following && reading == current)
            {
                _candidate = null;
                return current;
            }

            if (reading != _candidate)
            {
                _candidate = reading;
                _since = now;
            }

            int stable = unchecked(now - _since);
            if (_following)
            {
                if (reading == null || stable < GuardMs) return null;
                _candidate = null;
                return reading;
            }

            int elapsed = unchecked(now - _released);
            // Two independent readings of a new mode are sufficient. Only the
            // unchanged mode may be a stale pre-release value from a slow IME.
            bool changed = reading != null && reading != current;
            if (reading != null && stable >= SampleGapMs && (changed || elapsed >= GuardMs))
            {
                Pending = false;
                _following = true;
                _candidate = null;
                confirmed = true; // Also refresh the badge when the IME stayed unchanged.
                return reading;
            }

            if (elapsed >= TimeoutMs)
                Reset();
            else
            {
                // Probe promptly at first, then back off if IMM is still catching up.
                // Unrelated caret/focus wakes must not postpone a pending confirmation.
                int wait = changed ? SampleGapMs - stable : (elapsed < 60 ? SampleGapMs : 30);
                if (!changed && elapsed < GuardMs) wait = Math.Min(wait, GuardMs - elapsed);
                NextTick = unchecked(now + Math.Min(wait, TimeoutMs - elapsed));
            }
            return null;
        }
    }

    sealed class HintApp : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "ImeCaretIndicator";
        const int HoldMs = 1200;
        const int FollowIntervalMs = 55;
        const int TypingWatchMs = 1400;

        // UI-thread only components
        readonly Overlay _overlay = new Overlay();
        readonly Control _marshal;
        readonly System.Windows.Forms.Timer _fade = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _hideTimer = new System.Windows.Forms.Timer();
        readonly NotifyIcon _tray;
        readonly MenuItem _autoStartItem;
        readonly uint _selfPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        readonly StringBuilder _clsBuf = new StringBuilder(128);
        readonly StringBuilder _titleBuf = new StringBuilder(128);

        // WinEvent hooks on UI thread (async out-of-context, zero blocking)
        Native.WinEventDelegate _winEventProc;
        IntPtr _hookForeground;
        IntPtr _hookCapture;
        IntPtr _hookFocus;
        IntPtr _hookShow;

        // Raw keyboard messages and the compatibility hook run on the same thread.
        Thread _kbdThread;
        uint _kbdThreadId;
        readonly ManualResetEventSlim _kbdReady = new ManualResetEventSlim(false);
        Native.HookProc _kbdHookProc;
        IntPtr _kbdHook;
        bool _rawKeyboard;
        bool _shiftDown;
        bool _shiftUsedOtherKey;
        int _lastTypingWakeTick;

        // Dedicated MTA background worker for all cross-process calls (IME / MSAA / UIA)
        readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);
        readonly object _sigLock = new object();
        WakeReason _pendingReasons;
        int _earliestRunTick;
        bool _pendingClickIBeam;
        IntPtr _pendingClickRoot;
        POINT _pendingClickPos;
        bool _hasPendingClickPos;
        int _shiftTapTick;
        long _diagShiftStart;
        IntPtr _pendingCandHwnd;
        volatile bool _stopping;
        volatile bool _overlayActive;
        int _overlaySeq;
        Thread _workerThread;

        // Worker-owned state (accessed only on _workerThread)
        readonly string _diagPath;
        readonly CandidateTracker _candidates = new CandidateTracker();
        readonly Dictionary<IntPtr, WindowAnchor> _anchors = new Dictionary<IntPtr, WindowAnchor>();
        readonly Dictionary<IntPtr, ClickHint> _clickHints = new Dictionary<IntPtr, ClickHint>();
        UiaCaret _uia;
        bool _uiaInitAttempted;
        string _state;
        bool _capsOn;
        IntPtr _focus;
        RECT _shownCaret;
        CaretSource _shownSource = CaretSource.None;
        IntPtr _lastGuiFocus;
        RECT _lastGuiCaret;
        bool _hasLastGui;
        IntPtr _lastCaretHwnd;
        IntPtr _retryCaretFocus;
        readonly ShiftConfirmation _shift = new ShiftConfirmation();
        IntPtr _inputFocus;
        int _typingWatchUntilTick;
        int _followUntilTick;
        int _lastFollowTick;

        // UI fade state
        int _fadeFrom, _fadeTo, _fadeMs;
        int _fadeStartTick;
        bool _hiding;
        string _lastTrayText = "输入法提示";
        readonly IntPtr _ibeamCursor;

        struct WindowAnchor
        {
            public int DxLeft;
            public int MinDxLeft;
            public int DyEdge;
            public bool FromBottom;
            public int Height;
            public int Dpi;
            public CaretSource Source;
            public int UpdatedTick;
        }

        struct ClickHint
        {
            public int DyEdge;
            public bool FromBottom;
            public int Dpi;
            public int UpdatedTick;
        }

        public HintApp() : this(false) { }

        public HintApp(bool diag)
        {
            if (diag) _diagPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ImeTip_diag.log");
            EnsureAutoStart();

            _ibeamCursor = Native.LoadCursor(IntPtr.Zero, new IntPtr(32513 /*IDC_IBEAM*/));

            _marshal = new Control();
            var handle = _marshal.Handle; // force handle creation on UI thread
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Failed to create marshal window.");

            _autoStartItem = new MenuItem("开机启动", ToggleAutoStart);
            _autoStartItem.Checked = IsAutoStartOn();
            var menu = new ContextMenu(new[]
            {
                _autoStartItem,
                new MenuItem("-"),
                new MenuItem("退出", (s, e) => ExitApp())
            });

            _tray = new NotifyIcon
            {
                Icon = MakeIcon(),
                Text = _lastTrayText,
                Visible = true,
                ContextMenu = menu
            };

            _fade.Interval = 16;
            _fade.Tick += FadeTick;

            _hideTimer.Interval = HoldMs;
            _hideTimer.Tick += delegate
            {
                _hideTimer.Stop();
                HideUi();
            };

            StartWinEvents();
            StartKeyboardHookThread();

            _workerThread = new Thread(WorkerLoop)
            {
                Name = "ImeTip.Worker",
                IsBackground = true
            };
            _workerThread.SetApartmentState(ApartmentState.MTA);
            _workerThread.Start();

            SignalWorker(WakeReason.Startup, 0);
        }

        void StartWinEvents()
        {
            _winEventProc = OnWinEvent;
            const uint flags = 0x0002; // WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS
            _hookForeground = Native.SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, _winEventProc, 0, 0, flags); // EVENT_SYSTEM_FOREGROUND
            _hookCapture = Native.SetWinEventHook(0x0008, 0x0009, IntPtr.Zero, _winEventProc, 0, 0, flags);    // EVENT_SYSTEM_CAPTURESTART..END
            _hookFocus = Native.SetWinEventHook(0x8005, 0x8005, IntPtr.Zero, _winEventProc, 0, 0, flags);      // EVENT_OBJECT_FOCUS
            _hookShow = Native.SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, _winEventProc, 0, 0, flags);       // EVENT_OBJECT_SHOW
        }

        void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (_stopping || hwnd == IntPtr.Zero) return;

            if (evt == 0x0003 /*EVENT_SYSTEM_FOREGROUND*/)
            {
                SignalWorker(WakeReason.Foreground, 20);
                return;
            }

            if (evt == 0x8005 /*EVENT_OBJECT_FOCUS*/)
            {
                if (idObject == 0 || idObject == -4 /*OBJID_CLIENT*/ || idChild != 0)
                {
                    POINT pos;
                    if (IsIBeamCursorFast(out pos))
                    {
                        IntPtr root = Native.GetAncestor(hwnd, 2 /*GA_ROOT*/);
                        lock (_sigLock)
                        {
                            _pendingClickIBeam = true;
                            _pendingClickRoot = root != IntPtr.Zero ? root : hwnd;
                            _pendingClickPos = pos;
                            _hasPendingClickPos = true;
                        }
                    }
                    SignalWorker(WakeReason.Focus, 15);
                }
                return;
            }

            if (evt == 0x0008 /*EVENT_SYSTEM_CAPTURESTART*/ || evt == 0x0009 /*EVENT_SYSTEM_CAPTUREEND*/)
            {
                POINT pos;
                bool ibeam = IsIBeamCursorFast(out pos);
                bool isUp = (evt == 0x0009);
                // Ignore clicks with non-IBeam cursor unless releasing capture over an already tracked I-Beam click
                if (!ibeam && !isUp) return;

                IntPtr root = Native.GetAncestor(hwnd, 2 /*GA_ROOT*/);
                if (root == IntPtr.Zero) root = hwnd;

                lock (_sigLock)
                {
                    if (isUp)
                    {
                        if (!ibeam && !_pendingClickIBeam) return;
                        _pendingClickIBeam = _pendingClickIBeam || ibeam;
                    }
                    else
                    {
                        _pendingClickIBeam = true;
                    }
                    _pendingClickRoot = root;
                    if (ibeam)
                    {
                        _pendingClickPos = pos;
                        _hasPendingClickPos = true;
                    }
                }
                SignalWorker(isUp ? WakeReason.ClickUp : WakeReason.ClickDown, isUp ? 35 : 25);
                return;
            }

            if (evt == 0x8002 /*EVENT_OBJECT_SHOW*/)
            {
                if (idChild != 0) return;
                if (idObject == -8 /*OBJID_CARET*/)
                {
                    SignalWorker(WakeReason.CaretShow, 10);
                    return;
                }
                if (idObject == 0 /*OBJID_WINDOW*/)
                {
                    uint pid;
                    Native.GetWindowThreadProcessId(hwnd, out pid);
                    if (pid == 0 || pid == _selfPid) return;
                    if (IsCandidateClassFast(hwnd))
                    {
                        lock (_sigLock) { _pendingCandHwnd = hwnd; }
                        SignalWorker(WakeReason.CandidateShow, 0);
                    }
                }
            }
        }

        bool IsIBeamCursorFast(out POINT pos)
        {
            pos = new POINT();
            if (_ibeamCursor == IntPtr.Zero) return false;
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            if (!Native.GetCursorInfo(ref ci)) return false;
            pos = ci.ptScreenPos;
            return (ci.flags & 1 /*CURSOR_SHOWING*/) != 0 && ci.hCursor == _ibeamCursor;
        }

        bool IsCandidateClassFast(IntPtr hwnd)
        {
            _clsBuf.Length = 0;
            int n = Native.GetClassName(hwnd, _clsBuf, _clsBuf.Capacity);
            if (n <= 0) return false;
            string cls = _clsBuf.ToString();

            if (cls.IndexOf("Decoration", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            if (cls.IndexOf("Candidate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("Weasel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("IMECand", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("CandWnd", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("TSF_Cand", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("SogouPY", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            if (cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
            {
                _titleBuf.Length = 0;
                int tn = Native.GetWindowText(hwnd, _titleBuf, _titleBuf.Capacity);
                if (tn > 0)
                {
                    string title = _titleBuf.ToString();
                    if (title.IndexOf("Text Input", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        title.IndexOf("输入", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }

            return false;
        }

        void StartKeyboardHookThread()
        {
            _kbdThread = new Thread(KeyboardHookThreadProc)
            {
                Name = "ImeTip.KbdHook",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _kbdThread.Start();
            _kbdReady.Wait(2000);
        }

        void KeyboardHookThreadProc()
        {
            _kbdThreadId = Native.GetCurrentThreadId();
            var module = Native.GetModuleHandle(null);
            // A message-only window receives physical input even if Windows drops the LL hook.
            var sink = Native.CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0,
                new IntPtr(-3) /*HWND_MESSAGE*/, IntPtr.Zero, module, IntPtr.Zero);
            var keyboard = new RAWINPUTDEVICE { usagePage = 1, usage = 6, flags = 0x100 /*RIDEV_INPUTSINK*/, target = sink };
            uint deviceSize = (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE));
            uint headerSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
            uint packetSize = (uint)Marshal.SizeOf(typeof(RAWKEYBOARDINPUT));
            _rawKeyboard = sink != IntPtr.Zero && Native.RegisterRawInputDevices(ref keyboard, 1, deviceSize);

            _kbdHookProc = HandleKeyboard;
            _kbdHook = Native.SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _kbdHookProc, module, 0);
            _kbdReady.Set();

            try
            {
                MSG msg;
                while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == 0x00FF /*WM_INPUT*/ && msg.hwnd == sink && !_stopping)
                    {
                        uint size = packetSize;
                        RAWKEYBOARDINPUT input;
                        if (Native.GetRawInputData(msg.lParam, 0x10000003 /*RID_INPUT*/, out input, ref size, headerSize) == packetSize &&
                            input.header.type == 1 /*RIM_TYPEKEYBOARD*/ && input.vkey < 0xFF && input.makeCode != 0xFF)
                            OnKeyboardInput(input.vkey, (input.flags & 1 /*RI_KEY_BREAK*/) == 0);
                    }
                    // Let the window's default procedure release the raw input packet.
                    Native.DispatchMessage(ref msg);
                }
            }
            finally
            {
                if (_kbdHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_kbdHook);
                if (_rawKeyboard)
                {
                    keyboard.flags = 1; // RIDEV_REMOVE
                    keyboard.target = IntPtr.Zero;
                    Native.RegisterRawInputDevices(ref keyboard, 1, deviceSize);
                }
                if (sink != IntPtr.Zero) Native.DestroyWindow(sink);
            }
        }

        IntPtr HandleKeyboard(int nCode, IntPtr wParam, IntPtr lParam)
        {
            // Software keyboards can generate injected events without a raw device packet.
            // Never handle a physical Shift through both paths.
            if (nCode >= 0 && !_stopping && (!_rawKeyboard || (Marshal.ReadInt32(lParam, 8) & 0x10 /*LLKHF_INJECTED*/) != 0))
            {
                int msg = wParam.ToInt32();
                OnKeyboardInput(Marshal.ReadInt32(lParam), msg == 0x0100 || msg == 0x0104);
            }
            return Native.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        void OnKeyboardInput(int vk, bool down)
        {
            // RAWKEYBOARD can report generic VK_SHIFT; the LL hook normally reports a side.
            if (vk == 0x10 || vk == 0xA0 || vk == 0xA1)
            {
                if (down)
                {
                    if (!_shiftDown)
                    {
                        _shiftDown = true;
                        _shiftUsedOtherKey = false;
                    }
                }
                else if (_shiftDown)
                {
                    _shiftDown = false;
                    if (!_shiftUsedOtherKey)
                    {
                        SignalWorker(WakeReason.ShiftTap, 0);
                    }
                    else if ((Native.GetAsyncKeyState(0x12) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x11) & 0x8000) != 0)
                        SignalWorker(WakeReason.ImeHotkey, 25);
                }
                return;
            }

            if (down && _shiftDown) _shiftUsedOtherKey = true;
            if (vk == 0x14 /*VK_CAPITAL*/)
                SignalWorker(WakeReason.CapsKey, 18);
            else if (down && vk == 0x0D /*VK_RETURN*/)
                SignalWorker(WakeReason.EnterKey, 0);
            else if (down && vk == 0x20 /*VK_SPACE*/)
            {
                bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
                if (ctrl || win) SignalWorker(WakeReason.ImeHotkey, 25);
                else SignalTypingThrottled();
            }
            else if (down && (vk == 0x08 || vk == 0x2E || (vk >= 0x30 && vk <= 0x5A) || (vk >= 0xBA && vk <= 0xDF)))
                SignalTypingThrottled();
        }

        void SignalTypingThrottled()
        {
            int now = Environment.TickCount;
            if (unchecked(now - _lastTypingWakeTick) < 120) return;
            _lastTypingWakeTick = now;
            SignalWorker(WakeReason.Typing, 0);
        }

        void SignalWorker(WakeReason reason, int delayMs)
        {
            if (_stopping) return;
            int now = Environment.TickCount;
            int target = unchecked(now + delayMs);
            lock (_sigLock)
            {
                if (reason == WakeReason.ShiftTap)
                {
                    Volatile.Write(ref _shiftTapTick, now);
                    if (_diagPath != null) Interlocked.Exchange(ref _diagShiftStart, System.Diagnostics.Stopwatch.GetTimestamp());
                    Interlocked.Increment(ref _overlaySeq);
                }
                if (_pendingReasons == WakeReason.None)
                {
                    _earliestRunTick = target;
                }
                else if (delayMs == 0 || unchecked(target - _earliestRunTick) < 0)
                {
                    _earliestRunTick = target;
                }
                _pendingReasons |= reason;
            }
            _wakeEvent.Set();
        }

        void WorkerLoop()
        {
            try
            {
                while (!_stopping)
                {
                    int waitMs = ComputeWaitMs();
                    if (waitMs > 0 || waitMs == Timeout.Infinite)
                    {
                        _wakeEvent.WaitOne(waitMs);
                        if (_stopping) break;
                    }

                    WakeReason reasons;
                    bool clickIBeam;
                    IntPtr clickRoot;
                    POINT clickPos;
                    bool hasClickPos;
                    int shiftTapTick;
                    IntPtr candHwnd;

                    lock (_sigLock)
                    {
                        // A Shift confirmation can be due before a delayed click or
                        // caret retry. Leave the later event queued for its own tick.
                        reasons = _pendingReasons;
                        if (reasons != WakeReason.None && unchecked(_earliestRunTick - Environment.TickCount) > 2)
                            reasons = WakeReason.None;
                        else
                            _pendingReasons = WakeReason.None;
                        clickIBeam = _pendingClickIBeam;
                        clickRoot = _pendingClickRoot;
                        clickPos = _pendingClickPos;
                        hasClickPos = _hasPendingClickPos;
                        _hasPendingClickPos = false;
                        shiftTapTick = _shiftTapTick;
                        candHwnd = (reasons & WakeReason.CandidateShow) != 0 ? _pendingCandHwnd : IntPtr.Zero;
                        if (reasons != WakeReason.None)
                        {
                            if ((reasons & WakeReason.ClickUp) != 0 ||
                                ((reasons & (WakeReason.Focus | WakeReason.Foreground)) != 0 && (reasons & WakeReason.ClickDown) == 0))
                                _pendingClickIBeam = false;
                            if ((reasons & WakeReason.CandidateShow) != 0) _pendingCandHwnd = IntPtr.Zero;
                        }
                    }

                    ProcessWorkerTick(reasons, clickIBeam, clickRoot, clickPos, hasClickPos, shiftTapTick, candHwnd);
                }
            }
            catch
            {
                // Keep background thread from crashing process on shutdown races
            }
            finally
            {
                if (_uia != null) { _uia.Dispose(); _uia = null; }
            }
        }

        int ComputeWaitMs()
        {
            int now = Environment.TickCount;
            int wait = Timeout.Infinite;

            lock (_sigLock)
            {
                if (_pendingReasons != WakeReason.None)
                {
                    int rem = unchecked(_earliestRunTick - now);
                    if (rem <= 0) return 0;
                    wait = rem;
                }
            }

            if (_shift.Pending)
                wait = ClampWait(wait, unchecked(_shift.NextTick - now));

            if (_overlayActive)
            {
                int left = unchecked(_followUntilTick - now);
                if (left > 0)
                {
                    int nextFollow = FollowIntervalMs - unchecked(now - _lastFollowTick);
                    wait = ClampWait(wait, nextFollow <= 0 ? 1 : nextFollow);
                }
            }

            if (unchecked(_typingWatchUntilTick - now) > 0 && _candidates.HasKnown)
            {
                wait = ClampWait(wait, 120);
            }

            return wait;
        }

        static int ClampWait(int current, int candidate)
        {
            if (candidate < 1) candidate = 1;
            if (current == Timeout.Infinite || candidate < current) return candidate;
            return current;
        }

        void ProcessWorkerTick(WakeReason reasons, bool clickIBeam, IntPtr clickRoot, POINT clickPos, bool hasClickPos, int shiftTapTick, IntPtr candHwnd)
        {
            int now = Environment.TickCount;

            if (hasClickPos && clickRoot != IntPtr.Zero)
            {
                RECT clickWin;
                if (Native.GetWindowRect(clickRoot, out clickWin))
                {
                    SaveClickHint(clickRoot, clickWin, Native.GetWindowMonitorDpi(clickRoot), clickPos, now);
                }
            }

            if (candHwnd != IntPtr.Zero)
                _candidates.Remember(candHwnd);

            if ((reasons & WakeReason.EnterKey) != 0)
                ResetAnchorToLineStart(_focus);

            if ((reasons & WakeReason.Typing) != 0)
                _typingWatchUntilTick = unchecked(now + TypingWatchMs);

            bool hasTrigger = (reasons & (WakeReason.Foreground | WakeReason.Focus | WakeReason.CaretShow |
                                          WakeReason.ClickDown | WakeReason.ClickUp | WakeReason.ShiftTap |
                                          WakeReason.ImeHotkey | WakeReason.CapsKey | WakeReason.Startup | WakeReason.CaretRetry)) != 0;

            bool needFollow = _overlayActive && unchecked(_followUntilTick - now) > 0 &&
                              unchecked(now - _lastFollowTick) >= FollowIntervalMs - 5;

            bool needCandWatch = (reasons & (WakeReason.CandidateShow | WakeReason.Typing)) != 0 ||
                                 (unchecked(_typingWatchUntilTick - now) > 0 && _candidates.HasKnown);

            bool shiftDue = _shift.Pending && unchecked(now - _shift.NextTick) >= 0;
            if (!hasTrigger && !needFollow && !shiftDue && !needCandWatch)
                return;

            IntPtr fg = Native.GetForegroundWindow();
            uint pid;
            uint tid = Native.GetWindowThreadProcessId(fg, out pid);
            if (tid == 0 || pid == _selfPid)
            {
                _shift.Reset();
                _inputFocus = IntPtr.Zero;
                _retryCaretFocus = IntPtr.Zero;
                if (_overlayActive) PostHide();
                return;
            }

            int dpi = Native.GetWindowMonitorDpi(fg);

            GUITHREADINFO gti;
            bool haveGti = Native.TryGetGuiThreadInfo(tid, out gti);
            IntPtr hwndFocus = haveGti && gti.hwndFocus != IntPtr.Zero ? gti.hwndFocus : fg;

            RECT winRect;
            bool haveWin = Native.GetWindowRect(fg, out winRect);

            // Check fast system caret first so an approximate candidate box cannot overwrite a real caret anchor.
            RECT sysCaret = new RECT();
            bool haveSysCaret = haveGti && TrySystemCaret(gti, out sysCaret) && InsideWindow(winRect, haveWin, sysCaret);
            if (haveSysCaret && haveWin)
            {
                SaveWindowAnchor(fg, winRect, dpi, sysCaret, CaretSource.GuiInfo);
            }

            // Fast O(1) check against event-discovered candidate HWNDs (zero EnumWindows)
            int hintY = 0;
            bool hasHintY = haveWin && TryGetCandidateHintY(fg, winRect, dpi, out hintY);
            RECT liveCandCaret;
            bool haveLiveCand = _candidates.TryGetLiveCaret(winRect, haveWin, dpi, hasHintY, hintY, out liveCandCaret);
            if (haveLiveCand && haveWin && !haveSysCaret)
            {
                SaveWindowAnchor(fg, winRect, dpi, liveCandCaret, CaretSource.ImeCandidate);
            }

            // If we only woke up to watch candidate windows while typing (overlay not shown), we're done
            if (!hasTrigger && !needFollow && !shiftDue)
                return;

            bool capsNow = (Native.GetKeyState(0x14 /*VK_CAPITAL*/) & 1) != 0;
            bool capsChanged = capsNow != _capsOn;
            _capsOn = capsNow;

            bool focusChanged = fg != _focus;
            bool retryCaret = (reasons & WakeReason.CaretRetry) != 0 &&
                              !focusChanged && _retryCaretFocus == hwndFocus;
            if (focusChanged || (reasons & WakeReason.CaretRetry) != 0)
                _retryCaretFocus = IntPtr.Zero;
            bool inputChanged = focusChanged || hwndFocus != _inputFocus;
            _inputFocus = hwndFocus;
            if (inputChanged || capsChanged || (reasons & (WakeReason.ImeHotkey | WakeReason.CapsKey)) != 0 ||
                (!_shift.Pending && !_overlayActive && !retryCaret))
                _shift.Reset();
            if ((reasons & WakeReason.ShiftTap) != 0 && !focusChanged && !capsNow)
                _shift.Begin(shiftTapTick);

            string reading = ImeState.Query(fg, hwndFocus, tid);
            if (shiftTapTick != Volatile.Read(ref _shiftTapTick)) return;

            bool checkingShift = _shift.Pending;
            bool shiftConfirmed;
            string state = _shift.Observe(reading, _state, Environment.TickCount, out shiftConfirmed);
            if (checkingShift && !shiftConfirmed)
            {
                // Never let a focus, caret or retry wake publish an unconfirmed label.
                if (needFollow) _lastFollowTick = now;
                return;
            }
            if (shiftConfirmed) reasons |= WakeReason.ShiftTap;
            long confirmedAt = shiftConfirmed && _diagPath != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            if (reasons == WakeReason.Startup)
            {
                _state = state ?? "英";
                _focus = fg;
                return;
            }

            bool stateChanged = state != null && _state != null && state != _state;
            bool clickShow = (reasons & (WakeReason.ClickDown | WakeReason.ClickUp)) != 0;
            bool clickReleasedIBeam = (reasons & WakeReason.ClickUp) != 0 && clickIBeam &&
                                      (clickRoot == IntPtr.Zero || clickRoot == fg);
            bool explicitInputChange = stateChanged || capsChanged || retryCaret || shiftConfirmed ||
                                       (reasons & WakeReason.ImeHotkey) != 0 ||
                                       (capsNow && (reasons & WakeReason.ShiftTap) != 0);

            if (focusChanged)
            {
                _hasLastGui = false;
                _lastCaretHwnd = IntPtr.Zero;
            }

            if (state != null) _state = state;
            else if (_state == null) _state = "英";
            _focus = fg;

            IntPtr curCaretHwnd = haveGti ? gti.hwndCaret : IntPtr.Zero;
            bool newCaretAppeared = (reasons & WakeReason.CaretShow) != 0 &&
                                    curCaretHwnd != IntPtr.Zero && curCaretHwnd != _lastCaretHwnd;
            if (curCaretHwnd != IntPtr.Zero) _lastCaretHwnd = curCaretHwnd;

            bool wantShow = explicitInputChange || focusChanged || clickShow ||
                            newCaretAppeared ||
                            ((reasons & WakeReason.Focus) != 0 && (curCaretHwnd != IntPtr.Zero || clickIBeam));

            if (wantShow)
            {
                // While following the same input, change the text at the current
                // position first. The next follow tick tracks any caret movement.
                if (shiftConfirmed && !inputChanged && _overlayActive && !clickShow &&
                    (reasons & (WakeReason.Foreground | WakeReason.Focus)) == 0 &&
                    unchecked(_followUntilTick - now) > 0 && InsideWindow(winRect, haveWin, _shownCaret))
                {
                    _followUntilTick = unchecked(now + HoldMs);
                    PostShow(_state, _shownCaret, dpi, true, confirmedAt);
                    return;
                }

                bool allowAccessibility = explicitInputChange || clickIBeam || focusChanged;
                RECT caret;
                CaretSource source;
                bool readonlyDoc;
                bool nonEditableControl;

                bool valid = TryDirectCaret(fg, hwndFocus, haveGti, gti, winRect, haveWin,
                    allowAccessibility, out caret, out source, out readonlyDoc, out nonEditableControl);
                if (fg != Native.GetForegroundWindow() || shiftTapTick != Volatile.Read(ref _shiftTapTick)) return;
                if (valid && haveWin && (source == CaretSource.GuiInfo || source == CaretSource.MsaaCaret))
                {
                    SaveWindowAnchor(fg, winRect, dpi, caret, source);
                }

                if (!valid && !readonlyDoc && !nonEditableControl)
                {
                    // UIA can briefly have no focused text range in the middle of a terminal redraw.
                    // Retry once for this input site before falling back away from the caret.
                    if (explicitInputChange && !retryCaret && !haveLiveCand)
                    {
                        _retryCaretFocus = hwndFocus;
                        SignalWorker(WakeReason.CaretRetry, FollowIntervalMs);
                    }
                    else if (explicitInputChange || clickReleasedIBeam)
                    {
                        if (haveLiveCand)
                        {
                            caret = liveCandCaret;
                            source = CaretSource.ImeCandidate;
                            valid = true;
                        }
                        else if (haveWin && TryGetWindowAnchor(fg, winRect, dpi, out caret, out source))
                        {
                            valid = true;
                        }
                        else if (explicitInputChange && ImeState.HasImeContext(fg, hwndFocus))
                        {
                            POINT mp;
                            if (Native.GetCursorPos(out mp) && Native.InVirtualScreen(mp.X, mp.Y))
                            {
                                int pointerDpi = Native.GetPointMonitorDpi(mp.X, mp.Y, dpi);
                                int lineH = Math.Max(16, pointerDpi * 18 / 96);
                                int x = mp.X + pointerDpi * 8 / 96;
                                caret = new RECT(x, mp.Y - 2, x + 1, mp.Y + lineH);
                                source = CaretSource.Pointer;
                                valid = true;
                            }
                        }
                    }
                }

                if (_diagPath != null)
                {
                    LogDiag(reasons, fg, gti, haveGti, stateChanged, capsChanged, focusChanged, clickShow, clickReleasedIBeam,
                        readonlyDoc, nonEditableControl, valid, source, caret);
                }

                if (valid)
                {
                    string label = capsNow ? "大" : (_state ?? "英");
                    _shownCaret = caret;
                    _shownSource = source;
                    _followUntilTick = unchecked(now + HoldMs);
                    _lastFollowTick = now;
                    PostShow(label, caret, dpi, shiftConfirmed || retryCaret, confirmedAt);
                }
                else if (focusChanged || explicitInputChange)
                {
                    PostHide();
                }
                return;
            }

            // Active follow while overlay is visible (stops automatically after HoldMs)
            if (needFollow)
            {
                _lastFollowTick = now;
                RECT movedCaret;
                CaretSource movedSource;
                if (TryFollowCaret(tid, fg, hwndFocus, haveGti, gti, winRect, haveWin, haveLiveCand, liveCandCaret, out movedCaret, out movedSource))
                {
                    if (shiftTapTick != Volatile.Read(ref _shiftTapTick)) return;
                    if (haveWin && (movedSource == CaretSource.GuiInfo || movedSource == CaretSource.MsaaCaret))
                        SaveWindowAnchor(fg, winRect, dpi, movedCaret, movedSource);

                    // A one-pixel move can cross a DPI boundary. A font/zoom change
                    // can move only the lower edge of the caret.
                    if (movedSource != _shownSource ||
                        movedCaret.Left != _shownCaret.Left || movedCaret.Top != _shownCaret.Top ||
                        movedCaret.Right != _shownCaret.Right || movedCaret.Bottom != _shownCaret.Bottom)
                    {
                        string label = capsNow ? "大" : (_state ?? "英");
                        _shownCaret = movedCaret;
                        _shownSource = movedSource;
                        _followUntilTick = unchecked(now + HoldMs);
                        PostShow(label, movedCaret, dpi);
                    }
                }
            }
        }

        UiaCaret EnsureUia()
        {
            if (!_uiaInitAttempted)
            {
                _uiaInitAttempted = true;
                _uia = new UiaCaret();
            }
            return _uia;
        }

        bool TryDirectCaret(
            IntPtr fg, IntPtr hwndFocus,
            bool haveGti, GUITHREADINFO gti,
            RECT winRect, bool haveWin,
            bool allowAccessibility,
            out RECT caret, out CaretSource source,
            out bool readonlyDoc, out bool nonEditableControl)
        {
            caret = new RECT();
            source = CaretSource.None;
            readonlyDoc = false;
            nonEditableControl = false;

            // Tier 1: System caret (zero accessibility overhead, zero cross-process COM)
            if (haveGti && TrySystemCaret(gti, out caret) && InsideWindow(winRect, haveWin, caret))
            {
                _lastGuiFocus = hwndFocus;
                _lastGuiCaret = caret;
                _hasLastGui = true;
                source = CaretSource.GuiInfo;
                return true;
            }

            // Tier 2: MSAA OBJID_CARET (only when allowed; skips casual non-input clicks)
            if (allowAccessibility && TryCaretMsaa(hwndFocus, fg, out caret) && InsideWindow(winRect, haveWin, caret))
            {
                _hasLastGui = false;
                source = CaretSource.MsaaCaret;
                return true;
            }

            // A failed lookup belongs to this request, not the entire window: a terminal's
            // tabs, command palette and text panes can all share one top-level HWND.
            if (allowAccessibility && EnsureUia().TryProbe(fg, hwndFocus, out caret, out source, out readonlyDoc, out nonEditableControl) &&
                !readonlyDoc && Native.InVirtualScreen(caret.Left, caret.Top) && InsideWindow(winRect, haveWin, caret))
            {
                _hasLastGui = false;
                return true;
            }

            // GuiInfo false-negative hold while text is selected in classic Win32 controls
            if (_hasLastGui && _lastGuiFocus == hwndFocus && !readonlyDoc && InsideWindow(winRect, haveWin, _lastGuiCaret))
            {
                caret = _lastGuiCaret;
                source = CaretSource.GuiInfo;
                return true;
            }

            return false;
        }

        bool TryFollowCaret(
            uint tid, IntPtr fg, IntPtr hwndFocus,
            bool haveGti, GUITHREADINFO gti,
            RECT winRect, bool haveWin,
            bool haveLiveCand, RECT liveCandCaret,
            out RECT caret, out CaretSource source)
        {
            caret = new RECT();
            source = _shownSource;

            if (_shownSource == CaretSource.GuiInfo)
            {
                if (haveGti && TrySystemCaret(gti, out caret) && InsideWindow(winRect, haveWin, caret))
                {
                    _lastGuiFocus = hwndFocus;
                    _lastGuiCaret = caret;
                    _hasLastGui = true;
                    return true;
                }
                return false;
            }

            if (_shownSource == CaretSource.MsaaCaret)
            {
                return TryCaretMsaa(hwndFocus, fg, out caret) && InsideWindow(winRect, haveWin, caret);
            }

            if (_shownSource == CaretSource.UiaSelection)
            {
                if (_uia != null && _uia.TryTrackFocused(out caret) && Native.InVirtualScreen(caret.Left, caret.Top) && InsideWindow(winRect, haveWin, caret))
                {
                    source = CaretSource.UiaSelection;
                    return true;
                }
                return false;
            }

            if (haveGti && TrySystemCaret(gti, out caret) && InsideWindow(winRect, haveWin, caret))
            {
                _lastGuiFocus = hwndFocus;
                _lastGuiCaret = caret;
                _hasLastGui = true;
                source = CaretSource.GuiInfo;
                return true;
            }
            if (TryCaretMsaa(hwndFocus, fg, out caret) && InsideWindow(winRect, haveWin, caret))
            {
                source = CaretSource.MsaaCaret;
                return true;
            }
            if (_shownSource == CaretSource.UiaEmptyEdit && _uia != null)
            {
                if (_uia.TryTrackFocused(out caret) && Native.InVirtualScreen(caret.Left, caret.Top) && InsideWindow(winRect, haveWin, caret))
                {
                    source = CaretSource.UiaSelection;
                    return true;
                }
            }
            if (haveLiveCand && InsideWindow(winRect, haveWin, liveCandCaret))
            {
                caret = liveCandCaret;
                source = CaretSource.ImeCandidate;
                return true;
            }

            return false;
        }

        static bool TrySystemCaret(GUITHREADINFO gti, out RECT caret)
        {
            caret = new RECT();
            IntPtr hwnd = gti.hwndCaret;
            if (hwnd == IntPtr.Zero) return false;
            RECT rc = gti.rcCaret;
            if (rc.Right < rc.Left || rc.Bottom < rc.Top) return false;
            if (rc.Left == 0 && rc.Top == 0 && (rc.Right - rc.Left) <= 1 && (rc.Bottom - rc.Top) <= 1) return false;

            POINT pt;
            int physW, physH;
            Native.ClientToPhysicalRect(hwnd, rc.Left, rc.Top, Math.Max(1, rc.Right - rc.Left), rc.Bottom - rc.Top, out pt, out physW, out physH);

            IntPtr fontHwnd = gti.hwndFocus != IntPtr.Zero ? gti.hwndFocus : hwnd;
            int fontH = Native.GetFontHeight(fontHwnd);
            int h = Math.Max(physH, fontH);
            if (h < 8) h = Math.Max(16, Native.GetWindowMonitorDpi(hwnd) * 18 / 96);
            if (h > 180) return false;

            caret = new RECT(pt.X, pt.Y, pt.X + Math.Max(1, physW), pt.Y + h);
            return Native.InVirtualScreen(caret.Left, caret.Top);
        }

        static bool TryCaretMsaa(IntPtr hwndFocus, IntPtr fg, out RECT caret)
        {
            caret = new RECT();
            if (hwndFocus != IntPtr.Zero && hwndFocus != fg)
            {
                if (TryCaretMsaaSingle(hwndFocus, out caret)) return true;
            }
            return TryCaretMsaaSingle(fg, out caret);
        }

        static bool TryCaretMsaaSingle(IntPtr hwnd, out RECT caret)
        {
            caret = new RECT();
            if (hwnd == IntPtr.Zero) return false;
            if (!Native.IsWindowResponsive(hwnd, 60)) return false;

            object obj = null;
            try
            {
                Guid iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
                if (Native.AccessibleObjectFromWindow(hwnd, 0xFFFFFFF8 /*OBJID_CARET*/, ref iid, out obj) != 0 || obj == null)
                    return false;
                var acc = obj as IAccessible;
                if (acc == null) return false;

                int role = Convert.ToInt32(acc.get_accRole(0));
                if (role != 7 /*ROLE_SYSTEM_CARET*/) return false;

                try
                {
                    int st = Convert.ToInt32(acc.get_accState(0));
                    if ((st & 0x8000) != 0) return false;
                }
                catch { }

                int x, y, w, h;
                acc.accLocation(out x, out y, out w, out h, 0);
                if (w < 0 || h < 0 || h > 180 || (w == 0 && h == 0)) return false;
                if (x == 0 && y == 0) return false;

                if (h < 8)
                {
                    int fontH = Native.GetFontHeight(hwnd);
                    h = fontH >= 8 ? fontH : Math.Max(16, Native.GetWindowMonitorDpi(hwnd) * 18 / 96);
                }

                int right = x + Math.Max(1, w);
                if (!Native.InVirtualScreen(right, y)) return false;

                caret = new RECT(x, y, right, y + h);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                Native.ReleaseCom(obj);
            }
        }

        static bool InsideWindow(RECT win, bool haveWin, RECT r)
        {
            if (!haveWin) return true;
            int cx = (r.Left + r.Right) / 2;
            int cy = (r.Top + r.Bottom) / 2;
            return cx >= win.Left - 12 && cx <= win.Right + 12 && cy >= win.Top - 12 && cy <= win.Bottom + 12;
        }

        void SaveWindowAnchor(IntPtr hwnd, RECT win, int dpi, RECT caret, CaretSource source)
        {
            int winW = win.Right - win.Left;
            int winH = win.Bottom - win.Top;
            if (winW < 80 || winH < 80) return;

            int now = Environment.TickCount;
            WindowAnchor prev;
            bool hasPrev = _anchors.TryGetValue(hwnd, out prev);
            // Keep a recent direct caret anchor intact instead of letting an approximate
            // IME candidate window overwrite it while typing.
            if (source == CaretSource.ImeCandidate && hasPrev &&
                prev.Source != CaretSource.ImeCandidate && prev.Source != CaretSource.Pointer &&
                unchecked(now - prev.UpdatedTick) < 15000)
            {
                return;
            }

            int dxLeft = caret.Left - win.Left;
            int midY = (win.Top + win.Bottom) / 2;
            bool fromBottom = caret.Bottom > midY;
            int dyEdge = fromBottom ? (win.Bottom - caret.Bottom) : (caret.Top - win.Top);

            int minDxLeft = dxLeft;
            if (hasPrev && prev.Dpi == dpi &&
                prev.FromBottom == fromBottom && Math.Abs(prev.DyEdge - dyEdge) < 90)
            {
                minDxLeft = Math.Min(prev.MinDxLeft, dxLeft);
            }

            var anchor = new WindowAnchor
            {
                DxLeft = dxLeft,
                MinDxLeft = minDxLeft,
                DyEdge = dyEdge,
                FromBottom = fromBottom,
                Height = Math.Max(14, Math.Min(64, caret.Bottom - caret.Top)),
                Dpi = dpi,
                Source = source,
                UpdatedTick = now
            };
            _anchors[hwnd] = anchor;

            if (_anchors.Count > 24)
            {
                var dead = new List<IntPtr>();
                IntPtr oldest = IntPtr.Zero;
                int oldestAge = -1;
                foreach (var kv in _anchors)
                {
                    if (!Native.IsWindow(kv.Key)) dead.Add(kv.Key);
                    else
                    {
                        int age = unchecked(now - kv.Value.UpdatedTick);
                        if (age > oldestAge) { oldestAge = age; oldest = kv.Key; }
                    }
                }
                for (int i = 0; i < dead.Count; i++) _anchors.Remove(dead[i]);
                if (_anchors.Count > 24 && oldest != IntPtr.Zero) _anchors.Remove(oldest);
            }
        }

        void ResetAnchorToLineStart(IntPtr hwnd)
        {
            WindowAnchor a;
            if (hwnd == IntPtr.Zero || !_anchors.TryGetValue(hwnd, out a)) return;
            a.DxLeft = a.MinDxLeft;
            _anchors[hwnd] = a;
        }

        void SaveClickHint(IntPtr hwnd, RECT win, int dpi, POINT pt, int now)
        {
            int winW = win.Right - win.Left;
            int winH = win.Bottom - win.Top;
            if (winW < 80 || winH < 80) return;
            if (pt.X < win.Left - 16 || pt.X > win.Right + 16 || pt.Y < win.Top - 16 || pt.Y > win.Bottom + 16)
                return;

            int midY = (win.Top + win.Bottom) / 2;
            bool fromBottom = pt.Y > midY;
            int dyEdge = fromBottom ? (win.Bottom - pt.Y) : (pt.Y - win.Top);
            _clickHints[hwnd] = new ClickHint
            {
                DyEdge = dyEdge,
                FromBottom = fromBottom,
                Dpi = dpi > 0 ? dpi : 96,
                UpdatedTick = now
            };

            if (_clickHints.Count > 24)
            {
                var dead = new List<IntPtr>();
                IntPtr oldest = IntPtr.Zero;
                int oldestAge = -1;
                foreach (var kv in _clickHints)
                {
                    if (!Native.IsWindow(kv.Key)) dead.Add(kv.Key);
                    else
                    {
                        int age = unchecked(now - kv.Value.UpdatedTick);
                        if (age > oldestAge) { oldestAge = age; oldest = kv.Key; }
                    }
                }
                for (int i = 0; i < dead.Count; i++) _clickHints.Remove(dead[i]);
                if (_clickHints.Count > 24 && oldest != IntPtr.Zero) _clickHints.Remove(oldest);
            }
        }

        bool TryGetCandidateHintY(IntPtr hwnd, RECT win, int dpi, out int hintY)
        {
            hintY = 0;
            bool haveClick = false;
            int clickY = 0, clickTick = 0;
            ClickHint ch;
            if (_clickHints.TryGetValue(hwnd, out ch) && ch.Dpi > 0)
            {
                double scale = (double)dpi / ch.Dpi;
                int dy = (int)Math.Round(ch.DyEdge * scale);
                int y = ch.FromBottom ? (win.Bottom - dy) : (win.Top + dy);
                if (y >= win.Top - 16 && y <= win.Bottom + 16)
                {
                    haveClick = true;
                    clickY = y;
                    clickTick = ch.UpdatedTick;
                }
            }

            bool haveAnchor = false;
            int anchorY = 0, anchorTick = 0;
            bool anchorDirect = false;
            WindowAnchor a;
            RECT anchorCaret;
            CaretSource anchorSrc;
            if (_anchors.TryGetValue(hwnd, out a) && TryGetWindowAnchor(hwnd, win, dpi, out anchorCaret, out anchorSrc))
            {
                haveAnchor = true;
                anchorY = anchorCaret.Bottom;
                anchorTick = a.UpdatedTick;
                anchorDirect = anchorSrc != CaretSource.ImeCandidate && anchorSrc != CaretSource.Pointer;
            }

            if (haveClick && haveAnchor)
            {
                int diff = unchecked(clickTick - anchorTick);
                if (anchorDirect && diff <= 200) { hintY = anchorY; return true; }
                hintY = diff >= 0 ? clickY : anchorY;
                return true;
            }
            if (haveClick) { hintY = clickY; return true; }
            if (haveAnchor) { hintY = anchorY; return true; }
            return false;
        }

        bool TryGetWindowAnchor(IntPtr hwnd, RECT win, int dpi, out RECT caret, out CaretSource source)
        {
            caret = new RECT();
            source = CaretSource.None;
            WindowAnchor a;
            if (!_anchors.TryGetValue(hwnd, out a)) return false;

            int winW = win.Right - win.Left;
            int winH = win.Bottom - win.Top;
            if (winW < 80 || winH < 80) return false;

            // Always rescale from the original observation, not the last reconstruction.
            double scale = (double)dpi / a.Dpi;
            int x = win.Left + (int)Math.Round(a.DxLeft * scale);
            int dy = (int)Math.Round(a.DyEdge * scale);
            int height = (int)Math.Round(a.Height * scale);
            int top = a.FromBottom ? win.Bottom - dy - height : win.Top + dy;
            int bottom = top + height;

            if (x < win.Left - 8 || x > win.Right + 8 || top < win.Top - 8 || bottom > win.Bottom + 16)
                return false;
            if (!Native.InVirtualScreen(x, top)) return false;

            caret = new RECT(x, top, x + 1, bottom);
            source = a.Source;
            return true;
        }

        void LogDiag(WakeReason reasons, IntPtr fg, GUITHREADINFO gti, bool haveGti, bool stateChanged, bool capsChanged,
            bool focusChanged, bool clickShow, bool clickReleasedIBeam, bool roDoc, bool nonEdit,
            bool valid, CaretSource source, RECT caret)
        {
            try
            {
                string line = string.Format(
                    "{0:HH:mm:ss.fff} fg=0x{1:X} cls={2} trig=[st={3} cap={4} foc={5} clk={6} ib={7}] gti=(ok={8} ch=0x{9:X} rc={10},{11},{12},{13}) uia=(ro={14} ne={15}) -> valid={16} src={17} caret={18},{19},{20},{21} wake={22} rawRegistered={23} label={24}\r\n",
                    DateTime.Now, fg.ToInt64(), Native.GetWindowClassName(fg),
                    stateChanged ? 1 : 0, capsChanged ? 1 : 0, focusChanged ? 1 : 0, clickShow ? 1 : 0, clickReleasedIBeam ? 1 : 0,
                    haveGti ? 1 : 0, gti.hwndCaret.ToInt64(), gti.rcCaret.Left, gti.rcCaret.Top, gti.rcCaret.Right, gti.rcCaret.Bottom,
                    roDoc ? 1 : 0, nonEdit ? 1 : 0, valid ? 1 : 0, source, caret.Left, caret.Top, caret.Right, caret.Bottom,
                    reasons, _rawKeyboard, _capsOn ? "大" : _state);
                System.IO.File.AppendAllText(_diagPath, line);
            }
            catch { }
        }

        void PostShow(string label, RECT caret, int fallbackDpi, bool immediate = false, long confirmedAt = 0)
        {
            if (_stopping) return;
            _overlayActive = true;
            int seq = Interlocked.Increment(ref _overlaySeq);
            long started = confirmedAt == 0 ? 0 : Interlocked.Read(ref _diagShiftStart);
            try
            {
                _marshal.BeginInvoke((MethodInvoker)delegate
                {
                    if (_stopping || seq != Volatile.Read(ref _overlaySeq)) return;
                    bool visible = _overlay.Visible && !_hiding;
                    ShowUi(label, caret, fallbackDpi, immediate, visible);
                    if (started != 0)
                    {
                        double ms = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        double total = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * ms;
                        try
                        {
                            System.IO.File.AppendAllText(_diagPath, string.Format(CultureInfo.InvariantCulture,
                                "{0:HH:mm:ss.fff} shift label={1} visible={2} confirmMs={3:F1} showMs={4:F1}\r\n",
                                DateTime.Now, label, visible, (confirmedAt - started) * ms, total));
                        }
                        catch (System.IO.IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                });
            }
            catch { }
        }

        void PostHide()
        {
            if (_stopping) return;
            _overlayActive = false;
            int seq = Interlocked.Increment(ref _overlaySeq);
            try
            {
                _marshal.BeginInvoke((MethodInvoker)delegate
                {
                    if (_stopping || seq != Volatile.Read(ref _overlaySeq)) return;
                    HideUi();
                });
            }
            catch { }
        }

        void ShowUi(string label, RECT caret, int fallbackDpi, bool immediate, bool visible)
        {
            if (immediate)
            {
                _fade.Stop();
                _hiding = false;
                _overlay.RenderAndPlace(label, caret, fallbackDpi, 240);
            }
            else
            {
                byte alpha = !visible ? (byte)0 : (_fade.Enabled && _fadeTo == 240 ? _overlay.Alpha : (byte)240);
                _overlay.RenderAndPlace(label, caret, fallbackDpi, alpha);
                if (!visible)
                {
                    _hiding = false;
                    StartFade(0, 240, 80);
                }
            }
            _hideTimer.Stop();
            _hideTimer.Start();

            string trayText = "输入法：" + label;
            if (!string.Equals(_lastTrayText, trayText, StringComparison.Ordinal))
            {
                _lastTrayText = trayText;
                _tray.Text = trayText;
            }
        }

        void HideUi()
        {
            _hideTimer.Stop();
            _overlayActive = false;
            if (!_overlay.Visible || _hiding) return;
            _hiding = true;
            StartFade(240, 0, 150);
        }

        void StartFade(int from, int to, int ms)
        {
            _fadeFrom = from;
            _fadeTo = to;
            _fadeMs = Math.Max(1, ms);
            _fadeStartTick = Environment.TickCount;
            _fade.Start();
        }

        void FadeTick(object sender, EventArgs e)
        {
            double t = unchecked(Environment.TickCount - _fadeStartTick) / (double)_fadeMs;
            if (t >= 1.0)
            {
                _fade.Stop();
                _overlay.SetAlpha((byte)_fadeTo);
                if (_fadeTo == 0)
                {
                    _overlay.HideWindow();
                    _hiding = false;
                }
                return;
            }
            if (t < 0) t = 0;
            int a = _fadeFrom + (int)((_fadeTo - _fadeFrom) * t);
            _overlay.SetAlpha((byte)Math.Max(0, Math.Min(255, a)));
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var b = new SolidBrush(Color.FromArgb(34, 34, 36)))
                using (var path = Overlay.RoundedRect(1f, 1f, 30f, 30f, 8f))
                    g.FillPath(b, path);
                using (var f = new Font("Segoe UI", 21f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var tb = new SolidBrush(Color.White))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("T", f, tb, new RectangleF(0, 1, 32, 31), sf);
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var tmp = Icon.FromHandle(hIcon))
                        return (Icon)tmp.Clone();
                }
                finally
                {
                    Native.DestroyIcon(hIcon);
                }
            }
        }

        bool IsAutoStartOn()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(RunValue) != null;
        }

        void EnsureAutoStart()
        {
            if (IsAutoStartOn()) return;
            SetAutoStart(true);
        }

        static void SetAutoStart(bool on)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) key.SetValue(RunValue, "\"" + Application.ExecutablePath + "\"");
                else key.DeleteValue(RunValue, false);
            }
        }

        void ToggleAutoStart(object sender, EventArgs e)
        {
            bool on = !IsAutoStartOn();
            SetAutoStart(on);
            _autoStartItem.Checked = on;
        }

        void ExitApp()
        {
            _stopping = true;
            _fade.Stop();
            _hideTimer.Stop();

            if (_hookForeground != IntPtr.Zero) { Native.UnhookWinEvent(_hookForeground); _hookForeground = IntPtr.Zero; }
            if (_hookCapture != IntPtr.Zero) { Native.UnhookWinEvent(_hookCapture); _hookCapture = IntPtr.Zero; }
            if (_hookFocus != IntPtr.Zero) { Native.UnhookWinEvent(_hookFocus); _hookFocus = IntPtr.Zero; }
            if (_hookShow != IntPtr.Zero) { Native.UnhookWinEvent(_hookShow); _hookShow = IntPtr.Zero; }

            if (_kbdThreadId != 0) Native.PostThreadMessage(_kbdThreadId, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
            if (_kbdThread != null) _kbdThread.Join(500);

            _wakeEvent.Set();
            if (_workerThread != null) _workerThread.Join(500);

            _overlay.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _marshal.Dispose();
            _wakeEvent.Dispose();
            _kbdReady.Dispose();
            ExitThread();
        }
    }

    static class ImeState
    {
        const int WM_IME_CONTROL = 0x0283;
        const int IMC_GETCONVERSIONMODE = 0x0001;
        const int IMC_GETOPENSTATUS = 0x0005;
        const int LANG_CHINESE = 0x04;
        const long ChineseAllowedMask = 0x0489L;

        public static bool HasImeContext(IntPtr fg, IntPtr hwndFocus)
        {
            if (hwndFocus != IntPtr.Zero && Native.ImmGetDefaultIMEWnd(hwndFocus) != IntPtr.Zero) return true;
            return fg != IntPtr.Zero && Native.ImmGetDefaultIMEWnd(fg) != IntPtr.Zero;
        }

        public static string Query(IntPtr fg, IntPtr hwndFocus, uint tid)
        {
            try
            {
                IntPtr layout = Native.GetKeyboardLayout(tid);
                if (layout == IntPtr.Zero) return null;
                if ((layout.ToInt64() & 0x3FF) != LANG_CHINESE) return "英";

                IntPtr ime = hwndFocus != IntPtr.Zero ? Native.ImmGetDefaultIMEWnd(hwndFocus) : IntPtr.Zero;
                string res = QueryImeWindow(ime);
                if (res != null) return res;

                if (fg != hwndFocus)
                {
                    IntPtr imeFg = Native.ImmGetDefaultIMEWnd(fg);
                    if (imeFg != IntPtr.Zero && imeFg != ime)
                        return QueryImeWindow(imeFg);
                }

                // A missing IMM window during a Chinese TSF transition is not an English reading.
                return null;
            }
            catch
            {
                return null;
            }
        }

        static string QueryImeWindow(IntPtr ime)
        {
            if (ime == IntPtr.Zero) return null;
            long open;
            if (!SendControl(ime, IMC_GETOPENSTATUS, out open)) return null;
            if (open == 0) return "英";

            long conv;
            if (!SendControl(ime, IMC_GETCONVERSIONMODE, out conv)) return null;
            if ((conv & ~ChineseAllowedMask) != 0) return null;
            return (conv & 0x1) != 0 ? "中" : "英";
        }

        static bool SendControl(IntPtr ime, int command, out long value)
        {
            IntPtr result;
            IntPtr ok = Native.SendMessageTimeout(ime, WM_IME_CONTROL, new IntPtr(command), IntPtr.Zero, 0x0002 /*SMTO_ABORTIFHUNG*/, 40, out result);
            if (ok == IntPtr.Zero) { value = 0; return false; }
            value = result.ToInt64();
            return true;
        }
    }

    /// <summary>
    /// Event-fed tracker for live IME candidate windows (zero periodic EnumWindows).
    /// </summary>
    sealed class CandidateTracker
    {
        struct KnownCandidate
        {
            public IntPtr Hwnd;
            public bool IsWeType;
        }

        readonly List<KnownCandidate> _known = new List<KnownCandidate>(8);

        public bool HasKnown { get { return _known.Count > 0; } }

        public void Remember(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            for (int i = 0; i < _known.Count; i++)
            {
                if (_known[i].Hwnd == hwnd) return;
            }
            string cls = Native.GetWindowClassName(hwnd);
            bool isWeType = cls.StartsWith("WeType.", StringComparison.OrdinalIgnoreCase);
            _known.Add(new KnownCandidate { Hwnd = hwnd, IsWeType = isWeType });
            if (_known.Count > 16) _known.RemoveAt(0);
        }

        public bool TryGetLiveCaret(RECT fgRect, bool haveFgRect, int dpi, bool hasHintY, int hintY, out RECT caret)
        {
            caret = new RECT();
            for (int i = _known.Count - 1; i >= 0; i--)
            {
                KnownCandidate item = _known[i];
                if (!Native.IsWindow(item.Hwnd)) { _known.RemoveAt(i); continue; }
                RECT r;
                if (TryValidateCandidateWindow(item.Hwnd, fgRect, haveFgRect, dpi, out r))
                {
                    var center = new POINT(
                        r.Left + Math.Max(0, r.Right - r.Left - 1) / 2,
                        r.Top + Math.Max(0, r.Bottom - r.Top - 1) / 2);
                    IntPtr mon = Native.MonitorFromPoint(center, 2 /*MONITOR_DEFAULTTONEAREST*/);
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                    bool haveWork = mon != IntPtr.Zero && Native.GetMonitorInfo(mon, ref mi);
                    int candidateDpi = mon != IntPtr.Zero ? Native.GetMonitorDpi(mon, dpi) : dpi;
                    caret = CaretFromCandidateRect(r, item.IsWeType, fgRect, haveFgRect, mi.rcWork, haveWork, candidateDpi, hasHintY, hintY);
                    return true;
                }
            }
            return false;
        }

        static bool TryValidateCandidateWindow(IntPtr hwnd, RECT fgRect, bool haveFgRect, int dpi, out RECT rect)
        {
            rect = new RECT();
            if (!Native.IsWindowVisible(hwnd)) return false;
            if (Native.IsWindowCloaked(hwnd)) return false;
            if (!Native.GetWindowRect(hwnd, out rect)) return false;

            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            int maxW = Math.Max(1400, dpi * 1200 / 96);
            int maxH = Math.Max(360, dpi * 360 / 96);
            if (w < 40 || w > maxW || h < 18 || h > maxH) return false;
            if (!Native.InVirtualScreen(rect.Left, rect.Top)) return false;

            if (haveFgRect)
            {
                int padX = Math.Max(120, dpi * 120 / 96);
                int padBottom = Math.Max(180, dpi * 180 / 96);
                if (rect.Right < fgRect.Left - padX || rect.Left > fgRect.Right + padX ||
                    rect.Bottom < fgRect.Top - padX || rect.Top > fgRect.Bottom + padBottom)
                    return false;
            }
            return true;
        }

        internal static RECT CaretFromCandidateRect(
            RECT cand, bool isWeType,
            RECT fgRect, bool haveFgRect,
            RECT work, bool haveWork,
            int dpi,
            bool hasHintY, int hintY)
        {
            double scale = dpi / 96.0;
            int lineH = Math.Max(16, (int)Math.Round(20.0 * scale));
            int gap = Math.Max(2, (int)Math.Round(4.0 * scale));
            int x = cand.Left;

            int top = cand.Top - lineH - gap;
            int bottom = cand.Top - gap;

            bool flippedAbove = false;
            int belowTop = cand.Bottom + gap;
            int belowBottom = belowTop + lineH;
            int bottomTol = (int)Math.Round(16.0 * scale);

            bool topClipped = (haveFgRect && top < fgRect.Top) || (haveWork && top < work.Top);
            if (topClipped)
            {
                flippedAbove = true;
            }
            else if (haveWork)
            {
                int candW = cand.Right - cand.Left;
                int candH = cand.Bottom - cand.Top;

                if (isWeType)
                {
                    // Horizontal WeType Direct2D candidate bars reserve ~98.33 * fontScale DIPs
                    // above work.Bottom and flip above the caret by subtracting 44 DIPs from
                    // y_anchor (= caret.Bottom + 10 DIPs). Vertical bars use candH and 20 DIPs.
                    bool horizontal = candW > candH && candH <= (int)Math.Round(120.0 * scale);
                    int flipJump = (int)Math.Round((horizontal ? 44.0 : 20.0) * scale);
                    int anchorPad = (int)Math.Round(10.0 * scale);
                    int caretBelowOffset = flipJump - anchorPad;

                    int minReserve, maxReserve;
                    if (horizontal)
                    {
                        double heightDip = candH / scale;
                        double minFs = heightDip <= 55.0 ? Math.Max(0.8, Math.Min(1.5, heightDip / 34.33)) : 1.0;
                        double maxFs = heightDip <= 55.0 ? Math.Max(1.0, Math.Min(1.6, heightDip / 34.33)) : 1.5;
                        minReserve = Math.Max(candH, (int)Math.Ceiling(98.33 * minFs * scale));
                        maxReserve = Math.Max(minReserve, (int)Math.Ceiling(98.33 * maxFs * scale));
                    }
                    else
                    {
                        minReserve = candH;
                        maxReserve = candH;
                    }

                    int estCaretBottom = cand.Bottom + caretBelowOffset;
                    bool caretFitsBelow = estCaretBottom <= work.Bottom + bottomTol &&
                                          (!haveFgRect || estCaretBottom <= fgRect.Bottom + bottomTol);
                    if (caretFitsBelow)
                    {
                        bool mustBeFlipped = cand.Top > work.Bottom - minReserve + 2;
                        bool couldBeFlipped = cand.Bottom + flipJump > work.Bottom - maxReserve - (int)Math.Round(8.0 * scale);
                        if (mustBeFlipped || (couldBeFlipped && hasHintY && hintY >= cand.Bottom - gap))
                        {
                            flippedAbove = true;
                            belowBottom = Math.Min(work.Bottom - 2, estCaretBottom);
                            if (haveFgRect && belowBottom > fgRect.Bottom) belowBottom = fgRect.Bottom;
                            belowTop = belowBottom - lineH;
                        }
                    }
                }
                else
                {
                    int maxBottomDist = candH + lineH + (int)Math.Round(48.0 * scale);
                    bool couldBeFlipped = (work.Bottom - cand.Bottom) <= maxBottomDist &&
                                          belowBottom <= work.Bottom + bottomTol &&
                                          (!haveFgRect || belowBottom <= fgRect.Bottom + bottomTol);
                    if (couldBeFlipped && hasHintY && hintY >= cand.Bottom - gap)
                    {
                        flippedAbove = true;
                    }
                }
            }

            if (flippedAbove && (!haveFgRect || belowBottom <= fgRect.Bottom + (int)Math.Round(20.0 * scale)))
            {
                top = belowTop;
                bottom = belowBottom;
            }

            if (haveFgRect)
            {
                if (x < fgRect.Left) x = fgRect.Left + 8;
                if (x > fgRect.Right - 4) x = fgRect.Right - 4;
            }

            return new RECT(x, top, x + 1, bottom);
        }
    }

    /// <summary>
    /// Native UI Automation 3.0 COM caret detector running strictly on the MTA worker thread,
    /// with deterministic COM object release and tight timeouts (120ms).
    /// </summary>
    sealed class UiaCaret : IDisposable
    {
        const int UIA_ValuePatternId = 10002;
        const int UIA_TextPatternId = 10014;
        const int UIA_TextPattern2Id = 10024;
        const int UIA_IsReadOnlyAttributeId = 40015;

        const int CT_Button = 50000;
        const int CT_CheckBox = 50002;
        const int CT_ComboBox = 50003;
        const int CT_Edit = 50004;
        const int CT_Hyperlink = 50005;
        const int CT_Image = 50006;
        const int CT_ListItem = 50007;
        const int CT_List = 50008;
        const int CT_Menu = 50009;
        const int CT_MenuBar = 50010;
        const int CT_MenuItem = 50011;
        const int CT_RadioButton = 50013;
        const int CT_ScrollBar = 50014;
        const int CT_Slider = 50015;
        const int CT_StatusBar = 50017;
        const int CT_Tab = 50018;
        const int CT_TabItem = 50019;
        const int CT_ToolBar = 50021;
        const int CT_Tree = 50023;
        const int CT_TreeItem = 50024;
        const int CT_Document = 50030;
        const int CT_Window = 50032;
        const int CT_Header = 50034;

        IUIAutomation _uia;
        IUIAutomationTreeWalker _walker;

        public UiaCaret()
        {
            try
            {
                object obj;
                try { obj = new CUIAutomation8(); }
                catch { obj = new CUIAutomation(); }

                _uia = obj as IUIAutomation;
                var uia2 = obj as IUIAutomation2;
                if (uia2 != null)
                {
                    uia2.put_ConnectionTimeout(120);
                    uia2.put_TransactionTimeout(120);
                }
                if (_uia != null)
                {
                    _uia.get_ControlViewWalker(out _walker);
                }
            }
            catch
            {
                _uia = null;
                _walker = null;
            }
        }

        public bool TryProbe(IntPtr fg, IntPtr hwndFocus, out RECT caret, out CaretSource source, out bool readonlyDoc, out bool nonEditableControl)
        {
            caret = new RECT();
            source = CaretSource.None;
            readonlyDoc = false;
            nonEditableControl = false;
            if (_uia == null) return false;
            if (!Native.IsWindowResponsive(fg, 60)) return false;

            IUIAutomationElement focused = null;
            try
            {
                if (_uia.GetFocusedElement(out focused) != 0 || focused == null) return false;

                int ct = GetControlType(focused);
                if (ct == CT_Document && ElementIsReadOnly(focused, false))
                {
                    readonlyDoc = true;
                    return false;
                }

                IUIAutomationElement cur = focused;
                for (int depth = 0; cur != null && depth < 4; depth++)
                {
                    int curCt = depth == 0 ? ct : GetControlType(cur);
                    if (depth > 0 && curCt == CT_Window)
                    {
                        Native.ReleaseCom(cur);
                        cur = null;
                        break;
                    }

                    if (TryCaretFromTextElement(cur, out caret))
                    {
                        if (depth > 0) Native.ReleaseCom(cur);
                        source = CaretSource.UiaSelection;
                        return true;
                    }

                    IUIAutomationElement parent = null;
                    if (_walker != null)
                    {
                        int hr = _walker.GetParentElement(cur, out parent);
                        if (hr != 0) parent = null;
                    }
                    if (depth > 0) Native.ReleaseCom(cur);
                    cur = parent;
                }
                if (cur != null && !ReferenceEquals(cur, focused)) Native.ReleaseCom(cur);

                if (TryEmptyEditableElement(focused, ct, hwndFocus, out caret))
                {
                    source = CaretSource.UiaEmptyEdit;
                    return true;
                }

                nonEditableControl = IsClearlyNonEditableControl(ct);
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                Native.ReleaseCom(focused);
            }
        }

        public bool TryTrackFocused(out RECT caret)
        {
            caret = new RECT();
            if (_uia == null) return false;
            IUIAutomationElement focused = null;
            try
            {
                if (_uia.GetFocusedElement(out focused) != 0 || focused == null) return false;
                return TryCaretFromTextElement(focused, out caret);
            }
            catch
            {
                return false;
            }
            finally
            {
                Native.ReleaseCom(focused);
            }
        }

        static bool TryCaretFromTextElement(IUIAutomationElement el, out RECT caret)
        {
            caret = new RECT();
            IUIAutomationTextRange range = null;
            object pat2Obj = null;
            object pat1Obj = null;
            IUIAutomationTextRangeArray sel = null;

            try
            {
                if (el.GetCurrentPattern(UIA_TextPattern2Id, out pat2Obj) == 0 && pat2Obj != null)
                {
                    var tp2 = pat2Obj as IUIAutomationTextPattern2;
                    if (tp2 != null)
                    {
                        int isActive;
                        IUIAutomationTextRange cr;
                        if (tp2.GetCaretRange(out isActive, out cr) == 0 && cr != null)
                            range = cr;
                    }
                }

                if (range == null && el.GetCurrentPattern(UIA_TextPatternId, out pat1Obj) == 0 && pat1Obj != null)
                {
                    var tp1 = pat1Obj as IUIAutomationTextPattern;
                    if (tp1 != null && tp1.GetSelection(out sel) == 0 && sel != null)
                    {
                        int len;
                        if (sel.get_Length(out len) == 0 && len > 0)
                        {
                            IUIAutomationTextRange last;
                            if (sel.GetElement(len - 1, out last) == 0 && last != null)
                                range = last;
                        }
                    }
                }

                if (range == null) return false;
                return TryRectFromRange(range, out caret);
            }
            catch
            {
                return false;
            }
            finally
            {
                Native.ReleaseCom(range);
                Native.ReleaseCom(sel);
                Native.ReleaseCom(pat1Obj);
                Native.ReleaseCom(pat2Obj);
            }
        }

        static bool TryRectFromRange(IUIAutomationTextRange range, out RECT caret)
        {
            caret = new RECT();

            int endCmp = 1;
            bool isDegenerate = (range.CompareEndpoints(0 /*Start*/, range, 1 /*End*/, out endCmp) == 0 && endCmp == 0);

            int l, t, w, h;
            if (ExtractRect(range, true, out l, out t, out w, out h))
            {
                if (!(isDegenerate && w > Math.Max(h * 3, 60)))
                {
                    int x = (isDegenerate && w > 4) ? l : (l + w);
                    caret = new RECT(x, t, x + 1, t + h);
                    return true;
                }
            }

            IUIAutomationTextRange forward = null;
            try
            {
                if (range.Clone(out forward) == 0 && forward != null)
                {
                    if (forward.ExpandToEnclosingUnit(0 /*TextUnit_Character*/) == 0 &&
                        ExtractRect(forward, false, out l, out t, out w, out h) &&
                        w <= Math.Max(h * 4, 140))
                    {
                        int diff;
                        if (forward.CompareEndpoints(0 /*Start*/, range, 0 /*Start*/, out diff) == 0)
                        {
                            int x = (diff == 0) ? l : (l + w);
                            caret = new RECT(x, t, x + 1, t + h);
                            return true;
                        }
                    }
                }
            }
            finally
            {
                Native.ReleaseCom(forward);
            }

            IUIAutomationTextRange backward = null;
            try
            {
                if (range.Clone(out backward) == 0 && backward != null)
                {
                    int moved;
                    if (backward.MoveEndpointByUnit(0 /*Start*/, 0 /*TextUnit_Character*/, -1, out moved) == 0 &&
                        moved < 0 &&
                        ExtractRect(backward, true, out l, out t, out w, out h) &&
                        w <= Math.Max(h * 4, 140))
                    {
                        int x = l + w;
                        caret = new RECT(x, t, x + 1, t + h);
                        return true;
                    }
                }
            }
            finally
            {
                Native.ReleaseCom(backward);
            }

            return false;
        }

        static bool TryEmptyEditableElement(IUIAutomationElement focused, int ct, IntPtr hwndFocus, out RECT caret)
        {
            caret = new RECT();
            bool eligible = (ct == CT_Edit || ct == CT_Document);

            object tpObj = null;
            IUIAutomationTextRange doc = null;
            try
            {
                bool hasTextPattern = (focused.GetCurrentPattern(UIA_TextPatternId, out tpObj) == 0 && tpObj != null);
                if (!eligible && ct == CT_ComboBox && hasTextPattern) eligible = true;
                if (!eligible) return false;

                if (ElementIsReadOnly(focused, true)) return false;

                if (hasTextPattern)
                {
                    var tp = tpObj as IUIAutomationTextPattern;
                    if (tp != null && tp.get_DocumentRange(out doc) == 0 && doc != null)
                    {
                        string text;
                        if (doc.GetText(2, out text) == 0 && !string.IsNullOrEmpty(text))
                        {
                            if (text.Trim('\r', '\n', '\0').Length > 0) return false;
                        }
                    }
                }

                RECT br;
                if (focused.get_CurrentBoundingRectangle(out br) != 0) return false;
                int bw = br.Right - br.Left;
                int bh = br.Bottom - br.Top;
                if (bw <= 4 || bh <= 4) return false;

                int dpi = Native.GetPointMonitorDpi(br.Left, br.Top);
                int padX = Math.Max(4, dpi * 6 / 96);
                int padY = Math.Max(4, dpi * 6 / 96);
                int lineH = Native.GetFontHeight(hwndFocus);
                if (lineH < 10 || lineH > 64) lineH = Math.Max(16, dpi * 20 / 96);
                if (lineH > bh) lineH = bh;

                int x = br.Left + padX;
                int y = br.Top + Math.Min(padY, Math.Max(0, (bh - lineH) / 2));
                caret = new RECT(x, y, x + 1, y + lineH);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                Native.ReleaseCom(doc);
                Native.ReleaseCom(tpObj);
            }
        }

        static bool ExtractRect(IUIAutomationTextRange range, bool preferLast, out int l, out int t, out int w, out int h)
        {
            l = t = w = h = 0;
            double[] rects;
            if (range.GetBoundingRectangles(out rects) != 0 || rects == null || rects.Length < 4)
                return false;

            int count = rects.Length / 4;
            int idx = preferLast ? (count - 1) * 4 : 0;
            double dl = rects[idx], dt = rects[idx + 1], dw = rects[idx + 2], dh = rects[idx + 3];
            if (double.IsNaN(dl) || double.IsInfinity(dl) || double.IsNaN(dt) || double.IsInfinity(dt) ||
                double.IsNaN(dw) || double.IsInfinity(dw) || double.IsNaN(dh) || double.IsInfinity(dh))
                return false;

            l = (int)Math.Round(dl);
            t = (int)Math.Round(dt);
            w = (int)Math.Round(dw);
            h = (int)Math.Round(dh);
            if (w < 0 || h < 4 || h > 180 || (w == 0 && h == 0)) return false;
            return true;
        }

        static int GetControlType(IUIAutomationElement el)
        {
            int ct;
            try { return el.get_CurrentControlType(out ct) == 0 ? ct : 0; }
            catch { return 0; }
        }

        static bool ElementIsReadOnly(IUIAutomationElement el, bool defaultReadOnly)
        {
            object vpObj = null;
            object tpObj = null;
            IUIAutomationTextRange doc = null;
            try
            {
                if (el.GetCurrentPattern(UIA_ValuePatternId, out vpObj) == 0 && vpObj != null)
                {
                    var vp = vpObj as IUIAutomationValuePattern;
                    int ro;
                    if (vp != null && vp.get_CurrentIsReadOnly(out ro) == 0)
                        return ro != 0;
                }
                if (el.GetCurrentPattern(UIA_TextPatternId, out tpObj) == 0 && tpObj != null)
                {
                    var tp = tpObj as IUIAutomationTextPattern;
                    if (tp != null && tp.get_DocumentRange(out doc) == 0 && doc != null)
                    {
                        object attr;
                        if (doc.GetAttributeValue(UIA_IsReadOnlyAttributeId, out attr) == 0 && attr is bool)
                            return (bool)attr;
                    }
                }
                return defaultReadOnly;
            }
            catch
            {
                return defaultReadOnly;
            }
            finally
            {
                Native.ReleaseCom(doc);
                Native.ReleaseCom(tpObj);
                Native.ReleaseCom(vpObj);
            }
        }

        static bool IsClearlyNonEditableControl(int ct)
        {
            switch (ct)
            {
                case CT_Button:
                case CT_CheckBox:
                case CT_Hyperlink:
                case CT_Image:
                case CT_ListItem:
                case CT_List:
                case CT_Menu:
                case CT_MenuBar:
                case CT_MenuItem:
                case CT_RadioButton:
                case CT_ScrollBar:
                case CT_Slider:
                case CT_StatusBar:
                case CT_Tab:
                case CT_TabItem:
                case CT_ToolBar:
                case CT_Tree:
                case CT_TreeItem:
                case CT_Header:
                    return true;
                default:
                    return false;
            }
        }

        public void Dispose()
        {
            Native.ReleaseCom(_walker);
            Native.ReleaseCom(_uia);
            _walker = null;
            _uia = null;
        }

        [ComImport, Guid("E22AD333-B25F-460C-83D0-0581107395C9")]
        class CUIAutomation8 { }

        [ComImport, Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
        class CUIAutomation { }

        [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomation
        {
            void _00(); void _01(); void _02(); void _03(); void _04();
            [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);
            void _06(); void _07(); void _08(); void _09(); void _10();
            [PreserveSig] int get_ControlViewWalker(out IUIAutomationTreeWalker walker);
        }

        [ComImport, Guid("34723AFF-0C9D-49D0-9896-7AB52DF8CD8A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomation2
        {
            void _00(); void _01(); void _02(); void _03(); void _04();
            void _05(); void _06(); void _07(); void _08(); void _09();
            void _10(); void _11(); void _12(); void _13(); void _14();
            void _15(); void _16(); void _17(); void _18(); void _19();
            void _20(); void _21(); void _22(); void _23(); void _24();
            void _25(); void _26(); void _27(); void _28(); void _29();
            void _30(); void _31(); void _32(); void _33(); void _34();
            void _35(); void _36(); void _37(); void _38(); void _39();
            void _40(); void _41(); void _42(); void _43(); void _44();
            void _45(); void _46(); void _47(); void _48(); void _49();
            void _50(); void _51(); void _52(); void _53(); void _54();
            [PreserveSig] int get_AutoSetFocus(out int autoSetFocus);
            [PreserveSig] int put_AutoSetFocus(int autoSetFocus);
            [PreserveSig] int get_ConnectionTimeout(out uint timeout);
            [PreserveSig] int put_ConnectionTimeout(uint timeout);
            [PreserveSig] int get_TransactionTimeout(out uint timeout);
            [PreserveSig] int put_TransactionTimeout(uint timeout);
        }

        [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTreeWalker
        {
            [PreserveSig] int GetParentElement(IUIAutomationElement element, out IUIAutomationElement parent);
        }

        [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationElement
        {
            void _00(); void _01(); void _02(); void _03(); void _04();
            void _05(); void _06(); void _07(); void _08(); void _09();
            void _10(); void _11(); void _12();
            [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object patternObject);
            void _14(); void _15(); void _16(); void _17();
            [PreserveSig] int get_CurrentControlType(out int controlType);
            void _19(); void _20(); void _21(); void _22(); void _23();
            void _24(); void _25(); void _26(); void _27(); void _28();
            void _29(); void _30(); void _31(); void _32(); void _33();
            void _34(); void _35(); void _36(); void _37(); void _38();
            void _39();
            [PreserveSig] int get_CurrentBoundingRectangle(out RECT rect);
        }

        [ComImport, Guid("32EBA289-3583-42C9-9C59-3B6D9A1E9B6A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTextPattern
        {
            void _00(); void _01();
            [PreserveSig] int GetSelection(out IUIAutomationTextRangeArray ranges);
            void _03();
            [PreserveSig] int get_DocumentRange(out IUIAutomationTextRange range);
            void _05();
        }

        [ComImport, Guid("506A921A-FCC9-409F-B23B-37EB74106872"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTextPattern2
        {
            void _00(); void _01();
            [PreserveSig] int GetSelection(out IUIAutomationTextRangeArray ranges);
            void _03();
            [PreserveSig] int get_DocumentRange(out IUIAutomationTextRange range);
            void _05();
            void _06();
            [PreserveSig] int GetCaretRange(out int isActive, out IUIAutomationTextRange range);
        }

        [ComImport, Guid("CE4AE76A-E717-4C98-81EA-47371D028EB6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTextRangeArray
        {
            [PreserveSig] int get_Length(out int length);
            [PreserveSig] int GetElement(int index, out IUIAutomationTextRange element);
        }

        [ComImport, Guid("A543CC6A-F4AE-494B-8239-C814481187A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationTextRange
        {
            [PreserveSig] int Clone(out IUIAutomationTextRange clonedRange);
            void _01();
            [PreserveSig] int CompareEndpoints(int srcEndpoint, IUIAutomationTextRange targetRange, int targetEndpoint, out int compValue);
            [PreserveSig] int ExpandToEnclosingUnit(int textUnit);
            void _04(); void _05();
            [PreserveSig] int GetAttributeValue(int attributeId, [MarshalAs(UnmanagedType.Struct)] out object value);
            [PreserveSig] int GetBoundingRectangles([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_R8)] out double[] boundingRects);
            void _08();
            [PreserveSig] int GetText(int maxLength, [MarshalAs(UnmanagedType.BStr)] out string text);
            void _10();
            [PreserveSig] int MoveEndpointByUnit(int endpoint, int unit, int count, out int moved);
        }

        [ComImport, Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationValuePattern
        {
            void _00();
            [PreserveSig] int get_CurrentValue([MarshalAs(UnmanagedType.BStr)] out string value);
            [PreserveSig] int get_CurrentIsReadOnly(out int isReadOnly);
        }
    }

    // Screen geometry is physical pixels. Only the WPF drawing uses device-independent units.
    struct BadgeLayout : IEquatable<BadgeLayout>
    {
        public readonly string Text;
        public readonly int Dpi, Em, Edge, Margin;
        public int Size { get { return Edge + 2 * Margin; } }

        public BadgeLayout(string text, int dpi, int pixelsPerInch, int textScale, RECT work)
        {
            Text = text;
            Dpi = dpi; // WPF and the caret still use the effective Windows DPI.

            // Aim for a quarter-inch badge. Bound the correction relative to the
            // user's Windows scale; apply accessibility text enlargement afterwards.
            double edgePixels = 22 * dpi / 96.0;
            if (pixelsPerInch > 0)
                edgePixels = Math.Max(edgePixels / 1.25, Math.Min(edgePixels * 1.25, pixelsPerInch / 4.0));
            edgePixels *= textScale / 100.0;

            int available = Math.Min(work.Right - work.Left, work.Bottom - work.Top);
            int maxEdge = (int)((available - 1) * 22.0 / 38);
            Edge = Math.Max(20, Math.Min(maxEdge, (int)Math.Round(edgePixels, MidpointRounding.AwayFromZero)));
            Em = (int)Math.Round(Edge * 13.0 / 22, MidpointRounding.AwayFromZero);
            Margin = (int)Math.Round(Edge * 8.0 / 22);
        }

        public POINT Position(RECT caret, RECT work)
        {
            return new POINT(
                PlaceAxis(caret.Left, caret.Right, work.Left, work.Right, (Edge * 6 + 11) / 22),
                PlaceAxis(caret.Top, caret.Bottom, work.Top, work.Bottom, (Edge * 5 + 11) / 22));
        }

        int PlaceAxis(int start, int end, int low, int high, int gap)
        {
            int pos = end + gap - Margin;
            if (pos + Size > high) pos = start - gap - Edge - Margin;
            return Math.Max(low, Math.Min(pos, high - Size));
        }

        public bool Equals(BadgeLayout other)
        {
            return Dpi == other.Dpi && Em == other.Em && Edge == other.Edge && Text == other.Text;
        }

        public override bool Equals(object obj) { return obj is BadgeLayout && Equals((BadgeLayout)obj); }
        public override int GetHashCode()
        {
            unchecked { return ((Text.GetHashCode() * 397 ^ Dpi) * 397 ^ Em) * 397 ^ Edge; }
        }
    }

    sealed class Overlay : NativeWindow, IDisposable
    {
        const int WS_POPUP = unchecked((int)0x80000000);
        const int WS_EX_LAYERED = 0x00080000;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOPMOST = 0x00000008;
        const int SW_HIDE = 0;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const int ULW_ALPHA = 2;

        const int WM_SETTINGCHANGE = 0x001A, WM_DISPLAYCHANGE = 0x007E, WM_DPICHANGED = 0x02E0;
        const int RefreshLayout = 0x8001; // WM_APP + 1

        static readonly Native.WndProc Proc = Native.DefWindowProc;
        readonly Dictionary<BadgeLayout, IntPtr> _surfaces = new Dictionary<BadgeLayout, IntPtr>();
        IntPtr _memDc, _bitmap;
        BadgeLayout _layout;
        POINT _position;
        RECT _caret;
        int _textScale;
        IntPtr _densityMonitor;
        int _pixelsPerInch;
        bool _refreshQueued;
        byte _alpha = 255;

        public byte Alpha { get { return _alpha; } }
        public bool Visible { get { return Handle != IntPtr.Zero && Native.IsWindowVisible(Handle); } }

        public Overlay()
        {
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf(typeof(WNDCLASSEX)),
                lpfnWndProc = Proc,
                hInstance = Native.GetModuleHandle(null),
                lpszClassName = "ImeCaretIndicatorOverlay"
            };
            Native.RegisterClassEx(ref wc);

            AssignHandle(Native.CreateWindowEx(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                "ImeCaretIndicatorOverlay", "", WS_POPUP, 0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero));
            _memDc = Native.CreateCompatibleDC(IntPtr.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_SETTINGCHANGE:
                    _textScale = 0;
                    goto case WM_DISPLAYCHANGE;
                case WM_DPICHANGED:
                case WM_DISPLAYCHANGE:
                    _densityMonitor = IntPtr.Zero;
                    // A move in UpdateLayeredWindow can synchronously report a new DPI.
                    // Reflow after that call, without restarting the fade or the hold timer.
                    if (!_refreshQueued && Visible)
                        _refreshQueued = Native.PostMessage(Handle, RefreshLayout, IntPtr.Zero, IntPtr.Zero);
                    break;
                case RefreshLayout:
                    _refreshQueued = false;
                    if (Visible && _bitmap != IntPtr.Zero)
                        RenderAndPlace(_layout.Text, _caret, _layout.Dpi, _alpha);
                    return;
            }
            base.WndProc(ref m);
        }

        static int ReadTextScale()
        {
            object value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Accessibility", "TextScaleFactor", 100);
            return value is int ? Math.Max(100, Math.Min(225, (int)value)) : 100;
        }

        public static GraphicsPath RoundedRect(float x, float y, float w, float h, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Max(1f, radius * 2f);
            if (d > w) d = w;
            if (d > h) d = h;
            p.AddArc(x, y, d, d, 180f, 90f);
            p.AddArc(x + w - d, y, d, d, 270f, 90f);
            p.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            p.AddArc(x, y + h - d, d, d, 90f, 90f);
            p.CloseFigure();
            return p;
        }

        public void RenderAndPlace(string text, RECT caret, int fallbackDpi, byte alpha)
        {
            // Right and Bottom are exclusive. The offset badge may otherwise select
            // a different monitor than the caret at a seam between two displays.
            var center = new POINT(caret.Left + Math.Max(0, caret.Right - caret.Left - 1) / 2,
                                   caret.Top + Math.Max(0, caret.Bottom - caret.Top - 1) / 2);
            IntPtr monitor = Native.MonitorFromPoint(center, 2 /*MONITOR_DEFAULTTONEAREST*/);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!Native.GetMonitorInfo(monitor, ref info)) return;
            int dpi = Native.GetMonitorDpi(monitor, fallbackDpi);
            if (_textScale == 0) _textScale = ReadTextScale();
            if (_densityMonitor != monitor)
            {
                _pixelsPerInch = Native.GetMonitorPixelDensity(monitor);
                _densityMonitor = monitor;
            }

            var layout = new BadgeLayout(text, dpi, _pixelsPerInch, _textScale, info.rcWork);
            IntPtr bitmap;
            if (!_surfaces.TryGetValue(layout, out bitmap))
            {
                bitmap = CreateSurface(layout);
                if (_surfaces.Count >= 16) ClearSurfaces();
                _surfaces.Add(layout, bitmap);
            }

            _layout = layout;
            _caret = caret;
            _position = layout.Position(caret, info.rcWork);
            _bitmap = bitmap;
            SetAlpha(alpha);
            if (!Visible)
                Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        static IntPtr CreateSurface(BadgeLayout layout)
        {
            int size = layout.Size;
            double scale = layout.Dpi / 96.0;
            double edge = layout.Edge / scale;
            double margin = layout.Margin / scale;
            var root = new Media.ContainerVisual();
            Media.VisualTreeHelper.SetRootDpi(root, new System.Windows.DpiScale(scale, scale));

            var background = new Media.DrawingVisual
            {
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = margin * 1.4,
                    ShadowDepth = edge / 22,
                    Direction = 270,
                    Opacity = 0.35,
                    Color = Media.Colors.Black
                }
            };
            root.Children.Add(background);
            using (var dc = background.RenderOpen())
            {
                var fill = new Media.SolidColorBrush(Media.Color.FromArgb(215, 51, 51, 53));
                double radius = edge * 5 / 22;
                dc.DrawRoundedRectangle(fill, null, new System.Windows.Rect(margin, margin, edge, edge), radius, radius);
            }

            // Draw outside the effect. Center the ink, not the font's line box, and
            // snap its baseline to a whole physical row even at fractional scale.
            var glyph = new Media.DrawingVisual();
            root.Children.Add(glyph);
            Media.TextOptions.SetTextRenderingMode(glyph, Media.TextRenderingMode.Grayscale);
            Media.TextOptions.SetTextHintingMode(glyph, Media.TextHintingMode.Fixed);
            var label = new Media.FormattedText(layout.Text, CultureInfo.GetCultureInfo("zh-CN"),
                System.Windows.FlowDirection.LeftToRight, new Media.Typeface("Microsoft YaHei UI"),
                layout.Em / scale, Media.Brushes.White, null, Media.TextFormattingMode.Ideal, scale);
            double centerFromBaseline = label.Height + label.OverhangAfter - label.Extent / 2 - label.Baseline;
            double baseline = Math.Round(size / 2.0 - centerFromBaseline * scale);
            // Snap the central stroke to a pixel center, not the badge width to an
            // odd number. Even widths only need a half-pixel adjustment to the ink.
            double centerX = (size - 1) / 2 + 0.5;
            using (var dc = glyph.RenderOpen())
                dc.DrawText(label, new System.Windows.Point(centerX / scale - label.Width / 2, baseline / scale - label.Baseline));

            var image = new Media.Imaging.RenderTargetBitmap(size, size, layout.Dpi, layout.Dpi, Media.PixelFormats.Pbgra32);
            image.Render(root);

            // UpdateLayeredWindow consumes premultiplied BGRA directly. Avoid a second
            // alpha multiplication of the antialiased strokes in Bitmap.GetHbitmap.
            var header = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32
            };
            IntPtr pixels;
            IntPtr bitmap = Native.CreateDIBSection(IntPtr.Zero, ref header, 0, out pixels, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                image.CopyPixels(System.Windows.Int32Rect.Empty, pixels, size * size * 4, size * 4);
                return bitmap;
            }
            catch
            {
                Native.DeleteObject(bitmap);
                throw;
            }
        }

        public void SetAlpha(byte a)
        {
            _alpha = a;
            if (_bitmap == IntPtr.Zero) return;
            IntPtr old = Native.SelectObject(_memDc, _bitmap);
            try
            {
                var src = new POINT();
                var size = new SIZE(_layout.Size, _layout.Size);
                var blend = new BLENDFUNCTION { SourceConstantAlpha = a, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref _position, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                Native.SelectObject(_memDc, old);
            }
        }

        public void HideWindow()
        {
            Native.ShowWindow(Handle, SW_HIDE);
        }

        void ClearSurfaces()
        {
            foreach (var bitmap in _surfaces.Values) Native.DeleteObject(bitmap);
            _surfaces.Clear();
            _bitmap = IntPtr.Zero;
        }

        public void Dispose()
        {
            ClearSurfaces();
            if (_memDc != IntPtr.Zero) { Native.DeleteDC(_memDc); _memDc = IntPtr.Zero; }
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left, Top, Right, Bottom;
        public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X, Y;
        public POINT(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE
    {
        public int CX, CY;
        public SIZE(int cx, int cy) { CX = cx; CY = cy; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE
    {
        public ushort usagePage, usage;
        public uint flags;
        public IntPtr target;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTHEADER
    {
        public uint type, size;
        public IntPtr device, wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWKEYBOARDINPUT
    {
        public RAWINPUTHEADER header;
        public ushort makeCode, flags, reserved, vkey;
        public uint message, extraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize, style;
        public Native.WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TEXTMETRICW
    {
        public int tmHeight, tmAscent, tmDescent, tmInternalLeading, tmExternalLeading;
        public int tmAveCharWidth, tmMaxCharWidth, tmWeight, tmOverhang;
        public int tmDigitizedAspectX, tmDigitizedAspectY;
        public char tmFirstChar, tmLastChar, tmDefaultChar, tmBreakChar;
        public byte tmItalic, tmUnderlined, tmStruckOut, tmPitchAndFamily, tmCharSet;
    }

    static class Native
    {
        public delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        const int SM_XVIRTUALSCREEN = 76;
        const int SM_YVIRTUALSCREEN = 77;
        const int SM_CXVIRTUALSCREEN = 78;
        const int SM_CYVIRTUALSCREEN = 79;
        const int WM_GETFONT = 0x0031;
        const int DWMWA_CLOAKED = 14;

        public static void ReleaseCom(object obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }

        public static bool TryGetGuiThreadInfo(uint tid, out GUITHREADINFO info)
        {
            info = new GUITHREADINFO { cbSize = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            return GetGUIThreadInfo(tid, ref info);
        }

        public static bool InVirtualScreen(int x, int y)
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            if (vw <= 0 || vh <= 0)
            {
                vx = 0; vy = 0;
                vw = GetSystemMetrics(0);
                vh = GetSystemMetrics(1);
            }
            return x >= vx - 8 && y >= vy - 8 && x <= vx + vw + 8 && y <= vy + vh + 8;
        }

        public static int GetWindowMonitorDpi(IntPtr hwnd)
        {
            return GetMonitorDpi(MonitorFromWindow(hwnd, 2), 96);
        }

        public static int GetPointMonitorDpi(int x, int y, int fallbackDpi = 96)
        {
            return GetMonitorDpi(MonitorFromPoint(new POINT(x, y), 2), fallbackDpi);
        }

        public static int GetMonitorDpi(IntPtr monitor, int fallbackDpi)
        {
            int dpi = QueryDpi(monitor, 0 /*MDT_EFFECTIVE_DPI*/);
            return dpi >= 72 && dpi <= 480 ? dpi : fallbackDpi;
        }

        public static int GetMonitorPixelDensity(IntPtr monitor)
        {
            // An RDP desktop need not be shown on the server's physical panel.
            if (GetSystemMetrics(0x1000 /*SM_REMOTESESSION*/) != 0) return 0;
            return QueryDpi(monitor, 2 /*MDT_RAW_DPI*/);
        }

        static int QueryDpi(IntPtr monitor, int type)
        {
            try
            {
                uint dx, dy;
                if (monitor == IntPtr.Zero || GetDpiForMonitor(monitor, type, out dx, out dy) != 0)
                    return 0;
                if (type == 0) return (int)dx;
                // Discard implausible display metadata and non-square pixel estimates.
                if (dx >= 50 && dx <= 600 && Math.Abs((double)dx - dy) <= dx * 0.05)
                    return (int)((dx + dy + 1) / 2);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return 0;
        }

        public static double GetWindowDpiScale(IntPtr hwnd)
        {
            try
            {
                IntPtr ctx = GetWindowDpiAwarenessContext(hwnd);
                if (GetAwarenessFromDpiAwarenessContext(ctx) == 2 /*DPI_AWARENESS_PER_MONITOR_AWARE*/)
                    return 1.0;
                uint winDpi = GetDpiForWindow(hwnd);
                if (winDpi < 72 || winDpi > 480) winDpi = 96;
                return (double)GetWindowMonitorDpi(hwnd) / winDpi;
            }
            catch
            {
                return 1.0;
            }
        }

        public static void ClientToPhysicalRect(IntPtr hwnd, int cx, int cy, int cw, int ch, out POINT screenPt, out int physW, out int physH)
        {
            double scale = GetWindowDpiScale(hwnd);
            if (Math.Abs(scale - 1.0) < 0.001)
            {
                screenPt = new POINT(cx, cy);
                ClientToScreen(hwnd, ref screenPt);
                physW = cw;
                physH = ch;
                return;
            }

            var origin = new POINT(0, 0);
            ClientToScreen(hwnd, ref origin);
            screenPt = new POINT(origin.X + (int)Math.Round(cx * scale), origin.Y + (int)Math.Round(cy * scale));
            physW = (int)Math.Round(cw * scale);
            physH = (int)Math.Round(ch * scale);
        }

        public static int GetFontHeight(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return 0;
            try
            {
                IntPtr hFont;
                if (SendMessageTimeout(hwnd, WM_GETFONT, IntPtr.Zero, IntPtr.Zero, 0x0002, 35, out hFont) == IntPtr.Zero || hFont == IntPtr.Zero)
                    return 0;
                IntPtr hdc = GetDC(hwnd);
                if (hdc == IntPtr.Zero) return 0;
                try
                {
                    IntPtr old = SelectObject(hdc, hFont);
                    TEXTMETRICW tm;
                    bool ok = GetTextMetricsW(hdc, out tm);
                    SelectObject(hdc, old);
                    if (!ok || tm.tmHeight <= 0) return 0;
                    return (int)Math.Round(tm.tmHeight * GetWindowDpiScale(hwnd));
                }
                finally
                {
                    ReleaseDC(hwnd, hdc);
                }
            }
            catch
            {
                return 0;
            }
        }

        public static bool IsWindowResponsive(IntPtr hwnd, uint timeoutMs)
        {
            if (hwnd == IntPtr.Zero) return false;
            IntPtr res;
            return SendMessageTimeout(hwnd, 0 /*WM_NULL*/, IntPtr.Zero, IntPtr.Zero, 0x0002 /*SMTO_ABORTIFHUNG*/, timeoutMs, out res) != IntPtr.Zero;
        }

        public static bool IsWindowCloaked(IntPtr hwnd)
        {
            try
            {
                int cloaked;
                return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, Marshal.SizeOf(typeof(int))) == 0 && cloaked != 0;
            }
            catch { return false; }
        }

        public static string GetWindowClassName(IntPtr hwnd)
        {
            var sb = new StringBuilder(128);
            int n = GetClassName(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : string.Empty;
        }

        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int GetAwarenessFromDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO info);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO pci);
        [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] public static extern IntPtr GetKeyboardLayout(uint idThread);
        [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("imm32.dll")] public static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);
        [DllImport("oleacc.dll")] public static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")] public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hWinEventHook);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")] public static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE device, uint count, uint size);
        [DllImport("user32.dll")] public static extern uint GetRawInputData(IntPtr input, uint command, out RAWKEYBOARDINPUT data, ref uint size, uint headerSize);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DispatchMessage(ref MSG lpMsg);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll", SetLastError = true)] public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] public static extern bool GetTextMetricsW(IntPtr hdc, out TEXTMETRICW lptm);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, int colorKey, ref BLENDFUNCTION blend, int flags);
    }
}
