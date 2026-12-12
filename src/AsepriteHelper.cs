using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace AsepritePowerHelper
{
    internal static class Native
    {
        public const uint WM_IME_CONTROL = 0x0283;
        public const int IMC_GETCONVERSIONMODE = 0x0001;
        public const int IMC_SETCONVERSIONMODE = 0x0002;
        public const int IMC_GETOPENSTATUS = 0x0005;
        public const int IMC_SETOPENSTATUS = 0x0006;

        public const int IME_CMODE_ALPHANUMERIC = 0x0000;
        public const int IME_CMODE_NATIVE = 0x0001;
        public const int IME_CMODE_SYMBOL = 0x0400;

        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        public const int VK_RETURN = 0x0D;
        public const int VK_ESCAPE = 0x1B;

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_SHOWWINDOW = 0x0040;

        public static void ForceForegroundAndTopMost(IntPtr hWnd, Rectangle bounds)
        {
            IntPtr fg = GetForegroundWindow();
            uint fgThread = 0;
            uint myThread = GetCurrentThreadId();
            bool attached = false;
            try
            {
                if (fg != IntPtr.Zero && fg != hWnd)
                {
                    uint dummyPid;
                    fgThread = GetWindowThreadProcessId(fg, out dummyPid);
                    if (fgThread != 0 && fgThread != myThread)
                    {
                        attached = AttachThreadInput(myThread, fgThread, true);
                    }
                }
                SetWindowPos(hWnd, HWND_TOPMOST, bounds.Left, bounds.Top, bounds.Width, bounds.Height, SWP_SHOWWINDOW);
                BringWindowToTop(hWnd);
                SetForegroundWindow(hWnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(myThread, fgThread, false);
                }
            }
        }

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("imm32.dll")]
        public static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int X, int Y);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        public static string GetProcessBaseNameFast(uint pid)
        {
            if (pid == 0) return string.Empty;
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return string.Empty;
            try
            {
                StringBuilder sb = new StringBuilder(260);
                uint size = (uint)sb.Capacity;
                if (QueryFullProcessImageName(hProc, 0, sb, ref size))
                {
                    return Path.GetFileNameWithoutExtension(sb.ToString());
                }
            }
            catch
            {
            }
            finally
            {
                CloseHandle(hProc);
            }
            return string.Empty;
        }

        public static void EnablePerMonitorDpiAwareness()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4)))
                    return;
            }
            catch
            {
            }
            try
            {
                SetProcessDPIAware();
            }
            catch
            {
            }
        }
    }

    internal sealed class ImeGuard
    {
        public bool Enabled = true;
        public string Mode = "smart";
        public bool AllowChineseByTool = false;
        public bool TempAllowChinese = false;
        public bool RestoreOnLeave = true;
        public bool AutoEnglishOnEnterEsc = true;

        private IntPtr _lastForegroundHwnd = IntPtr.Zero;
        private IntPtr _cachedHwnd = IntPtr.Zero;
        private bool _cachedIsAsepriteMain = false;

        private bool _wasInAsepriteMain = false;
        private bool _wasChineseBeforeAseprite = false;
        private int _savedChineseConvMode = Native.IME_CMODE_NATIVE | Native.IME_CMODE_SYMBOL;
        private bool _lastReportedChinese = false;
        private bool _enterWasDown = false;
        private bool _escWasDown = false;
        private DateTime _tempAllowStartUtc = DateTime.MinValue;
        private DateTime _chineseEnteredUtc = DateTime.MinValue;
        private DateTime _lastEnforceUtc = DateTime.MinValue;
        private bool _inSmartManualChinese = false;

        public Action<string> OnStatusChanged;

        public bool IsTargetAsepriteMainWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (hwnd == _cachedHwnd) return _cachedIsAsepriteMain;

            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            bool result = false;

            if (pid != 0)
            {
                string procName = Native.GetProcessBaseNameFast(pid);
                if (procName.Equals("Aseprite", StringComparison.OrdinalIgnoreCase))
                {
                    StringBuilder sb = new StringBuilder(64);
                    Native.GetClassName(hwnd, sb, sb.Capacity);
                    // Native Windows Save/Open/Color dialogs use "#32770" -> allow Chinese
                    result = (sb.ToString() != "#32770");
                }
            }

            _cachedHwnd = hwnd;
            _cachedIsAsepriteMain = result;
            return result;
        }

        public bool QueryImeState(IntPtr hwnd, out bool isOpen, out int convMode)
        {
            isOpen = false;
            convMode = 0;
            if (hwnd == IntPtr.Zero) return false;

            IntPtr imeWnd = Native.ImmGetDefaultIMEWnd(hwnd);
            if (imeWnd == IntPtr.Zero) return false;

            IntPtr openRes, convRes;
            IntPtr r1 = Native.SendMessageTimeout(
                imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_GETOPENSTATUS, IntPtr.Zero,
                Native.SMTO_ABORTIFHUNG, 60, out openRes);
            IntPtr r2 = Native.SendMessageTimeout(
                imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_GETCONVERSIONMODE, IntPtr.Zero,
                Native.SMTO_ABORTIFHUNG, 60, out convRes);

            if (r1 == IntPtr.Zero && r2 == IntPtr.Zero) return false;

            isOpen = openRes != IntPtr.Zero;
            convMode = convRes.ToInt32();
            return true;
        }

        public bool IsChineseMode(IntPtr hwnd)
        {
            bool isOpen;
            int convMode;
            if (!QueryImeState(hwnd, out isOpen, out convMode))
                return false;

            bool hasNative = (convMode & Native.IME_CMODE_NATIVE) != 0;
            if (isOpen && hasNative)
            {
                _savedChineseConvMode = convMode;
                return true;
            }
            return false;
        }

        public void ForceEnglish(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            IntPtr imeWnd = Native.ImmGetDefaultIMEWnd(hwnd);
            if (imeWnd == IntPtr.Zero) return;

            bool isOpen;
            int convMode;
            if (QueryImeState(hwnd, out isOpen, out convMode))
            {
                if ((convMode & Native.IME_CMODE_NATIVE) != 0)
                    _savedChineseConvMode = convMode;

                if (!isOpen && (convMode & Native.IME_CMODE_NATIVE) == 0)
                    return;
            }

            IntPtr dummy;
            Native.SendMessageTimeout(
                imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_SETCONVERSIONMODE, (IntPtr)Native.IME_CMODE_ALPHANUMERIC,
                Native.SMTO_ABORTIFHUNG, 60, out dummy);
            Native.SendMessageTimeout(
                imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_SETOPENSTATUS, IntPtr.Zero,
                Native.SMTO_ABORTIFHUNG, 60, out dummy);
        }

        public void RestoreChinese(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            IntPtr imeWnd = Native.ImmGetDefaultIMEWnd(hwnd);
            if (imeWnd == IntPtr.Zero) return;

            int targetMode = (_savedChineseConvMode & Native.IME_CMODE_NATIVE) != 0
                ? _savedChineseConvMode
                : (Native.IME_CMODE_NATIVE | Native.IME_CMODE_SYMBOL);

            IntPtr dummy;
            Native.SendMessageTimeout(
                imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_SETOPENSTATUS, (IntPtr)1,
                Native.SMTO_ABORTIFHUNG, 60, out dummy);
            Native.SendMessageTimeout(
                imeWnd, Native.WM_IME_CONTROL, (IntPtr)Native.IMC_SETCONVERSIONMODE, (IntPtr)targetMode,
                Native.SMTO_ABORTIFHUNG, 60, out dummy);
        }

        public void SetAllowChineseByTool(bool allow)
        {
            if (AllowChineseByTool == allow) return;
            AllowChineseByTool = allow;

            if (!Enabled) return;
            IntPtr fg = Native.GetForegroundWindow();
            if (!IsTargetAsepriteMainWindow(fg)) return;

            if (allow)
            {
                _inSmartManualChinese = false;
                RestoreChinese(fg);
                Notify("chinese_tool");
            }
            else
            {
                TempAllowChinese = false;
                _inSmartManualChinese = false;
                ForceEnglish(fg);
                Notify("english_locked");
            }
        }

        public void TriggerTempAllowChinese(bool enable)
        {
            TempAllowChinese = enable;
            _tempAllowStartUtc = DateTime.UtcNow;
            _enterWasDown = (Native.GetAsyncKeyState(Native.VK_RETURN) & 0x8000) != 0;
            _escWasDown = (Native.GetAsyncKeyState(Native.VK_ESCAPE) & 0x8000) != 0;

            IntPtr fg = Native.GetForegroundWindow();
            if (IsTargetAsepriteMainWindow(fg))
            {
                if (enable)
                {
                    RestoreChinese(fg);
                    Notify("chinese_temp");
                }
                else
                {
                    _inSmartManualChinese = false;
                    ForceEnglish(fg);
                    Notify("english_locked");
                }
            }
        }

        public void Tick(bool pickerActive)
        {
            if (!Enabled || pickerActive) return;

            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return;

            bool inAsepriteMain = IsTargetAsepriteMainWindow(fg);
            bool hwndChanged = fg != _lastForegroundHwnd;

            if (_wasInAsepriteMain && !inAsepriteMain)
            {
                TempAllowChinese = false;
                _inSmartManualChinese = false;
                if (RestoreOnLeave && _wasChineseBeforeAseprite)
                {
                    RestoreChinese(fg);
                }
            }

            if (!_wasInAsepriteMain && inAsepriteMain)
            {
                _wasChineseBeforeAseprite = IsChineseMode(fg);
                TempAllowChinese = false;
                _inSmartManualChinese = false;
                if (!AllowChineseByTool)
                {
                    ForceEnglish(fg);
                    _lastEnforceUtc = DateTime.UtcNow;
                    Notify("english_locked");
                }
            }

            if (inAsepriteMain)
            {
                bool enterDown = (Native.GetAsyncKeyState(Native.VK_RETURN) & 0x8000) != 0;
                bool escDown = (Native.GetAsyncKeyState(Native.VK_ESCAPE) & 0x8000) != 0;
                bool enterReleased = _enterWasDown && !enterDown;
                bool escReleased = _escWasDown && !escDown;

                if (TempAllowChinese)
                {
                    bool gracePassed = (DateTime.UtcNow - _tempAllowStartUtc).TotalMilliseconds > 250;
                    if (gracePassed && (escReleased || (AutoEnglishOnEnterEsc && enterReleased)))
                    {
                        TempAllowChinese = false;
                        _inSmartManualChinese = false;
                        if (!AllowChineseByTool)
                        {
                            ForceEnglish(fg);
                            Notify("english_locked");
                        }
                    }
                }
                else if (!AllowChineseByTool)
                {
                    if (Mode == "strict")
                    {
                        if (IsChineseMode(fg) && (DateTime.UtcNow - _lastEnforceUtc).TotalMilliseconds >= 80)
                        {
                            ForceEnglish(fg);
                            _lastEnforceUtc = DateTime.UtcNow;
                            Notify("english_locked");
                        }
                    }
                    else
                    {
                        bool isZh = IsChineseMode(fg);
                        if (isZh && !_inSmartManualChinese)
                        {
                            _inSmartManualChinese = true;
                            _chineseEnteredUtc = DateTime.UtcNow;
                        }
                        else if (!isZh && _inSmartManualChinese)
                        {
                            _inSmartManualChinese = false;
                        }

                        if (_inSmartManualChinese && AutoEnglishOnEnterEsc)
                        {
                            bool gracePassed = (DateTime.UtcNow - _chineseEnteredUtc).TotalMilliseconds > 250;
                            if (gracePassed && (escReleased || enterReleased))
                            {
                                _inSmartManualChinese = false;
                                ForceEnglish(fg);
                                _lastEnforceUtc = DateTime.UtcNow;
                                Notify("english_locked");
                            }
                        }
                        else if (hwndChanged && !_inSmartManualChinese)
                        {
                            ForceEnglish(fg);
                            _lastEnforceUtc = DateTime.UtcNow;
                        }
                    }
                }

                _enterWasDown = enterDown;
                _escWasDown = escDown;

                bool nowChinese = IsChineseMode(fg);
                if (nowChinese != _lastReportedChinese)
                {
                    _lastReportedChinese = nowChinese;
                    Notify(nowChinese ? "chinese_active" : "english_active");
                }
            }

            _wasInAsepriteMain = inAsepriteMain;
            _lastForegroundHwnd = fg;
        }

        private void Notify(string state)
        {
            var cb = OnStatusChanged;
            if (cb != null) cb(state);
        }
    }

    internal sealed class ColorPickedEventArgs : EventArgs
    {
        public Color PickedColor;
        public string Target;
        public int ScreenX;
        public int ScreenY;
        public bool Continuous;
    }

    internal sealed class ScreenColorPickerForm : Form
    {
        private readonly Bitmap _screenBitmap;
        private readonly Rectangle _virtualBounds;
        private Point _cursorVirtual;
        private int _gridRadius = 5;
        private const int LoupeSize = 154;
        private string _toastText = null;
        private DateTime _toastUntil = DateTime.MinValue;

        public event EventHandler<ColorPickedEventArgs> ColorPicked;
        public event EventHandler PickerClosed;

        public ScreenColorPickerForm(Bitmap capturedScreen, Rectangle virtualBounds)
        {
            _screenBitmap = capturedScreen;
            _virtualBounds = virtualBounds;

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = virtualBounds;
            Cursor = Cursors.Cross;

            Native.POINT pt;
            if (Native.GetCursorPos(out pt))
                _cursorVirtual = new Point(pt.X, pt.Y);
            else
                _cursorVirtual = new Point(virtualBounds.Left + virtualBounds.Width / 2, virtualBounds.Top + virtualBounds.Height / 2);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        private Color SampleColorAt(Point screenPt)
        {
            int bx = screenPt.X - _virtualBounds.Left;
            int by = screenPt.Y - _virtualBounds.Top;
            if (bx < 0) bx = 0;
            if (by < 0) by = 0;
            if (bx >= _screenBitmap.Width) bx = _screenBitmap.Width - 1;
            if (by >= _screenBitmap.Height) by = _screenBitmap.Height - 1;
            return _screenBitmap.GetPixel(bx, by);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Native.ForceForegroundAndTopMost(this.Handle, _virtualBounds);
            Activate();
            Focus();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _cursorVirtual = new Point(_virtualBounds.Left + e.X, _virtualBounds.Top + e.Y);
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Delta > 0 && _gridRadius > 3) _gridRadius--;
            else if (e.Delta < 0 && _gridRadius < 10) _gridRadius++;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            _cursorVirtual = new Point(_virtualBounds.Left + e.X, _virtualBounds.Top + e.Y);

            string target = "fg";
            if (e.Button == MouseButtons.Right) target = "bg";
            else if (e.Button == MouseButtons.Middle) target = "palette";
            else if (e.Button != MouseButtons.Left) return;

            EmitPick(target, (ModifierKeys & Keys.Shift) != 0);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                Close();
                return;
            }
            if (e.KeyCode == Keys.Enter)
            {
                EmitPick("fg", (ModifierKeys & Keys.Shift) != 0);
                return;
            }

            int dx = 0, dy = 0;
            if (e.KeyCode == Keys.Left) dx = -1;
            else if (e.KeyCode == Keys.Right) dx = 1;
            else if (e.KeyCode == Keys.Up) dy = -1;
            else if (e.KeyCode == Keys.Down) dy = 1;

            if (dx != 0 || dy != 0)
            {
                int nx = Math.Max(_virtualBounds.Left, Math.Min(_virtualBounds.Right - 1, _cursorVirtual.X + dx));
                int ny = Math.Max(_virtualBounds.Top, Math.Min(_virtualBounds.Bottom - 1, _cursorVirtual.Y + dy));
                _cursorVirtual = new Point(nx, ny);
                Native.SetCursorPos(nx, ny);
                Invalidate();
            }
        }

        private void EmitPick(string target, bool continuous)
        {
            Color c = SampleColorAt(_cursorVirtual);
            var handler = ColorPicked;
            if (handler != null)
            {
                handler(this, new ColorPickedEventArgs
                {
                    PickedColor = c,
                    Target = target,
                    ScreenX = _cursorVirtual.X,
                    ScreenY = _cursorVirtual.Y,
                    Continuous = continuous
                });
            }

            if (continuous)
            {
                string label = target == "bg" ? "背景色" : (target == "palette" ? "已入调色板" : "前景色");
                _toastText = string.Format("✓ {0} #{1:X2}{2:X2}{3:X2}", label, c.R, c.G, c.B);
                _toastUntil = DateTime.UtcNow.AddSeconds(1.2);
                Invalidate();
            }
            else
            {
                Close();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.DrawImageUnscaled(_screenBitmap, 0, 0);

            int localX = _cursorVirtual.X - _virtualBounds.Left;
            int localY = _cursorVirtual.Y - _virtualBounds.Top;
            Color centerColor = SampleColorAt(_cursorVirtual);

            int cardWidth = 228;
            int cardHeight = LoupeSize + 78;
            int offset = 24;

            Screen curScreen = Screen.FromPoint(_cursorVirtual);
            Rectangle monLocal = new Rectangle(
                curScreen.Bounds.Left - _virtualBounds.Left,
                curScreen.Bounds.Top - _virtualBounds.Top,
                curScreen.Bounds.Width,
                curScreen.Bounds.Height);

            int boxX = localX + offset;
            int boxY = localY + offset;
            if (boxX + cardWidth > monLocal.Right - 8)
                boxX = localX - offset - cardWidth;
            if (boxY + cardHeight > monLocal.Bottom - 8)
                boxY = localY - offset - cardHeight;
            if (boxX < monLocal.Left + 8) boxX = monLocal.Left + 8;
            if (boxY < monLocal.Top + 8) boxY = monLocal.Top + 8;

            // Subtle top banner on the active monitor so user immediately sees picker is active
            int bannerW = 420;
            int bannerH = 28;
            int bannerX = monLocal.Left + (monLocal.Width - bannerW) / 2;
            int bannerY = monLocal.Top + 14;
            using (SolidBrush bannerBg = new SolidBrush(Color.FromArgb(220, 20, 22, 28)))
            using (Pen bannerBorder = new Pen(Color.FromArgb(210, 90, 175, 255), 1))
            using (Font bannerFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold))
            using (SolidBrush bannerText = new SolidBrush(Color.White))
            {
                g.FillRectangle(bannerBg, bannerX, bannerY, bannerW, bannerH);
                g.DrawRectangle(bannerBorder, bannerX, bannerY, bannerW - 1, bannerH - 1);
                StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("全屏取色中  |  左键前景 · 右键背景 · 中键调色板 · Shift连取 · Esc退出",
                    bannerFont, bannerText, new RectangleF(bannerX, bannerY, bannerW, bannerH), sf);
            }

            using (SolidBrush bgBrush = new SolidBrush(Color.FromArgb(232, 24, 24, 28)))
            using (Pen borderPen = new Pen(Color.FromArgb(200, 95, 100, 115), 1))
            {
                g.FillRectangle(bgBrush, boxX, boxY, cardWidth, cardHeight);
                g.DrawRectangle(borderPen, boxX, boxY, cardWidth - 1, cardHeight - 1);
            }

            int loupeX = boxX + (cardWidth - LoupeSize) / 2;
            int loupeY = boxY + 8;
            int cells = _gridRadius * 2 + 1;

            using (Bitmap crop = new Bitmap(cells, cells, PixelFormat.Format32bppArgb))
            {
                for (int dy = -_gridRadius; dy <= _gridRadius; dy++)
                {
                    int sy = localY + dy;
                    for (int dx = -_gridRadius; dx <= _gridRadius; dx++)
                    {
                        int sx = localX + dx;
                        Color px = (sx >= 0 && sy >= 0 && sx < _screenBitmap.Width && sy < _screenBitmap.Height)
                            ? _screenBitmap.GetPixel(sx, sy)
                            : Color.FromArgb(255, 28, 28, 32);
                        crop.SetPixel(dx + _gridRadius, dy + _gridRadius, px);
                    }
                }

                GraphicsState state = g.Save();
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.SmoothingMode = SmoothingMode.None;
                g.DrawImage(crop, new Rectangle(loupeX, loupeY, LoupeSize, LoupeSize),
                    new Rectangle(0, 0, cells, cells), GraphicsUnit.Pixel);
                g.Restore(state);
            }

            float cellSize = (float)LoupeSize / cells;
            using (Pen gridPen = new Pen(Color.FromArgb(55, 255, 255, 255), 1))
            {
                for (int i = 1; i < cells; i++)
                {
                    int gx = loupeX + (int)Math.Round(i * cellSize);
                    int gy = loupeY + (int)Math.Round(i * cellSize);
                    g.DrawLine(gridPen, gx, loupeY, gx, loupeY + LoupeSize);
                    g.DrawLine(gridPen, loupeX, gy, loupeX + LoupeSize, gy);
                }
            }

            int centerCellX = loupeX + (int)Math.Round(_gridRadius * cellSize);
            int centerCellY = loupeY + (int)Math.Round(_gridRadius * cellSize);
            int centerCellW = Math.Max(4, (int)Math.Round(cellSize));
            int luminance = (centerColor.R * 299 + centerColor.G * 587 + centerColor.B * 114) / 1000;
            Color reticleColor = luminance > 140 ? Color.Black : Color.White;

            using (Pen outerPen = new Pen(reticleColor == Color.White ? Color.Black : Color.White, 3))
            using (Pen innerPen = new Pen(reticleColor, 1.5f))
            {
                g.DrawRectangle(outerPen, centerCellX, centerCellY, centerCellW, centerCellW);
                g.DrawRectangle(innerPen, centerCellX, centerCellY, centerCellW, centerCellW);
            }

            using (Pen loupeBorder = new Pen(Color.FromArgb(180, 220, 220, 230), 1))
            {
                g.DrawRectangle(loupeBorder, loupeX, loupeY, LoupeSize, LoupeSize);
            }

            int infoY = loupeY + LoupeSize + 8;
            using (SolidBrush swatchBrush = new SolidBrush(centerColor))
            using (Pen swatchBorder = new Pen(Color.White, 1))
            {
                g.FillRectangle(swatchBrush, boxX + 10, infoY, 34, 34);
                g.DrawRectangle(swatchBorder, boxX + 10, infoY, 34, 34);
            }

            string hex = string.Format("#{0:X2}{1:X2}{2:X2}", centerColor.R, centerColor.G, centerColor.B);
            string rgb = string.Format("RGB({0}, {1}, {2})  [{3},{4}]", centerColor.R, centerColor.G, centerColor.B, _cursorVirtual.X, _cursorVirtual.Y);

            using (Font hexFont = new Font("Consolas", 11f, FontStyle.Bold))
            using (Font subFont = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular))
            using (SolidBrush whiteBrush = new SolidBrush(Color.White))
            using (SolidBrush grayBrush = new SolidBrush(Color.FromArgb(190, 200, 210)))
            using (SolidBrush hintBrush = new SolidBrush(Color.FromArgb(150, 165, 185)))
            {
                g.DrawString(hex, hexFont, whiteBrush, boxX + 52, infoY - 1);
                g.DrawString(rgb, subFont, grayBrush, boxX + 52, infoY + 18);

                if (_toastText != null && DateTime.UtcNow < _toastUntil)
                {
                    using (SolidBrush greenBrush = new SolidBrush(Color.FromArgb(130, 240, 150)))
                    {
                        g.DrawString(_toastText, subFont, greenBrush, boxX + 10, infoY + 42);
                    }
                }
                else
                {
                    g.DrawString("左:前景色 右:背景色 中:调色板 Shift:连取", subFont, hintBrush, boxX + 8, infoY + 42);
                }
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            _screenBitmap.Dispose();
            var handler = PickerClosed;
            if (handler != null) handler(this, EventArgs.Empty);
        }
    }

    internal sealed class HelperAppContext : ApplicationContext
    {
        private readonly string _bridgeDir;
        private readonly string _cmdsDir;
        private readonly string _evtsDir;
        private readonly string _evtFlagFile;
        private readonly string _aliveFile;
        private readonly string _logFile;
        private readonly bool _autoExitWithAseprite;
        private readonly ImeGuard _imeGuard;
        private readonly System.Windows.Forms.Timer _tickTimer;
        private readonly Control _uiInvoker;
        private readonly FileSystemWatcher _cmdWatcher;

        private ScreenColorPickerForm _activePicker;
        private IntPtr _asepriteHwndBeforePick = IntPtr.Zero;
        private Process _trackedAseprite;
        private int _evtSeq = 0;
        private DateTime _lastHeartbeatUtc = DateTime.MinValue;
        private DateTime _lastProcCheckUtc = DateTime.MinValue;
        private DateTime _asepriteMissingSinceUtc = DateTime.MinValue;
        private volatile bool _cmdPending = true;

        public HelperAppContext(string bridgeDir, bool autoExitWithAseprite)
        {
            _bridgeDir = bridgeDir;
            _cmdsDir = Path.Combine(bridgeDir, "cmds");
            _evtsDir = Path.Combine(bridgeDir, "evts");
            _evtFlagFile = Path.Combine(_evtsDir, "has_evt");
            _aliveFile = Path.Combine(bridgeDir, "alive.txt");
            _logFile = Path.Combine(bridgeDir, "helper.log");
            _autoExitWithAseprite = autoExitWithAseprite;

            Directory.CreateDirectory(_cmdsDir);
            Directory.CreateDirectory(_evtsDir);

            _uiInvoker = new Control();
            IntPtr _ = _uiInvoker.Handle;

            _imeGuard = new ImeGuard();
            _imeGuard.OnStatusChanged = state =>
            {
                WriteEvent(string.Format("{{\"event\":\"ime\",\"state\":\"{0}\"}}", state));
            };

            // Initialize timer BEFORE processing commands so Shutdown() can never hit a null timer!
            _tickTimer = new System.Windows.Forms.Timer();
            _tickTimer.Interval = 100;
            _tickTimer.Tick += OnTimerTick;

            // Event-driven FileSystemWatcher for instant (<5ms) command wakeup with zero idle CPU
            _cmdWatcher = new FileSystemWatcher(_cmdsDir, "*.json");
            _cmdWatcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite;
            _cmdWatcher.Created += OnCmdFileEvent;
            _cmdWatcher.Renamed += OnCmdFileEvent;
            _cmdWatcher.EnableRaisingEvents = true;

            // Clear stale leftover quit commands from any previous session
            CleanStaleQuitCommands();

            WriteHeartbeat();
            WriteEvent("{\"event\":\"ready\"}");
            ProcessPendingCommands();
            _tickTimer.Start();
        }

        private void Log(string msg)
        {
            try
            {
                if (File.Exists(_logFile) && new FileInfo(_logFile).Length > 65536)
                    File.Delete(_logFile);
                File.AppendAllText(_logFile, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
            }
        }

        private void CleanStaleQuitCommands()
        {
            try
            {
                foreach (string file in Directory.GetFiles(_cmdsDir, "*.json"))
                {
                    if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalSeconds > 3)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        private void OnCmdFileEvent(object sender, FileSystemEventArgs e)
        {
            _cmdPending = true;
            try
            {
                _uiInvoker.BeginInvoke(new Action(ProcessPendingCommands));
            }
            catch
            {
            }
        }

        private void WriteHeartbeat()
        {
            try
            {
                long unix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                string tmp = _aliveFile + ".tmp";
                File.WriteAllText(tmp, unix.ToString() + ":" + Process.GetCurrentProcess().Id, Encoding.ASCII);
                if (File.Exists(_aliveFile)) File.Delete(_aliveFile);
                File.Move(tmp, _aliveFile);
                _lastHeartbeatUtc = DateTime.UtcNow;
            }
            catch
            {
            }
        }

        private void WriteEvent(string json)
        {
            try
            {
                int seq = Interlocked.Increment(ref _evtSeq);
                string name = string.Format("e_{0:D8}.json", seq);
                string finalPath = Path.Combine(_evtsDir, name);
                string tmpPath = finalPath + ".tmp";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, finalPath);
                // Always touch flag AFTER moving the event file so Lua's remove-then-list is race-free
                File.WriteAllText(_evtFlagFile, "1", Encoding.ASCII);
            }
            catch
            {
            }
        }

        private void ProcessPendingCommands()
        {
            _cmdPending = false;
            string[] files;
            try
            {
                files = Directory.GetFiles(_cmdsDir, "*.json");
            }
            catch
            {
                return;
            }

            if (files.Length == 0) return;
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                string content = null;
                try
                {
                    content = File.ReadAllText(file, Encoding.UTF8);
                    File.Delete(file);
                }
                catch
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(content))
                {
                    HandleCommand(content);
                }
            }
        }

        private bool IsAsepriteStillRunning()
        {
            try
            {
                if (_trackedAseprite != null)
                {
                    if (!_trackedAseprite.HasExited) return true;
                    _trackedAseprite.Dispose();
                    _trackedAseprite = null;
                }
            }
            catch
            {
                _trackedAseprite = null;
            }

            // Only scan once when we don't have a live tracked handle (at most once every 3s!)
            Process[] procs = Process.GetProcessesByName("Aseprite");
            if (procs.Length > 0)
            {
                _trackedAseprite = procs[0];
                for (int i = 1; i < procs.Length; i++) procs[i].Dispose();
                return true;
            }
            return false;
        }

        private void OnTimerTick(object sender, EventArgs e)
        {
            if (_cmdPending)
            {
                ProcessPendingCommands();
            }

            _imeGuard.Tick(_activePicker != null);

            DateTime now = DateTime.UtcNow;
            if ((now - _lastHeartbeatUtc).TotalMilliseconds >= 1500)
            {
                WriteHeartbeat();
            }

            // Check Aseprite process at most once every 3 seconds (O(1) via tracked handle!)
            if (_autoExitWithAseprite && (now - _lastProcCheckUtc).TotalMilliseconds >= 3000)
            {
                _lastProcCheckUtc = now;
                if (IsAsepriteStillRunning())
                {
                    _asepriteMissingSinceUtc = DateTime.MinValue;
                }
                else
                {
                    if (_asepriteMissingSinceUtc == DateTime.MinValue)
                        _asepriteMissingSinceUtc = now;
                    else if ((now - _asepriteMissingSinceUtc).TotalSeconds >= 4)
                        Shutdown();
                }
            }
        }

        private static string ExtractJsonString(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : null;
        }

        private static bool? ExtractJsonBool(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)");
            if (!m.Success) return null;
            return m.Groups[1].Value == "true";
        }

        private void HandleCommand(string json)
        {
            string cmd = ExtractJsonString(json, "cmd");
            if (string.IsNullOrEmpty(cmd)) return;

            switch (cmd)
            {
                case "ping":
                    WriteEvent("{\"event\":\"pong\"}");
                    break;

                case "pick":
                    LaunchScreenPicker();
                    break;

                case "ime_config":
                    bool? enabled = ExtractJsonBool(json, "enabled");
                    if (enabled.HasValue) _imeGuard.Enabled = enabled.Value;

                    string mode = ExtractJsonString(json, "mode");
                    if (mode == "strict" || mode == "smart") _imeGuard.Mode = mode;

                    bool? restore = ExtractJsonBool(json, "restore_on_leave");
                    if (restore.HasValue) _imeGuard.RestoreOnLeave = restore.Value;

                    bool? autoEnter = ExtractJsonBool(json, "auto_enter_esc");
                    if (autoEnter.HasValue) _imeGuard.AutoEnglishOnEnterEsc = autoEnter.Value;

                    if (_imeGuard.Enabled && !_imeGuard.AllowChineseByTool && !_imeGuard.TempAllowChinese)
                    {
                        IntPtr fg = Native.GetForegroundWindow();
                        if (_imeGuard.IsTargetAsepriteMainWindow(fg))
                            _imeGuard.ForceEnglish(fg);
                    }

                    WriteEvent(string.Format(
                        "{{\"event\":\"ime_config_ack\",\"enabled\":{0},\"mode\":\"{1}\"}}",
                        _imeGuard.Enabled ? "true" : "false",
                        _imeGuard.Mode));
                    break;

                case "tool_state":
                    bool? isText = ExtractJsonBool(json, "is_text");
                    if (isText.HasValue) _imeGuard.SetAllowChineseByTool(isText.Value);
                    break;

                case "allow_chinese_once":
                    bool? toggle = ExtractJsonBool(json, "toggle");
                    bool? allow = ExtractJsonBool(json, "allow");
                    bool nextAllow = (toggle.HasValue && toggle.Value)
                        ? !_imeGuard.TempAllowChinese
                        : (!allow.HasValue || allow.Value);
                    _imeGuard.TriggerTempAllowChinese(nextAllow);
                    break;

                case "quit":
                    Shutdown();
                    break;
            }
        }

        private void LaunchScreenPicker()
        {
            try
            {
                if (_activePicker != null)
                {
                    try { _activePicker.Close(); } catch { }
                    _activePicker = null;
                }

                _asepriteHwndBeforePick = Native.GetForegroundWindow();

                Rectangle vs = SystemInformation.VirtualScreen;
                if (vs.Width <= 0 || vs.Height <= 0)
                {
                    Log("LaunchScreenPicker aborted: empty VirtualScreen");
                    return;
                }

                Bitmap bmp = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
                }

                ScreenColorPickerForm picker = new ScreenColorPickerForm(bmp, vs);
                _activePicker = picker;
                picker.ColorPicked += (s, ev) =>
                {
                    string payload = string.Format(
                        "{{\"event\":\"color\",\"r\":{0},\"g\":{1},\"b\":{2},\"target\":\"{3}\",\"continuous\":{4}}}",
                        ev.PickedColor.R, ev.PickedColor.G, ev.PickedColor.B,
                        ev.Target, ev.Continuous ? "true" : "false");
                    WriteEvent(payload);
                };
                picker.PickerClosed += (s, ev) =>
                {
                    if (_activePicker == picker) _activePicker = null;
                    if (_asepriteHwndBeforePick != IntPtr.Zero)
                    {
                        Native.SetForegroundWindow(_asepriteHwndBeforePick);
                    }
                    WriteEvent("{\"event\":\"picker_closed\"}");
                };
                picker.Show();
                Native.ForceForegroundAndTopMost(picker.Handle, vs);
                Log(string.Format("Picker shown: {0}x{1} at ({2},{3})", vs.Width, vs.Height, vs.Left, vs.Top));
            }
            catch (Exception ex)
            {
                _activePicker = null;
                Log("LaunchScreenPicker error: " + ex);
            }
        }

        private void Shutdown()
        {
            if (_tickTimer != null)
            {
                try { _tickTimer.Stop(); } catch { }
            }
            if (_cmdWatcher != null)
            {
                try { _cmdWatcher.EnableRaisingEvents = false; _cmdWatcher.Dispose(); } catch { }
            }
            try { if (_trackedAseprite != null) _trackedAseprite.Dispose(); } catch { }
            if (_activePicker != null)
            {
                try { _activePicker.Close(); } catch { }
                _activePicker = null;
            }
            try { if (File.Exists(_aliveFile)) File.Delete(_aliveFile); } catch { }
            ExitThread();
        }
    }

    internal static class Program
    {
        private static Mutex _singleInstanceMutex;

        [STAThread]
        private static void Main(string[] args)
        {
            Native.EnablePerMonitorDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => { };

            string bridgeDir = Path.Combine(Path.GetTempPath(), "AsepritePowerBridge");
            bool autoExit = true;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--bridge-dir" && i + 1 < args.Length)
                    bridgeDir = args[++i];
                else if (args[i] == "--no-auto-exit")
                    autoExit = false;
            }

            string mutexName = "Local\\AsepritePowerBridgeHelper_" + Math.Abs(bridgeDir.ToLowerInvariant().GetHashCode());
            bool createdNew;
            _singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
            if (!createdNew)
            {
                return;
            }

            try
            {
                using (var ctx = new HelperAppContext(bridgeDir, autoExit))
                {
                    Application.Run(ctx);
                }
            }
            finally
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                _singleInstanceMutex.Dispose();
            }
        }
    }
}
