using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Accessibility;
using Microsoft.Win32;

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
                foreach (var a in args)
                    if (string.Equals(a, "--diag", StringComparison.OrdinalIgnoreCase)) diag = true;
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

    sealed class HintApp : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "ImeCaretIndicator";
        const int HoldMs = 1200;

        readonly Overlay _overlay = new Overlay();
        readonly UiaCaret _uia = new UiaCaret();
        readonly CandidateTracker _candidates = new CandidateTracker();
        readonly System.Windows.Forms.Timer _poll = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _fade = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _kick = new System.Windows.Forms.Timer();
        readonly string _diagPath;

        readonly NotifyIcon _tray;
        readonly MenuItem _autoStartItem;

        int _fadeFrom, _fadeTo, _fadeMs;
        DateTime _fadeStart;
        bool _hiding;

        string _state; // "中" / "英"
        bool _capsOn;
        IntPtr _focus;
        int _dpi = 96;
        DateTime _shownAt;
        RECT _shownCaret;
        CaretSource _shownSource = CaretSource.None;

        // GuiInfo selection-hold: classic controls temporarily hide hwndCaret while text is selected
        IntPtr _lastGuiFocus;
        RECT _lastGuiCaret;
        bool _hasLastGui;

        // Short negative cache when UIA returns nothing on an opaque window (reset on click/focus change)
        IntPtr _uiaMissHwnd;
        DateTime _uiaMissAt = DateTime.MinValue;
        bool _uiaMissReadOnly;
        bool _uiaMissNonEditable;

        // Window-relative REAL caret anchors (observed ONLY from real caret APIs or live IME candidate windows - NEVER mouse click coords)
        readonly Dictionary<IntPtr, WindowAnchor> _anchors = new Dictionary<IntPtr, WindowAnchor>();

        // Hooks & input state
        IntPtr _kbdHook = IntPtr.Zero;
        Native.HookProc _kbdHookProc;
        IntPtr _mouseHook = IntPtr.Zero;
        Native.HookProc _mouseHookProc;

        bool _shiftDown;
        bool _shiftUsedOtherKey;
        DateTime _shiftDownAt;
        DateTime _shiftUpAt;
        bool _pendingShiftFlip;
        string _stateBeforeShift;

        bool _clickPending;
        bool _clickReleased;
        bool _clickWasIBeam;
        IntPtr _clickRootHwnd;
        DateTime _clickAt = DateTime.MinValue;

        struct WindowAnchor
        {
            public int DxLeft;
            public int MinDxLeft;    // Start-of-line X for the current vertical band (restored on Enter)
            public int DyEdge;
            public bool FromBottom;
            public int Height;
            public int WinW;
            public int WinH;
            public CaretSource Source;
            public DateTime UpdatedAt;
        }

        public HintApp() : this(false) { }

        public HintApp(bool diag)
        {
            if (diag) _diagPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ImeTip_diag.log");
            EnsureAutoStart();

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
                Text = "输入法提示",
                Visible = true,
                ContextMenu = menu
            };

            _kbdHookProc = HandleKeyboard;
            _kbdHook = Native.SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _kbdHookProc, Native.GetModuleHandle(null), 0);
            _mouseHookProc = HandleMouse;
            _mouseHook = Native.SetWindowsHookEx(14 /*WH_MOUSE_LL*/, _mouseHookProc, Native.GetModuleHandle(null), 0);

            _candidates.Start();

            _fade.Interval = 16;
            _fade.Tick += FadeTick;

            _kick.Interval = 22;
            _kick.Tick += delegate { _kick.Stop(); Poll(null, EventArgs.Empty); };

            _poll.Interval = 50;
            _poll.Tick += Poll;
            _poll.Start();
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var b = new SolidBrush(Color.FromArgb(34, 34, 36)))
                using (var path = Overlay.Rounded(new Rectangle(1, 1, 30, 30), 8))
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

        void Poll(object sender, EventArgs e)
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) { Hide(); return; }

            if (_overlay.Visible && (DateTime.Now - _shownAt).TotalMilliseconds > HoldMs)
                Hide();

            uint pid;
            uint tid = Native.GetWindowThreadProcessId(fg, out pid);
            if (tid == 0) { Hide(); return; }

            int dpi = Native.GetWindowMonitorDpi(fg);
            _dpi = dpi;

            GUITHREADINFO gti;
            bool haveGti = Native.TryGetGuiThreadInfo(tid, out gti);
            IntPtr hwndFocus = haveGti && gti.hwndFocus != IntPtr.Zero ? gti.hwndFocus : fg;

            RECT winRect;
            bool haveWin = Native.GetWindowRect(fg, out winRect);

            // Passively observe any visible IME candidate window (e.g. WeType / MS Pinyin / Sogou / Rime)
            // continuously while typing, NOT only after Shift closes it!
            RECT liveCandCaret;
            bool haveLiveCand = _candidates.TryGetLiveCaret(fg, winRect, haveWin, dpi, out liveCandCaret);
            if (haveLiveCand && haveWin)
            {
                SaveWindowAnchor(fg, winRect, liveCandCaret, CaretSource.ImeCandidate);
            }

            bool capsNow = (Native.GetKeyState(0x14 /*VK_CAPITAL*/) & 1) != 0;
            bool capsChanged = capsNow != _capsOn;
            _capsOn = capsNow;

            bool isChineseLayout;
            string state = ImeState.Query(fg, hwndFocus, tid, out isChineseLayout);

            if (_pendingShiftFlip)
            {
                double sinceUp = (DateTime.Now - _shiftUpAt).TotalMilliseconds;
                if (state != null && _stateBeforeShift != null && state != _stateBeforeShift)
                {
                    // Real IME already reported the flip!
                    _pendingShiftFlip = false;
                }
                else if (sinceUp >= 45)
                {
                    _pendingShiftFlip = false;
                    if (isChineseLayout && !capsNow && _stateBeforeShift != null && (state == null || state == _stateBeforeShift))
                        state = _stateBeforeShift == "中" ? "英" : "中";
                }
            }

            bool stateChanged = state != null && _state != null && state != _state;
            bool focusChanged = fg != _focus;

            bool clickShow = false;
            bool clickReleasedIBeam = false;
            if (_clickPending)
            {
                double clickAge = (DateTime.Now - _clickAt).TotalMilliseconds;
                if (_clickRootHwnd != IntPtr.Zero && _clickRootHwnd != fg && clickAge < 180)
                {
                    // Clicked window is still becoming foreground; keep pending for the next tick
                }
                else
                {
                    clickShow = clickAge < 600;
                    clickReleasedIBeam = clickShow && _clickReleased && _clickWasIBeam &&
                                         (_clickRootHwnd == IntPtr.Zero || _clickRootHwnd == fg);
                    _clickPending = false;
                    if (_clickReleased)
                    {
                        _clickReleased = false;
                        _clickWasIBeam = false;
                    }
                }
            }

            if (focusChanged)
            {
                _hasLastGui = false;
                _uiaMissHwnd = IntPtr.Zero;
            }
            else if (clickShow)
            {
                _uiaMissHwnd = IntPtr.Zero;
            }

            bool wantShow = stateChanged || focusChanged || capsChanged || clickShow;

            if (state != null) _state = state;
            else if (_state == null) _state = "英";
            _focus = fg;

            if (!wantShow && !_overlay.Visible) return;

            if (wantShow)
            {
                RECT caret;
                CaretSource source;
                bool readonlyDoc;
                bool nonEditableControl;

                bool valid = TryDirectCaret(tid, fg, hwndFocus, haveGti, gti, winRect, haveWin,
                    out caret, out source, out readonlyDoc, out nonEditableControl);

                if (valid && haveWin && (source == CaretSource.GuiInfo || source == CaretSource.MsaaCaret))
                {
                    SaveWindowAnchor(fg, winRect, caret, source);
                }

                if (!valid && !readonlyDoc && !nonEditableControl)
                {
                    // Fallback for opaque self-drawn apps that expose no caret API while empty:
                    // NEVER use mouse click coordinates as a caret anchor; ONLY use previously observed
                    // real caret / live IME candidate positions for this window.
                    bool allowSavedAnchor = stateChanged || capsChanged || clickReleasedIBeam;
                    if (allowSavedAnchor)
                    {
                        if (haveLiveCand)
                        {
                            caret = liveCandCaret;
                            source = CaretSource.ImeCandidate;
                            valid = true;
                        }
                        else if (haveWin && TryGetWindowAnchor(fg, winRect, out caret, out source))
                        {
                            valid = true;
                        }
                        else if ((stateChanged || capsChanged) && ImeState.HasImeContext(fg, hwndFocus))
                        {
                            POINT mp;
                            if (Native.GetCursorPos(out mp) && Native.InVirtualScreen(mp.X, mp.Y))
                            {
                                int lineH = Math.Max(16, dpi * 18 / 96);
                                caret = new RECT(mp.X + 8, mp.Y - 2, mp.X + 9, mp.Y + lineH);
                                source = CaretSource.Pointer;
                                valid = true;
                            }
                        }
                    }
                }

                if (_diagPath != null)
                {
                    LogDiag(fg, gti, haveGti, stateChanged, capsChanged, focusChanged, clickShow, clickReleasedIBeam,
                        readonlyDoc, nonEditableControl, valid, source, caret);
                }

                if (valid) Show(caret, source);
                else Hide();
                return;
            }

            // Overlay is currently visible: follow live caret movement while typing
            if (_overlay.Visible)
            {
                RECT movedCaret;
                CaretSource movedSource;
                if (TryFollowCaret(tid, fg, hwndFocus, haveGti, gti, winRect, haveWin, haveLiveCand, liveCandCaret, out movedCaret, out movedSource))
                {
                    if (haveWin && (movedSource == CaretSource.GuiInfo || movedSource == CaretSource.MsaaCaret))
                        SaveWindowAnchor(fg, winRect, movedCaret, movedSource);

                    if (movedSource != _shownSource ||
                        Math.Abs(movedCaret.Left - _shownCaret.Left) > 2 ||
                        Math.Abs(movedCaret.Top - _shownCaret.Top) > 2)
                    {
                        Show(movedCaret, movedSource);
                    }
                }
            }
        }

        bool TryDirectCaret(
            uint tid, IntPtr fg, IntPtr hwndFocus,
            bool haveGti, GUITHREADINFO gti,
            RECT winRect, bool haveWin,
            out RECT caret, out CaretSource source,
            out bool readonlyDoc, out bool nonEditableControl)
        {
            caret = new RECT();
            source = CaretSource.None;
            readonlyDoc = false;
            nonEditableControl = false;

            // Tier 1: System caret (Win32 Edit, RichEdit, Scintilla, WinForms, Conhost, etc.)
            if (haveGti && TrySystemCaret(gti, out caret) && InsideWindow(winRect, haveWin, caret))
            {
                _lastGuiFocus = hwndFocus;
                _lastGuiCaret = caret;
                _hasLastGui = true;
                source = CaretSource.GuiInfo;
                return true;
            }

            // Tier 2: MSAA OBJID_CARET (Chromium, Edge, Chrome, VS Code, Electron)
            if (TryCaretMsaa(hwndFocus, fg, out caret) && InsideWindow(winRect, haveWin, caret))
            {
                _hasLastGui = false;
                source = CaretSource.MsaaCaret;
                return true;
            }

            // Tier 3: Native UIA 3.0 COM (Windows Terminal / OMP, WinUI 3, Word, WPF, Listary, accessible Qt/Web)
            bool useCachedMiss = _uiaMissHwnd == fg && (DateTime.Now - _uiaMissAt).TotalSeconds < 3.0;
            if (!useCachedMiss)
            {
                RECT uiaCaret;
                CaretSource uiaSrc;
                bool roDoc;
                bool nonEdit;
                if (_uia.TryProbe(fg, hwndFocus, out uiaCaret, out uiaSrc, out roDoc, out nonEdit))
                {
                    if (!roDoc && Native.InVirtualScreen(uiaCaret.Left, uiaCaret.Top) && InsideWindow(winRect, haveWin, uiaCaret))
                    {
                        _uiaMissHwnd = IntPtr.Zero;
                        _hasLastGui = false;
                        caret = uiaCaret;
                        source = uiaSrc;
                        return true;
                    }
                    readonlyDoc = roDoc;
                    nonEditableControl = nonEdit;
                }
                else
                {
                    readonlyDoc = roDoc;
                    nonEditableControl = nonEdit;
                }
                _uiaMissHwnd = fg;
                _uiaMissAt = DateTime.Now;
                _uiaMissReadOnly = readonlyDoc;
                _uiaMissNonEditable = nonEditableControl;
            }
            else
            {
                readonlyDoc = _uiaMissReadOnly;
                nonEditableControl = _uiaMissNonEditable;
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
                if (_uia.TryTrackFocused(out caret) && Native.InVirtualScreen(caret.Left, caret.Top) && InsideWindow(winRect, haveWin, caret))
                {
                    source = CaretSource.UiaSelection;
                    return true;
                }
                return false;
            }

            // For fallback sources (ImeCandidate / Pointer / UiaEmptyEdit), always check if a real
            // system/MSAA caret has appeared (e.g. Qt 5.15 creating its 2x2 caret on mouse-up or typing).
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
            if (_shownSource == CaretSource.UiaEmptyEdit)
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
            // Filter Tk / self-managed placeholder (0,0) 0x0 or 1x1 caret,
            // while preserving valid 0x0 / 2x2 real carets (e.g. Qt 5.15 QWindowsInputContext)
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
            if (!Native.IsWindowResponsive(hwnd, 80)) return false;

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

                // Chromium / Electron marks unfocused stale carets with STATE_SYSTEM_INVISIBLE (0x8000)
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

                // Normalize small bitmap carets (e.g. Qt 5.15's 2x2 transparent caret) to line height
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
        }

        static bool InsideWindow(RECT win, bool haveWin, RECT r)
        {
            if (!haveWin) return true;
            int cx = (r.Left + r.Right) / 2;
            int cy = (r.Top + r.Bottom) / 2;
            return cx >= win.Left - 12 && cx <= win.Right + 12 && cy >= win.Top - 12 && cy <= win.Bottom + 12;
        }

        void SaveWindowAnchor(IntPtr hwnd, RECT win, RECT caret, CaretSource source)
        {
            int winW = win.Right - win.Left;
            int winH = win.Bottom - win.Top;
            if (winW < 80 || winH < 80) return;

            int dxLeft = caret.Left - win.Left;
            int midY = (win.Top + win.Bottom) / 2;
            bool fromBottom = caret.Bottom > midY;
            int dyEdge = fromBottom ? (win.Bottom - caret.Bottom) : (caret.Top - win.Top);

            int minDxLeft = dxLeft;
            WindowAnchor prev;
            if (_anchors.TryGetValue(hwnd, out prev) && prev.FromBottom == fromBottom && Math.Abs(prev.DyEdge - dyEdge) < 90)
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
                WinW = winW,
                WinH = winH,
                Source = source,
                UpdatedAt = DateTime.Now
            };
            _anchors[hwnd] = anchor;

            if (_anchors.Count > 24)
            {
                var dead = new List<IntPtr>();
                IntPtr oldest = IntPtr.Zero;
                DateTime oldestAt = DateTime.MaxValue;
                foreach (var kv in _anchors)
                {
                    if (!Native.IsWindow(kv.Key)) dead.Add(kv.Key);
                    else if (kv.Value.UpdatedAt < oldestAt) { oldestAt = kv.Value.UpdatedAt; oldest = kv.Key; }
                }
                foreach (var k in dead) _anchors.Remove(k);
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

        void LogDiag(IntPtr fg, GUITHREADINFO gti, bool haveGti, bool stateChanged, bool capsChanged,
            bool focusChanged, bool clickShow, bool clickReleasedIBeam, bool roDoc, bool nonEdit,
            bool valid, CaretSource source, RECT caret)
        {
            try
            {
                string line = string.Format(
                    "{0:HH:mm:ss.fff} fg=0x{1:X} cls={2} trig=[st={3} cap={4} foc={5} clk={6} ib={7}] gti=(ok={8} ch=0x{9:X} rc={10},{11},{12},{13}) uia=(ro={14} ne={15}) -> valid={16} src={17} caret={18},{19},{20},{21}\r\n",
                    DateTime.Now, fg.ToInt64(), Native.GetWindowClassName(fg),
                    stateChanged ? 1 : 0, capsChanged ? 1 : 0, focusChanged ? 1 : 0, clickShow ? 1 : 0, clickReleasedIBeam ? 1 : 0,
                    haveGti ? 1 : 0, gti.hwndCaret.ToInt64(), gti.rcCaret.Left, gti.rcCaret.Top, gti.rcCaret.Right, gti.rcCaret.Bottom,
                    roDoc ? 1 : 0, nonEdit ? 1 : 0, valid ? 1 : 0, source, caret.Left, caret.Top, caret.Right, caret.Bottom);
                System.IO.File.AppendAllText(_diagPath, line);
            }
            catch { }
        }

        bool TryGetWindowAnchor(IntPtr hwnd, RECT win, out RECT caret, out CaretSource source)
        {
            caret = new RECT();
            source = CaretSource.None;
            WindowAnchor a;
            if (!_anchors.TryGetValue(hwnd, out a)) return false;

            int winW = win.Right - win.Left;
            int winH = win.Bottom - win.Top;
            if (winW < 80 || winH < 80) return false;

            int x = win.Left + a.DxLeft;
            int top, bottom;
            if (a.FromBottom)
            {
                bottom = win.Bottom - a.DyEdge;
                top = bottom - a.Height;
            }
            else
            {
                top = win.Top + a.DyEdge;
                bottom = top + a.Height;
            }

            // Ensure the reconstructed anchor still lies inside the current window bounds
            if (x < win.Left - 8 || x > win.Right + 8 || top < win.Top - 8 || bottom > win.Bottom + 16)
                return false;
            if (!Native.InVirtualScreen(x, top)) return false;

            caret = new RECT(x, top, x + 1, bottom);
            source = a.Source;
            return true;
        }

        void Show(RECT caret, CaretSource source)
        {
            int s = Native.GetPointMonitorDpi(caret.Right, caret.Bottom);
            if (s < 72 || s > 480) s = _dpi;

            bool caps = (Native.GetKeyState(0x14 /*VK_CAPITAL*/) & 1) != 0;
            string label = caps ? "大" : (_state ?? "英");

            int w = Math.Max(16, s * 22 / 96);
            int h = Math.Max(16, s * 22 / 96);
            int x = caret.Right + Math.Max(3, s * 6 / 96);
            int y = caret.Bottom + Math.Max(3, s * 5 / 96);

            IntPtr mon = Native.MonitorFromPoint(new POINT(x, y), 2 /*MONITOR_DEFAULTTONEAREST*/);
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (Native.GetMonitorInfo(mon, ref mi))
                {
                    RECT wa = mi.rcWork;
                    if (x + w > wa.Right) x = wa.Right - w;
                    if (y + h > wa.Bottom) y = wa.Bottom - h;
                    if (x < wa.Left) x = wa.Left;
                    if (y < wa.Top) y = wa.Top;
                }
            }

            bool fresh = !_overlay.Visible || _hiding;
            _overlay.RenderAndPlace(label, x, y, w, h, s, fresh ? (byte)0 : (byte)240);
            if (fresh)
            {
                _hiding = false;
                StartFade(0, 240, 80);
            }
            _shownAt = DateTime.Now;
            _shownCaret = caret;
            _shownSource = source;
            _tray.Text = "输入法：" + label;
        }

        IntPtr HandleKeyboard(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                int vk = (int)k.vkCode;
                bool down = msg == 0x0100 || msg == 0x0104;
                bool up = msg == 0x0101 || msg == 0x0105;

                if (down)
                {
                    if (vk == 0xA0 || vk == 0xA1)
                    {
                        // Guard against key-repeat resetting _shiftDownAt while Shift is held
                        if (!_shiftDown)
                        {
                            _shiftDown = true;
                            _shiftDownAt = DateTime.Now;
                            _shiftUsedOtherKey = false;
                        }
                    }
                    else
                    {
                        if (_shiftDown) _shiftUsedOtherKey = true;

                        if (vk == 0x14 /*VK_CAPITAL*/)
                        {
                            KickPoll(16);
                        }
                        else if (vk == 0x0D /*VK_RETURN*/)
                        {
                            // Submitting a chat message / starting a new line moves caret back to line start
                            ResetAnchorToLineStart(_focus);
                        }
                        else if (vk == 0x20 /*VK_SPACE*/)
                        {
                            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                            bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
                            if (ctrl || win) KickPoll(25);
                        }
                    }
                }
                else if (up)
                {
                    if (vk == 0xA0 || vk == 0xA1)
                    {
                        bool wasDown = _shiftDown;
                        _shiftDown = false;
                        if (wasDown)
                        {
                            double held = (DateTime.Now - _shiftDownAt).TotalMilliseconds;
                            if (held < 320 && !_shiftUsedOtherKey)
                            {
                                _stateBeforeShift = _state;
                                _shiftUpAt = DateTime.Now;
                                _pendingShiftFlip = _stateBeforeShift != null;
                                KickPoll(20);
                            }
                            else if (_shiftUsedOtherKey)
                            {
                                bool alt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                                bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                                if (alt || ctrl) KickPoll(25);
                            }
                        }
                        _shiftUsedOtherKey = false;
                    }
                    else if (vk == 0x14 /*VK_CAPITAL*/)
                    {
                        KickPoll(16);
                    }
                }
            }
            return Native.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        IntPtr HandleMouse(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == 0x0201 /*WM_LBUTTONDOWN*/ || msg == 0x0202 /*WM_LBUTTONUP*/)
                {
                    var m = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    IntPtr under = Native.WindowFromPoint(m.pt);
                    IntPtr root = under != IntPtr.Zero ? Native.GetAncestor(under, 2 /*GA_ROOT*/) : IntPtr.Zero;
                    if (root == IntPtr.Zero) root = under;

                    bool isIBeam = Native.IsIBeamCursor();
                    _clickPending = true;
                    _clickRootHwnd = root;
                    _clickAt = DateTime.Now;

                    if (msg == 0x0201)
                    {
                        _clickReleased = false;
                        _clickWasIBeam = isIBeam;
                        // Immediate check for controls that move their real caret on mousedown (Win32/Chromium/WT)
                        KickPoll(30);
                    }
                    else
                    {
                        _clickReleased = true;
                        _clickWasIBeam = _clickWasIBeam || isIBeam;
                        // Re-check after mouse-up so Qt 5.15 RequestSoftwareInputPanel (CreateCaret/SetCaretPos) has fired
                        KickPoll(40);
                    }
                }
            }
            return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        void KickPoll(int delayMs)
        {
            _kick.Stop();
            _kick.Interval = Math.Max(10, delayMs);
            _kick.Start();
        }

        void Hide()
        {
            if (!_overlay.Visible) return;
            if (_hiding) return;
            _hiding = true;
            StartFade(240, 0, 150);
        }

        void StartFade(int from, int to, int ms)
        {
            _fadeFrom = from;
            _fadeTo = to;
            _fadeMs = Math.Max(1, ms);
            _fadeStart = DateTime.Now;
            _fade.Start();
        }

        void FadeTick(object sender, EventArgs e)
        {
            double t = (DateTime.Now - _fadeStart).TotalMilliseconds / _fadeMs;
            if (t >= 1)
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
            int a = _fadeFrom + (int)((_fadeTo - _fadeFrom) * t);
            _overlay.SetAlpha((byte)Math.Max(0, Math.Min(255, a)));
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
            _poll.Stop();
            _kick.Stop();
            _fade.Stop();
            _candidates.Dispose();
            _uia.Dispose();
            if (_kbdHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(_kbdHook); _kbdHook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _overlay.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            ExitThread();
        }
    }

    static class ImeState
    {
        const int WM_IME_CONTROL = 0x0283;
        const int IMC_GETCONVERSIONMODE = 0x0001;
        const int IMC_GETOPENSTATUS = 0x0005;
        const int LANG_CHINESE = 0x04;
        // Valid Chinese IME conversion bits: NATIVE(0x1) | FULLSHAPE(0x8) | SOFTKBD(0x80) | SYMBOL(0x400)
        const long ChineseAllowedMask = 0x0489L;

        public static bool IsChineseLayout(uint tid)
        {
            IntPtr hkl = Native.GetKeyboardLayout(tid);
            int langId = (int)((long)hkl & 0xFFFF);
            return (langId & 0x3FF) == LANG_CHINESE;
        }

        public static bool HasImeContext(IntPtr fg, IntPtr hwndFocus)
        {
            if (hwndFocus != IntPtr.Zero && Native.ImmGetDefaultIMEWnd(hwndFocus) != IntPtr.Zero) return true;
            return fg != IntPtr.Zero && Native.ImmGetDefaultIMEWnd(fg) != IntPtr.Zero;
        }

        public static string Query(IntPtr fg, IntPtr hwndFocus, uint tid, out bool isChineseLayout)
        {
            isChineseLayout = false;
            try
            {
                isChineseLayout = IsChineseLayout(tid);
                if (!isChineseLayout) return "英";

                IntPtr ime = hwndFocus != IntPtr.Zero ? Native.ImmGetDefaultIMEWnd(hwndFocus) : IntPtr.Zero;
                string res = QueryImeWindow(ime);
                if (res != null) return res;

                if (fg != hwndFocus)
                {
                    IntPtr imeFg = Native.ImmGetDefaultIMEWnd(fg);
                    if (imeFg != IntPtr.Zero && imeFg != ime)
                        return QueryImeWindow(imeFg);
                }

                return ime == IntPtr.Zero ? "英" : null;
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
            // Must check open status first: WeChat/CUAS keeps NATIVE bit set even in English mode
            if (open == 0) return "英";

            long conv;
            if (!SendControl(ime, IMC_GETCONVERSIONMODE, out conv)) return null;
            if ((conv & ~ChineseAllowedMask) != 0) return null;
            return (conv & 0x1) != 0 ? "中" : "英";
        }

        static bool SendControl(IntPtr ime, int command, out long value)
        {
            IntPtr result;
            IntPtr ok = Native.SendMessageTimeout(ime, WM_IME_CONTROL, new IntPtr(command), IntPtr.Zero, 0x0002 /*SMTO_ABORTIFHUNG*/, 60, out result);
            if (ok == IntPtr.Zero) { value = 0; return false; }
            value = result.ToInt64();
            return true;
        }
    }

    /// <summary>
    /// Passively tracks live IME candidate windows (WeType, Microsoft Pinyin, Sogou, Rime/Weasel, etc.)
    /// via a low-overhead EVENT_OBJECT_SHOW hook + cached HWND fast checks.
    /// </summary>
    sealed class CandidateTracker : IDisposable
    {
        readonly uint _selfPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        readonly List<IntPtr> _known = new List<IntPtr>();
        IntPtr _winEventHook = IntPtr.Zero;
        Native.WinEventDelegate _winEventProc;
        DateTime _lastEnumAt = DateTime.MinValue;

        public void Start()
        {
            _winEventProc = OnWinEvent;
            // EVENT_OBJECT_SHOW (0x8002) only: zero mouse-move overhead
            _winEventHook = Native.SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, _winEventProc, 0, 0, 0x0002 /*WINEVENT_SKIPOWNPROCESS*/);
        }

        void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (idObject != 0 /*OBJID_WINDOW*/ || hwnd == IntPtr.Zero) return;
            if (IsCandidateClass(hwnd)) Remember(hwnd);
        }

        void Remember(IntPtr hwnd)
        {
            if (_known.Contains(hwnd)) return;
            _known.Add(hwnd);
            if (_known.Count > 16) _known.RemoveAt(0);
        }

        public bool TryGetLiveCaret(IntPtr fg, RECT fgRect, bool haveFgRect, int dpi, out RECT caret)
        {
            caret = new RECT();

            // 1) Fast path: check already-discovered candidate HWNDs (~1 microsecond)
            for (int i = _known.Count - 1; i >= 0; i--)
            {
                IntPtr h = _known[i];
                if (!Native.IsWindow(h)) { _known.RemoveAt(i); continue; }
                RECT r;
                if (TryValidateCandidateWindow(h, fgRect, haveFgRect, out r))
                {
                    caret = CaretFromCandidateRect(r, fgRect, haveFgRect, dpi);
                    return true;
                }
            }

            // 2) Throttled discovery scan (at most every 300ms) in case a candidate window existed before startup
            if ((DateTime.Now - _lastEnumAt).TotalMilliseconds < 300) return false;
            _lastEnumAt = DateTime.Now;

            RECT found = new RECT();
            IntPtr foundHwnd = IntPtr.Zero;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!Native.IsWindowVisible(h)) return true;
                if (!IsCandidateClass(h)) return true;
                RECT r;
                if (!TryValidateCandidateWindow(h, fgRect, haveFgRect, out r)) return true;
                found = r;
                foundHwnd = h;
                return false;
            }, IntPtr.Zero);

            if (foundHwnd != IntPtr.Zero)
            {
                Remember(foundHwnd);
                caret = CaretFromCandidateRect(found, fgRect, haveFgRect, dpi);
                return true;
            }
            return false;
        }

        bool IsCandidateClass(IntPtr hwnd)
        {
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || pid == _selfPid) return false;

            string cls = Native.GetWindowClassName(hwnd);
            if (string.IsNullOrEmpty(cls)) return false;

            // Skip drop-shadow / decoration sibling windows (e.g. WeType.NativeCandidate.Decoration.v2)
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
                string title = Native.GetWindowTitle(hwnd);
                if (title.IndexOf("Text Input", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    title.IndexOf("输入", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        bool TryValidateCandidateWindow(IntPtr hwnd, RECT fgRect, bool haveFgRect, out RECT rect)
        {
            rect = new RECT();
            if (!Native.IsWindowVisible(hwnd)) return false;
            if (Native.IsWindowCloaked(hwnd)) return false;
            if (!Native.GetWindowRect(hwnd, out rect)) return false;

            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w < 40 || w > 1400 || h < 18 || h > 360) return false;
            if (!Native.InVirtualScreen(rect.Left, rect.Top)) return false;

            if (haveFgRect)
            {
                if (rect.Right < fgRect.Left - 120 || rect.Left > fgRect.Right + 120 ||
                    rect.Bottom < fgRect.Top - 120 || rect.Top > fgRect.Bottom + 180)
                    return false;
            }
            return true;
        }

        static RECT CaretFromCandidateRect(RECT cand, RECT fgRect, bool haveFgRect, int dpi)
        {
            int lineH = Math.Max(16, dpi * 20 / 96);
            int gap = Math.Max(2, dpi * 4 / 96);
            int x = cand.Left;

            // Default: candidate bar sits just below the composition caret
            int top = cand.Top - lineH - gap;
            int bottom = cand.Top - gap;

            // If placing above the candidate bar would leave the window top, candidate flipped above the caret
            if (haveFgRect && top < fgRect.Top && (cand.Bottom + gap + lineH <= fgRect.Bottom + 16))
            {
                top = cand.Bottom + gap;
                bottom = top + lineH;
            }

            if (haveFgRect)
            {
                if (x < fgRect.Left) x = fgRect.Left + 8;
                if (x > fgRect.Right - 4) x = fgRect.Right - 4;
            }

            return new RECT(x, top, x + 1, bottom);
        }

        public void Dispose()
        {
            if (_winEventHook != IntPtr.Zero)
            {
                Native.UnhookWinEvent(_winEventHook);
                _winEventHook = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// Native UI Automation 3.0 COM caret detector (CUIAutomation8 + 150ms transaction timeout).
    /// Covers Windows Terminal (TermControl / OMP), WinUI 3, Notepad, Word, WPF, Listary, and accessible Qt/Web.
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
                object obj = null;
                try { obj = new CUIAutomation8(); }
                catch { obj = new CUIAutomation(); }

                _uia = obj as IUIAutomation;
                var uia2 = obj as IUIAutomation2;
                if (uia2 != null)
                {
                    uia2.put_ConnectionTimeout(250);
                    uia2.put_TransactionTimeout(250);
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
            if (!Native.IsWindowResponsive(fg, 80)) return false;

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

                // 1) Try focused element and up to 3 non-Window ancestors for TextPattern2 / TextPattern
                IUIAutomationElement cur = focused;
                for (int depth = 0; cur != null && depth < 4; depth++)
                {
                    int curCt = depth == 0 ? ct : GetControlType(cur);
                    if (depth > 0 && curCt == CT_Window) break;

                    if (TryCaretFromTextElement(cur, out caret))
                    {
                        source = CaretSource.UiaSelection;
                        return true;
                    }

                    if (_walker == null) break;
                    IUIAutomationElement parent = null;
                    int hr = _walker.GetParentElement(cur, out parent);
                    cur = (hr == 0) ? parent : null;
                }

                // 2) Universal empty editable control fallback (empty Edit, writable Document, or TextPattern ComboBox)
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
        }

        /// <summary>
        /// Fast focused-only check used while the overlay is already visible to follow typing in WT/WinUI/Word.
        /// </summary>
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
                // Prefer TextPattern2::GetCaretRange when the provider supports it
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

                // Fallback to TextPattern::GetSelection (Windows Terminal, WinUI, Qt, Listary, etc.)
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
        }

        static bool TryRectFromRange(IUIAutomationTextRange range, out RECT caret)
        {
            caret = new RECT();

            // Check whether range is degenerate (zero-length caret vs highlighted selection)
            int endCmp = 1;
            bool isDegenerate = (range.CompareEndpoints(0 /*Start*/, range, 1 /*End*/, out endCmp) == 0 && endCmp == 0);

            int l, t, w, h;
            if (ExtractRect(range, true, out l, out t, out w, out h))
            {
                // Guard against broken web contenteditable providers returning the whole 800px box for a 0-length caret
                if (!(isDegenerate && w > Math.Max(h * 3, 60)))
                {
                    int x = (isDegenerate && w > 4) ? l : (l + w);
                    caret = new RECT(x, t, x + 1, t + h);
                    return true;
                }
            }

            // Standard UIA / NVDA / Windows Terminal path: degenerate range returns empty rects;
            // expand by one Character unit and compare endpoints to pick left vs right edge.
            IUIAutomationTextRange forward;
            if (range.Clone(out forward) == 0 && forward != null)
            {
                if (forward.ExpandToEnclosingUnit(0 /*TextUnit_Character*/) == 0 &&
                    ExtractRect(forward, false, out l, out t, out w, out h) &&
                    w <= Math.Max(h * 4, 140))
                {
                    int diff;
                    if (forward.CompareEndpoints(0 /*Start*/, range, 0 /*Start*/, out diff) == 0)
                    {
                        // diff == 0: standard providers (WT/WinUI) expand forward from caret -> left edge
                        // diff != 0: providers (Qt/WeChat) expand backward to preceding char -> right edge
                        int x = (diff == 0) ? l : (l + w);
                        caret = new RECT(x, t, x + 1, t + h);
                        return true;
                    }
                }
            }

            // Caret at end of text where forward character expansion is empty: step Start back 1 char -> right edge
            IUIAutomationTextRange backward;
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
                // Also support rich contenteditable inputs exposing role="combobox" (with TextPattern)
                if (!eligible && ct == CT_ComboBox && hasTextPattern) eligible = true;
                if (!eligible) return false;

                // Conservative mode: only anchor empty edit when explicitly confirmed writable (not read-only)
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
            _walker = null;
            _uia = null;
        }

        // Exact Windows SDK UIAutomationClient.h COM interface definitions (verified slot-by-slot)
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
            // 55 inherited IUIAutomation slots (0..54)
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
            // IUIAutomation2 slots (55..60)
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

    sealed class Overlay : IDisposable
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
        const int ULW_ALPHA = 2;

        static readonly Native.WndProc Proc = Native.DefWindowProc;
        IntPtr _hwnd;
        Bitmap _cache;
        string _cacheText;
        int _cacheDpi, _cacheInnerW, _cacheInnerH;
        int _cacheX, _cacheY, _cacheW, _cacheH;
        byte _alpha = 255;

        public bool Visible { get { return _hwnd != IntPtr.Zero && Native.IsWindowVisible(_hwnd); } }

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

            _hwnd = Native.CreateWindowEx(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                "ImeCaretIndicatorOverlay", "", WS_POPUP, 0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, radius * 2);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public void RenderAndPlace(string text, int x, int y, int w, int h, int dpi, byte alpha)
        {
            int margin = Math.Max(5, dpi * 8 / 96);
            int totalW = w + margin * 2;
            int totalH = h + margin * 2;

            bool needRender = _cache == null || _cacheText != text || _cacheDpi != dpi || _cacheInnerW != w || _cacheInnerH != h;
            if (needRender)
            {
                var border = new System.Windows.Controls.Border
                {
                    Width = w,
                    Height = h,
                    CornerRadius = new System.Windows.CornerRadius(dpi * 5.0 / 96.0),
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(215, 58, 58, 60)),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                    SnapsToDevicePixels = true,
                    Effect = new System.Windows.Media.Effects.DropShadowEffect
                    {
                        BlurRadius = margin * 1.4,
                        ShadowDepth = 1,
                        Direction = 270,
                        Opacity = 0.35,
                        Color = System.Windows.Media.Colors.Black
                    }
                };

                var label = new System.Windows.Controls.TextBlock
                {
                    Text = text,
                    Foreground = System.Windows.Media.Brushes.White,
                    FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
                    FontSize = dpi * 13.0 / 96.0,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                };
                System.Windows.Media.TextOptions.SetTextRenderingMode(label, System.Windows.Media.TextRenderingMode.Grayscale);
                System.Windows.Media.TextOptions.SetTextFormattingMode(label, System.Windows.Media.TextFormattingMode.Ideal);
                border.Child = label;

                var host = new System.Windows.Controls.Grid { Width = totalW, Height = totalH };
                host.Children.Add(border);
                host.Measure(new System.Windows.Size(totalW, totalH));
                host.Arrange(new System.Windows.Rect(0, 0, totalW, totalH));

                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(totalW, totalH, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(host);

                var bmp = new Bitmap(totalW, totalH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var data = bmp.LockBits(new Rectangle(0, 0, totalW, totalH), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try { rtb.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, data.Stride * totalH, data.Stride); }
                finally { bmp.UnlockBits(data); }

                if (_cache != null) _cache.Dispose();
                _cache = bmp;
                _cacheText = text;
                _cacheDpi = dpi;
                _cacheInnerW = w;
                _cacheInnerH = h;
                _cacheW = totalW;
                _cacheH = totalH;
            }

            _alpha = alpha;
            _cacheX = x - margin;
            _cacheY = y - margin;

            UpdateLayered(_cacheX, _cacheY, _cacheW, _cacheH, _cache, _alpha);
            Native.SetWindowPos(_hwnd, new IntPtr(-1), _cacheX, _cacheY, _cacheW, _cacheH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        void UpdateLayered(int x, int y, int w, int h, Bitmap bmp, byte alpha)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(mem, hbmp);
            try
            {
                var dst = new POINT(x, y);
                var src = new POINT(0, 0);
                var size = new SIZE(w, h);
                var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(_hwnd, screen, ref dst, ref size, mem, ref src, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                Native.SelectObject(mem, old);
                Native.DeleteObject(hbmp);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        public void SetAlpha(byte a)
        {
            _alpha = a;
            if (_cache != null && _hwnd != IntPtr.Zero)
                UpdateLayered(_cacheX, _cacheY, _cacheW, _cacheH, _cache, a);
        }

        public void HideWindow()
        {
            if (_hwnd != IntPtr.Zero) Native.ShowWindow(_hwnd, SW_HIDE);
        }

        public void Dispose()
        {
            if (_cache != null) { _cache.Dispose(); _cache = null; }
            if (_hwnd != IntPtr.Zero) { Native.DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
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
    struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr extraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData, flags, time;
        public IntPtr extraInfo;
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
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        const int SM_XVIRTUALSCREEN = 76;
        const int SM_YVIRTUALSCREEN = 77;
        const int SM_CXVIRTUALSCREEN = 78;
        const int SM_CYVIRTUALSCREEN = 79;
        const int WM_GETFONT = 0x0031;
        const int DWMWA_CLOAKED = 14;
        const int CURSOR_SHOWING = 0x00000001;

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
            try
            {
                IntPtr mon = MonitorFromWindow(hwnd, 2);
                uint dx, dy;
                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx >= 72 && dx <= 480)
                    return (int)dx;
            }
            catch { }
            return 96;
        }

        public static int GetPointMonitorDpi(int x, int y)
        {
            try
            {
                IntPtr mon = MonitorFromPoint(new POINT(x, y), 2);
                uint dx, dy;
                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx >= 72 && dx <= 480)
                    return (int)dx;
            }
            catch { }
            return 96;
        }

        /// <summary>
        /// Converts a client-space caret rect to physical screen coordinates, properly scaling
        /// System-DPI-aware and DPI-unaware windows across mixed-DPI monitors.
        /// </summary>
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
                if (SendMessageTimeout(hwnd, WM_GETFONT, IntPtr.Zero, IntPtr.Zero, 0x0002, 40, out hFont) == IntPtr.Zero || hFont == IntPtr.Zero)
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

        public static bool IsIBeamCursor()
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            if (!GetCursorInfo(ref ci)) return false;
            if ((ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return false;
            IntPtr ibeam = LoadCursor(IntPtr.Zero, new IntPtr(32513 /*IDC_IBEAM*/));
            return ibeam != IntPtr.Zero && ci.hCursor == ibeam;
        }

        public static string GetWindowClassName(IntPtr hwnd)
        {
            var sb = new StringBuilder(128);
            int n = GetClassName(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : string.Empty;
        }

        public static string GetWindowTitle(IntPtr hwnd)
        {
            var sb = new StringBuilder(128);
            int n = GetWindowText(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : string.Empty;
        }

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
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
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
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] public static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] public static extern bool GetTextMetricsW(IntPtr hdc, out TEXTMETRICW lptm);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, int colorKey, ref BLENDFUNCTION blend, int flags);
    }
}
