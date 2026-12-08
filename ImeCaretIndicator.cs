using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using Accessibility;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ImeCaretIndicator
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, "Local\\ImeCaretIndicator", out created))
            {
                if (!created) return;
                try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); } catch { try { SetProcessDPIAware(); } catch { } }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var app = new HintApp()) Application.Run(app);
            }
        }
    }

    sealed class HintApp : ApplicationContext
    {
        const int WM_IME_CONTROL = 0x0283;
        const int IMC_GETCONVERSIONMODE = 0x0001;
        const int IMC_GETOPENSTATUS = 0x0005;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "ImeCaretIndicator";

        readonly Overlay _overlay = new Overlay();
        readonly System.Windows.Forms.Timer _poll = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _fade = new System.Windows.Forms.Timer();
        int _fadeFrom, _fadeTo, _fadeMs;
        DateTime _fadeStart;
        bool _hiding;
        readonly NotifyIcon _tray;
        readonly MenuItem _autoStartItem;

        string _state;          // "中" / "英"
        bool _capsOn;
        IntPtr _mouseHook = IntPtr.Zero;
        MouseHookProc _mouseHookProc;
        bool _clickPending;
        IntPtr _uiaSkipHwnd;
        DateTime _uiaSkipAt = DateTime.MinValue;
        readonly System.Windows.Forms.Timer _kick = new System.Windows.Forms.Timer();
        IntPtr _focus;
        RECT _shownCaret;
        int _dpi = 96;
        DateTime _shownAt;
        IntPtr _hook = IntPtr.Zero;
        KbdHookProc _hookProc;
        DateTime _shiftDownAt;
        DateTime _shiftUpAt;
        RECT _imeAnchor;
        DateTime _imeAnchorAt = DateTime.MinValue;
        IntPtr _imeAnchorHwnd;
        bool _shiftUsedOtherKey;
        bool _pendingShiftFlip;
        string _stateBeforeShift;
        const int HoldMs = 1200;

        public HintApp()
        {
            EnsureAutoStart();

            _autoStartItem = new MenuItem("开机启动", ToggleAutoStart);
            _autoStartItem.Checked = IsAutoStartOn();
            var menu = new ContextMenu(new[] { _autoStartItem, new MenuItem("-"), new MenuItem("退出", (s, e) => ExitApp()) });

            _tray = new NotifyIcon
            {
                Icon = MakeIcon(),
                Text = "输入法提示",
                Visible = true,
                ContextMenu = menu
            };

            _hookProc = HandleHook;
            _hook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _hookProc, GetModuleHandle(null), 0);
            _mouseHookProc = HandleMouse;
            _mouseHook = SetWindowsHookExMouse(14 /*WH_MOUSE_LL*/, _mouseHookProc, GetModuleHandle(null), 0);

            _fade.Interval = 16;
            _fade.Tick += FadeTick;

            _kick.Interval = 30;
            _kick.Tick += delegate { _kick.Stop(); Poll(null, EventArgs.Empty); };

            _poll.Interval = 55;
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
                using (var path = Overlay.Rounded(new Rectangle(1, 1, 30, 30), 8)) g.FillPath(b, path);
                using (var f = new Font("Microsoft YaHei UI", 18f, GraphicsUnit.Pixel))
                using (var tb = new SolidBrush(Color.White))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("中", f, tb, new RectangleF(0, 0, 32, 32), sf);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        void Poll(object sender, EventArgs e)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) { Hide(); return; }

            if (_overlay.Visible && (DateTime.Now - _shownAt).TotalMilliseconds > HoldMs) { Hide(); return; }

            uint pid;
            uint tid = GetWindowThreadProcessId(fg, out pid);
            uint dpi = 96;
            try
            {
                IntPtr mon = MonitorFromWindow(fg, 2);
                uint dx, dy;
                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx >= 72 && dx <= 480) dpi = dx;
            }
            catch { }
            if (dpi < 72 || dpi > 480) dpi = 96;

            bool capsNow = (GetKeyState(0x14) & 1) != 0;
            bool capsChanged = capsNow != _capsOn;
            _capsOn = capsNow;

            string state = QueryState(fg);

            if (_pendingShiftFlip && (DateTime.Now - _shiftUpAt).TotalMilliseconds > 25)
            {
                _pendingShiftFlip = false;
                string before = _stateBeforeShift;
                if (before != null && (state == null || state == before))
                    state = before == "中" ? "英" : "中";
            }

            bool changed = state != null && _state != null && state != _state;
            bool focusChanged = fg != _focus;
            bool clickShow = _clickPending;
            _clickPending = false;
            bool wantShow = changed || focusChanged || capsChanged || clickShow;

            _state = state ?? _state;
            _focus = fg;
            _dpi = (int)dpi;

            if (!wantShow && !_overlay.Visible) return;

            RECT caret;
            // UIA is the reliable source in browsers/Electron; GTI for classic Win32 edits
            bool valid = TryCaret(tid, fg, wantShow, out caret);

            // ImTip-compatible last resort: apps with an IME context but no caret API
            // (WeChat/Qt, some Electron shells) show the hint at the pointer, but only
            // when the input state actually changes - never on window switches.
            if (!valid && (changed || capsChanged))
            {
                RECT anchor;
                if (TryImeAnchor(out anchor))
                {
                    _imeAnchor = anchor; _imeAnchorAt = DateTime.Now; _imeAnchorHwnd = fg;
                    caret = anchor; valid = true;
                }
                else if (_imeAnchorHwnd == fg && (DateTime.Now - _imeAnchorAt).TotalSeconds < 10)
                {
                    caret = _imeAnchor; valid = true;
                }
                else if (ImmGetDefaultIMEWnd(fg) != IntPtr.Zero)
                {
                    POINT mp;
                    if (GetCursorPos(out mp))
                    {
                        caret = new RECT(mp.X + 12, mp.Y, mp.X + 13, mp.Y + 18);
                        valid = true;
                    }
                }
            }

            if (wantShow)
            {
                if (valid) Show(caret);
                else Hide();
            }
            else if (_overlay.Visible)
            {
                RECT now;
                if (TrySystemCaret(tid, out now) &&
                    (Math.Abs(now.Left - _shownCaret.Left) > 2 || Math.Abs(now.Top - _shownCaret.Top) > 2))
                {
                    // follow the caret instead of disappearing while typing
                    Show(now);
                }
            }
        }

        bool TryCaret(uint tid, IntPtr fg, bool allowUia, out RECT caret)
        {
            RECT win;
            bool haveWin = GetWindowRect(fg, out win);
            caret = new RECT();

            // 1) system caret (classic edits, consoles)
            IntPtr hwndFocus;
            if (TrySystemCaretEx(tid, out caret, out hwndFocus) && InsideWindow(win, haveWin, caret)) return true;

            // 2) MSAA caret object: Chromium / Electron expose the real caret here
            if (TryCaretMsaa(fg, out caret) && Plausible(caret) && InsideWindow(win, haveWin, caret)) return true;

            bool skipUia = (_uiaSkipHwnd == fg && (DateTime.Now - _uiaSkipAt).TotalSeconds < 15) || UiaUseless(fg);
            if (allowUia && !skipUia)
            {
                // 3) UI Automation (browsers, Electron, WinUI)
                if (TryCaretUia(out caret) && Plausible(caret) && InsideWindow(win, haveWin, caret)) return true;
                _uiaSkipHwnd = fg; _uiaSkipAt = DateTime.Now;

            }
            caret = new RECT();
            return false;
        }

        static bool TrySystemCaret(uint tid, out RECT caret)
        {
            IntPtr focus;
            return TrySystemCaretEx(tid, out caret, out focus);
        }

        static bool TrySystemCaretEx(uint tid, out RECT caret, out IntPtr hwndFocus)
        {
            caret = new RECT();
            hwndFocus = IntPtr.Zero;
            var gti = new GUITHREADINFO();
            gti.cbSize = Marshal.SizeOf(gti);
            if (!GetGUIThreadInfo(tid, ref gti)) return false;
            hwndFocus = gti.hwndFocus;
            IntPtr hwnd = gti.hwndCaret;
            bool real = gti.rcCaret.Right > gti.rcCaret.Left || gti.rcCaret.Bottom > gti.rcCaret.Top;
            if (hwnd == IntPtr.Zero || !real) return false;
            var tl = new POINT(gti.rcCaret.Left, gti.rcCaret.Top);
            var br = new POINT(gti.rcCaret.Right, gti.rcCaret.Bottom);
            ClientToScreen(hwnd, ref tl);
            ClientToScreen(hwnd, ref br);
            caret = new RECT(tl.X, tl.Y, br.X, br.Y);
            if (caret.Bottom - caret.Top < 8) caret.Bottom = caret.Top + 18;
            if (caret.Right - caret.Left < 1) caret.Right = caret.Left + 1;
            return Plausible(caret);
        }

        static bool InsideWindow(RECT win, bool haveWin, RECT r)
        {
            if (!haveWin) return true;
            int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
            return cx >= win.Left - 8 && cx <= win.Right + 8 && cy >= win.Top - 8 && cy <= win.Bottom + 8;
        }

        static bool TryCaretUia(out RECT caret)
        {
            caret = new RECT();
            try
            {
                AutomationElement focused = AutomationElement.FocusedElement;
                AutomationElement el = focused;
                for (int depth = 0; el != null && depth < 6; depth++)
                {
                    if (CaretFromElement(el, out caret)) return true;
                    el = TreeWalker.ControlViewWalker.GetParent(el);
                }

                if (focused != null)
                {
                    var cond = new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true);
                    AutomationElementCollection found = focused.FindAll(TreeScope.Subtree, cond);
                    int limit = Math.Min(found.Count, 12);
                    for (int i = 0; i < limit; i++)
                        if (CaretFromElement(found[i], out caret)) return true;
                }
            }
            catch { }
            return false;
        }

        static bool TryImeAnchor(out RECT caret)
        {
            caret = new RECT();
            RECT found = new RECT();
            bool hit = false;
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                var cls = new System.Text.StringBuilder(128);
                GetClassName(h, cls, cls.Capacity);
                string c = cls.ToString();
                if (c.IndexOf("Candidate", StringComparison.OrdinalIgnoreCase) < 0) return true;
                RECT r;
                if (!GetWindowRect(h, out r)) return true;
                int w = r.Right - r.Left, hh = r.Bottom - r.Top;
                if (w < 120 || hh < 16 || hh > 120) return true;
                // candidate window sits right under the composition caret
                found = new RECT(r.Left, r.Top - 24, r.Left + 1, r.Top - 4);
                hit = true;
                return false;
            }, IntPtr.Zero);
            if (hit) caret = found;
            return hit;
        }

        delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);

        static bool TryCaretMsaa(IntPtr hwnd, out RECT caret)
        {
            caret = new RECT();
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                Guid iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
                object obj;
                if (AccessibleObjectFromWindow(hwnd, 0xFFFFFFF8 /*OBJID_CARET*/, ref iid, out obj) != 0 || obj == null) return false;
                var acc = obj as IAccessible;
                if (acc == null) return false;
                int role = Convert.ToInt32(acc.get_accRole(0));
                if (role != 7 /*ROLE_SYSTEM_CARET*/) return false;
                int x, y, w, h;
                acc.accLocation(out x, out y, out w, out h, 0);
                if (w <= 0 || h < 4) return false;
                caret = new RECT(x, y, x + w, y + h);
                return true;
            }
            catch { return false; }
        }

        [DllImport("oleacc.dll")]
        static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object ppv);

        static bool CaretFromElement(AutomationElement el, out RECT caret)
        {
            caret = new RECT();
            try
            {
                object pat;
                if (!el.TryGetCurrentPattern(TextPattern.Pattern, out pat)) return false;
                var tp = pat as TextPattern;
                if (tp == null) return false;
                TextPatternRange[] sel = tp.GetSelection();
                if (sel == null || sel.Length == 0) return false;
                System.Windows.Rect[] rects = sel[sel.Length - 1].GetBoundingRectangles();
                if (rects == null || rects.Length == 0) return false;
                System.Windows.Rect r = rects[rects.Length - 1];
                if (r.Width > 8 || r.Height < 6 || r.Height > 80) return false;
                caret = new RECT((int)Math.Round(r.Left), (int)Math.Round(r.Top), (int)Math.Round(r.Left + Math.Max(r.Width, 1)), (int)Math.Round(r.Top + r.Height));
                return true;
            }
            catch { return false; }
        }

        static bool UiaUseless(IntPtr hwnd)
        {
            var sb = new System.Text.StringBuilder(64);
            GetClassName(hwnd, sb, sb.Capacity);
            string c = sb.ToString();
            return c.StartsWith("Qt", StringComparison.OrdinalIgnoreCase)
                || c.StartsWith("CASCADIA", StringComparison.OrdinalIgnoreCase);
        }

        static bool Plausible(RECT r)
        {
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 0 || h <= 4 || h > 160) return false;
            int sx = GetSystemMetrics(0), sy = GetSystemMetrics(1);
            if (r.Left < -8 || r.Top < -8 || r.Left > sx || r.Top > sy) return false;
            return true;
        }

        static string QueryState(IntPtr fg)
        {
            try
            {
                uint pid;
            uint tid = GetWindowThreadProcessId(fg, out pid);
                IntPtr hkl = GetKeyboardLayout(tid);
                int lang = (int)hkl & 0xFFFF;
                if (lang != 0x0804 && lang != 0x0404 && lang != 0x0C04) return "英";
                IntPtr ime = ImmGetDefaultIMEWnd(fg);
                if (ime == IntPtr.Zero) return "英";
                long open = SendControl(ime, IMC_GETOPENSTATUS);
                if (open != 1) return "英";
                long conv = SendControl(ime, IMC_GETCONVERSIONMODE);
                return (conv & 0x1) == 0x1 ? "中" : "英";
            }
            catch { return null; }
        }

        static long SendControl(IntPtr ime, int command)
        {
            IntPtr result;
            IntPtr ok = SendMessageTimeout(ime, WM_IME_CONTROL, new IntPtr(command), IntPtr.Zero, 0x0002, 80, out result);
            return ok == IntPtr.Zero ? 0 : result.ToInt64();
        }

        void Show(RECT caret)
        {
            int s = _dpi;
            bool caps = (GetKeyState(0x14) & 1) != 0;
            string label = caps ? "大" : _state;
            int w = Math.Max(16, s * 22 / 96);
            int h = Math.Max(16, s * 22 / 96);
            int x = caret.Right + Math.Max(3, s * 6 / 96);
            int y = caret.Bottom + Math.Max(3, s * 5 / 96);

            var wa = new RECT();
            System.Drawing.Point pt = new System.Drawing.Point(x, y);
            IntPtr mon = MonitorFromPoint(new POINT(pt.X, pt.Y), 2);
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO(); mi.cbSize = Marshal.SizeOf(mi);
                if (GetMonitorInfo(mon, ref mi))
                {
                    wa = mi.rcWork;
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
            _tray.Text = "输入法：" + label;
        }

        IntPtr HandleHook(int nCode, IntPtr wParam, IntPtr lParam)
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
                    if (vk == 0xA0 || vk == 0xA1) _shiftDownAt = DateTime.Now;
                    else _shiftUsedOtherKey = true;
                }
                else if (up && (vk == 0xA0 || vk == 0xA1))
                {
                    double held = (DateTime.Now - _shiftDownAt).TotalMilliseconds;
                    if (held < 320 && !_shiftUsedOtherKey)
                    {
                        _stateBeforeShift = _state;
                        _shiftUpAt = DateTime.Now;
                        _pendingShiftFlip = _stateBeforeShift != null;
                        _kick.Start();
                    }
                    _shiftUsedOtherKey = false;
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        IntPtr HandleMouse(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && wParam.ToInt32() == 0x0201 /*WM_LBUTTONDOWN*/) _clickPending = true;
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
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
            _fadeFrom = from; _fadeTo = to; _fadeMs = Math.Max(1, ms);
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
            if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _overlay.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            ExitThread();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; } }
        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        struct GUITHREADINFO
        {
            public int cbSize; public int flags;
            public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
            public RECT rcCaret;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO info);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
        [DllImport("imm32.dll")] static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint idThread);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int maxCount);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int idHook, KbdHookProc lpfn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")] static extern IntPtr SetWindowsHookExMouse(int idHook, MouseHookProc lpfn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
        delegate IntPtr KbdHookProc(int nCode, IntPtr wParam, IntPtr lParam);
        delegate IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr extraInfo; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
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
        const int SW_SHOWNOACTIVATE = 4;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;
        const int ULW_ALPHA = 2;

        static readonly WndProc Proc = DefWindowProc;
        IntPtr _hwnd;
        IntPtr _classAtom;
        int _w, _h;
        Bitmap _cache;
        int _cacheX, _cacheY, _cacheW, _cacheH;

        public bool Visible { get { return _hwnd != IntPtr.Zero && IsWindowVisible(_hwnd); } }

        public Overlay()
        {
            var wc = new WNDCLASSEX();
            wc.cbSize = Marshal.SizeOf(wc);
            wc.lpfnWndProc = Proc;
            wc.hInstance = GetModuleHandle(null);
            wc.lpszClassName = "ImeCaretIndicatorOverlay";
            _classAtom = RegisterClassEx(ref wc);

            _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                "ImeCaretIndicatorOverlay", "", WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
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
            int totalW = w + margin * 2, totalH = h + margin * 2;

            var border = new System.Windows.Controls.Border();
            border.Width = w;
            border.Height = h;
            border.CornerRadius = new System.Windows.CornerRadius(dpi * 5.0 / 96.0);
            border.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(215, 58, 58, 60));
            border.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            border.VerticalAlignment = System.Windows.VerticalAlignment.Center;
            border.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = margin * 1.4,
                ShadowDepth = 1,
                Direction = 270,
                Opacity = 0.35,
                Color = System.Windows.Media.Colors.Black
            };
            border.SnapsToDevicePixels = true;

            var label = new System.Windows.Controls.TextBlock();
            label.Text = text;
            label.Foreground = System.Windows.Media.Brushes.White;
            label.FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
            label.FontSize = dpi * 13.0 / 96.0;
            label.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            label.VerticalAlignment = System.Windows.VerticalAlignment.Center;
            System.Windows.Media.TextOptions.SetTextRenderingMode(label, System.Windows.Media.TextRenderingMode.Grayscale);
            System.Windows.Media.TextOptions.SetTextFormattingMode(label, System.Windows.Media.TextFormattingMode.Ideal);
            border.Child = label;

            var host = new System.Windows.Controls.Grid();
            host.Width = totalW;
            host.Height = totalH;
            host.Children.Add(border);
            host.Measure(new System.Windows.Size(totalW, totalH));
            host.Arrange(new System.Windows.Rect(0, 0, totalW, totalH));

            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(totalW, totalH, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(host);

            var bmp = new Bitmap(totalW, totalH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, totalW, totalH), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                rtb.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, data.Stride * totalH, data.Stride);
            }
            finally { bmp.UnlockBits(data); }

            if (_cache != null) _cache.Dispose();
            _alpha = alpha;
            _cache = bmp;
            _cacheX = x - margin; _cacheY = y - margin; _cacheW = totalW; _cacheH = totalH;

            UpdateLayered(_cacheX, _cacheY, totalW, totalH, bmp, _alpha);
            SetWindowPos(_hwnd, new IntPtr(-1), _cacheX, _cacheY, totalW, totalH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        void UpdateLayered(int x, int y, int w, int h, Bitmap bmp, byte alpha)
        {
            _w = w; _h = h;
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = SelectObject(mem, hbmp);
            try
            {
                var dst = new POINT(x, y);
                var src = new POINT(0, 0);
                var size = new SIZE(w, h);
                var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 };
                UpdateLayeredWindow(_hwnd, screen, ref dst, ref size, mem, ref src, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                SelectObject(mem, old);
                DeleteObject(hbmp);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        byte _alpha = 255;

        public void SetAlpha(byte a)
        {
            _alpha = a;
            if (_cache != null && _hwnd != IntPtr.Zero)
                UpdateLayered(_cacheX, _cacheY, _cacheW, _cacheH, _cache, a);
        }

        public void HideWindow()
        {
            if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
        }

        public void Hide()
        {
            HideWindow();
        }

        public void Dispose()
        {
            if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEX
        {
            public int cbSize; public int style;
            public WndProc lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string lpszMenuName, lpszClassName;
            public IntPtr hIconSm;
        }
        delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int CX, CY; public SIZE(int cx, int cy) { CX = cx; CY = cy; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, int colorKey, ref BLENDFUNCTION blend, int flags);
        [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
    }
}
