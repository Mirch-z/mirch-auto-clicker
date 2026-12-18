using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

class ScrollUp : Form {
    // ---------------- Win32 ----------------
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }
    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION {
        [FieldOffset(0)] public MOUSEINPUT mi;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT {
        public uint type;
        public INPUTUNION u;
    }
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW")]
    static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateClock(IntPtr attr, IntPtr name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, ref long due, int period, IntPtr callback, IntPtr arg, bool resume);

    // ---------------- 常量 ----------------
    const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004;
    const uint RIGHTDOWN = 0x0008, RIGHTUP = 0x0010;
    const uint MIDDLEDOWN = 0x0020, MIDDLEUP = 0x0040;
    const uint WHEEL = 0x0800;
    const int WM_HOTKEY = 0x0312;
    const uint MOD_NOREPEAT = 0x4000;
    const int HOTKEY_STOP = 1, HOTKEY_TOGGLE = 2, HOTKEY_PICK = 3;

    static readonly string[] ModeNames = { "滚轮上滚", "滚轮下滚", "左键连点", "右键点击", "中键点击", "左键双击" };
    static readonly string[] DelayPresets = { "0.0001s", "0.0002s", "0.0005s", "0.001s", "0.002s", "0.005s", "0.01s", "0.02s", "0.05s", "0.1s", "0.2s", "0.5s", "1s", "2s", "5s", "10s", "30s", "60s" };

    // ---------------- 控件 ----------------
    readonly ComboBox mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly NumericUpDown count = new NumericUpDown { Minimum = 0, Maximum = 1000000, Value = 100 };
    readonly ComboBox delay = new ComboBox { MaxDropDownItems = 14 };
    readonly NumericUpDown jitter = new NumericUpDown { Minimum = 0, Maximum = 50, Value = 0 };
    readonly NumericUpDown runSeconds = new NumericUpDown { Minimum = 0, Maximum = 3600, Value = 0 };
    readonly NumericUpDown countdown = new NumericUpDown { Minimum = 0, Maximum = 10, Value = 3 };
    readonly CheckBox fixedPos = new CheckBox { Text = "固定坐标" };
    readonly NumericUpDown posX = new NumericUpDown { Minimum = 0, Maximum = 99999, Value = 0 };
    readonly NumericUpDown posY = new NumericUpDown { Minimum = 0, Maximum = 99999, Value = 0 };
    readonly Button pickPos = new Button { Text = "取当前" };
    readonly Button toggle = new Button { Text = "开始上滚" };
    readonly Button btnHotkeys = new Button { Text = "热键设置…" };
    readonly CheckBox holdChk = new CheckBox { Text = "按住热键才连点" };
    readonly Label hint = new Label();
    readonly Label status = new Label { Text = "准备就绪" };
    readonly Timer timer = new Timer();
    readonly Timer watcher = new Timer();
    readonly Timer pickTimer = new Timer();
    int pickCountdown;
    readonly NotifyIcon tray = new NotifyIcon();

    // 热键（可自定义）与按住模式
    uint hkPickMods = 0, hkPickVk = 0x76;
    uint hkStopMods = 0, hkStopVk = 0x77;
    uint hkToggleMods = 0, hkToggleVk = 0x78;
    bool holdEnabled;
    bool holdRun;
    Icon iconIdle;
    Icon iconRunning;

    // ---------------- 状态 ----------------
    long period = 1000000;
    ManualResetEvent stop;
    long sent;
    int remainingSeconds;
    bool mouseOverWindow;
    Action<uint, int> emit;

    // 运行时缓存（启动时从控件读取，避免跨线程访问控件）
    uint[] seqFlags = new uint[0];
    int[] seqData = new int[0];
    int limitCount;
    long limitSeconds;
    int jitterPct;
    bool useFixed;
    int fx, fy;
    bool clickMode;
    string verb = "上滚";
    Stopwatch runClock;
    long lastUi;
    readonly Random rnd = new Random();

    bool Running { get { return timer.Enabled || stop != null; } }

    // ---------------- 构造 ----------------
    ScrollUp() {
        Text = "Mirch鼠标连点器";
        try {
            Icon ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (ic != null) Icon = ic;
        } catch { }
        try {
            Font f = new Font("Microsoft YaHei UI", 10f);
            if (f.Name == "Microsoft YaHei UI") Font = f;
            else Font = SystemFonts.MessageBoxFont;
        } catch { Font = SystemFonts.MessageBoxFont; }

        AutoScaleMode = AutoScaleMode.Font;
        AutoScaleDimensions = new SizeF(8, 20);
        ClientSize = new Size(420, 476);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        emit = SendMouse;

        // 操作模式
        Place(new Label { Text = "操作模式" }, 20, 20, 190, 28);
        mode.Items.AddRange(ModeNames);
        mode.SelectedIndex = 0;
        Place(mode, 218, 18, 182, 30);

        // 执行次数
        Place(new Label { Text = "执行次数（0 为不限）" }, 20, 62, 190, 28);
        Place(count, 218, 60, 182, 30);

        // 间隔
        Place(new Label { Text = "间隔（秒，可输入）" }, 20, 104, 190, 28);
        delay.Items.AddRange(DelayPresets);
        delay.SelectedItem = "0.1s";
        Place(delay, 218, 102, 182, 30);

        // 随机抖动
        Place(new Label { Text = "随机抖动 ±（%）" }, 20, 146, 190, 28);
        Place(jitter, 218, 144, 182, 30);

        // 运行时长
        Place(new Label { Text = "运行时长（秒，0 为不限）" }, 20, 188, 190, 28);
        Place(runSeconds, 218, 186, 182, 30);

        // 倒计时
        Place(new Label { Text = "开始前倒计时（秒）" }, 20, 230, 190, 28);
        Place(countdown, 218, 228, 182, 30);

        // 固定坐标
        Place(fixedPos, 20, 272, 96, 26);
        Place(new Label { Text = "X" }, 122, 272, 18, 26);
        Place(posX, 142, 269, 76, 30);
        Place(new Label { Text = "Y" }, 226, 272, 18, 26);
        Place(posY, 246, 269, 76, 30);
        Place(pickPos, 328, 269, 72, 30);

        // 按住模式 + 热键设置
        Place(holdChk, 20, 312, 170, 26);
        Place(btnHotkeys, 296, 309, 104, 30);

        // 提示
        Place(hint, 20, 346, 380, 24);

        // 开始按钮
        Place(toggle, 20, 376, 380, 42);

        // 状态
        Place(status, 20, 428, 380, 28);

        mode.SelectedIndexChanged += delegate {
            if (!Running) {
                toggle.Text = StartText();
                status.Text = "准备就绪";
            }
        };

        pickPos.Click += delegate {
            if (Running) return;
            pickCountdown = countdown.Value > 0 ? (int)countdown.Value : 3;
            pickPos.Enabled = false;
            status.Text = pickCountdown + " 秒后记录鼠标位置";
            pickTimer.Interval = 1000;
            pickTimer.Start();
        };

        pickTimer.Tick += delegate {
            pickCountdown--;
            if (pickCountdown > 0) {
                status.Text = pickCountdown + " 秒后记录鼠标位置";
                return;
            }
            pickTimer.Stop();
            pickPos.Enabled = true;
            RecordPos();
        };

        toggle.Click += delegate { ToggleRun(); };
        timer.Tick += delegate { Step(); };

        holdChk.CheckedChanged += delegate { holdEnabled = holdChk.Checked; };

        btnHotkeys.Click += delegate {
            if (Running) return;
            uint[] m = new uint[] { hkPickMods, hkStopMods, hkToggleMods };
            uint[] v = new uint[] { hkPickVk, hkStopVk, hkToggleVk };
            using (HotkeyDialog dlg = new HotkeyDialog(m, v)) {
                if (dlg.ShowDialog(this) == DialogResult.OK) {
                    hkPickMods = dlg.Mods[0]; hkPickVk = dlg.Vks[0];
                    hkStopMods = dlg.Mods[1]; hkStopVk = dlg.Vks[1];
                    hkToggleMods = dlg.Mods[2]; hkToggleVk = dlg.Vks[2];
                    RegisterHotkeys();
                    UpdateHint();
                }
            }
        };

        watcher.Interval = 30;
        watcher.Tick += delegate {
            mouseOverWindow = Visible && WindowState != FormWindowState.Minimized && Bounds.Contains(Cursor.Position);
            if (holdEnabled) {
                bool down = IsHotkeyDown(hkToggleMods, hkToggleVk);
                if (down && !Running) StartRun(true);
                else if (!down && holdRun && Running) Finish("已松开");
            }
        };
        watcher.Start();

        // 托盘
        iconIdle = Icon != null ? Icon : SystemIcons.Application;
        iconRunning = MakeRunningIcon(iconIdle);
        tray.Icon = iconIdle;
        tray.Text = "Mirch鼠标连点器";
        tray.Visible = true;
        tray.DoubleClick += delegate { ShowFromTray(); };
        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("显示窗口", null, delegate { ShowFromTray(); });
        menu.Items.Add("开始 / 停止", null, delegate { ToggleRun(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, delegate { Close(); });
        tray.ContextMenuStrip = menu;

        Resize += delegate {
            if (WindowState == FormWindowState.Minimized) {
                Hide();
                try { tray.ShowBalloonTip(1200, "Mirch鼠标连点器", "已最小化到托盘，双击图标恢复", ToolTipIcon.Info); } catch { }
            }
        };

        FormClosing += delegate {
            SaveSettings();
            if (Running) Finish("已停止");
            tray.Visible = false;
        };
        FormClosed += delegate {
            timer.Dispose();
            watcher.Stop();
            watcher.Dispose();
            pickTimer.Dispose();
            tray.Dispose();
        };

        LoadSettings();
        toggle.Text = StartText();
        UpdateHint();
    }

    void Place(Control c, int x, int y, int w, int h) {
        c.SetBounds(x, y, w, h);
        Controls.Add(c);
    }

    void ShowFromTray() {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void RecordPos() {
        Point p = Cursor.Position;
        posX.Value = Clamp(p.X, posX.Minimum, posX.Maximum);
        posY.Value = Clamp(p.Y, posY.Minimum, posY.Maximum);
        fixedPos.Checked = true;
        status.Text = "已记录坐标 " + (int)posX.Value + ", " + (int)posY.Value;
    }

    // ---------------- 热键 ----------------
    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        RegisterHotkeys();
    }

    void RegisterHotkeys() {
        if (!IsHandleCreated) return;
        UnregisterHotKey(Handle, HOTKEY_STOP);
        UnregisterHotKey(Handle, HOTKEY_TOGGLE);
        UnregisterHotKey(Handle, HOTKEY_PICK);
        if (!RegisterHotKey(Handle, HOTKEY_STOP, hkStopMods | MOD_NOREPEAT, hkStopVk)) status.Text = FormatHotkey(hkStopMods, hkStopVk) + " 注册失败，可能被其他程序占用";
        else if (!RegisterHotKey(Handle, HOTKEY_TOGGLE, hkToggleMods | MOD_NOREPEAT, hkToggleVk)) status.Text = FormatHotkey(hkToggleMods, hkToggleVk) + " 注册失败，可能被其他程序占用";
        else if (!RegisterHotKey(Handle, HOTKEY_PICK, hkPickMods | MOD_NOREPEAT, hkPickVk)) status.Text = FormatHotkey(hkPickMods, hkPickVk) + " 注册失败，可能被其他程序占用";
    }

    void UpdateHint() {
        hint.Text = FormatHotkey(hkPickMods, hkPickVk) + " 取坐标 · " + FormatHotkey(hkStopMods, hkStopVk) + " 停止 · " + FormatHotkey(hkToggleMods, hkToggleVk) + " 开始/停止";
    }

    static bool IsHotkeyDown(uint mods, uint vk) {
        if ((GetAsyncKeyState((int)vk) & 0x8000) == 0) return false;
        if ((mods & 0x2) != 0 && (GetAsyncKeyState(0x11) & 0x8000) == 0) return false;
        if ((mods & 0x1) != 0 && (GetAsyncKeyState(0x12) & 0x8000) == 0) return false;
        if ((mods & 0x4) != 0 && (GetAsyncKeyState(0x10) & 0x8000) == 0) return false;
        return true;
    }

    public static string KeyName(uint vk) {
        if (vk >= 0x70 && vk <= 0x7B) return "F" + (vk - 0x6F);
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        switch (vk) {
            case 0x20: return "Space";
            case 0x2D: return "Insert";
            case 0x2E: return "Delete";
            case 0x24: return "Home";
            case 0x23: return "End";
            case 0x21: return "PgUp";
            case 0x22: return "PgDn";
            case 0x13: return "Pause";
            case 0x91: return "ScrollLock";
        }
        return null;
    }

    static bool KeyCode(string name, out uint vk) {
        vk = 0;
        if (name.Length == 1) {
            char c = name[0];
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) { vk = (uint)c; return true; }
            return false;
        }
        if (name.Length >= 2 && name[0] == 'F') {
            int n;
            if (int.TryParse(name.Substring(1), out n) && n >= 1 && n <= 12) { vk = (uint)(0x6F + n); return true; }
        }
        switch (name) {
            case "SPACE": vk = 0x20; return true;
            case "INSERT": vk = 0x2D; return true;
            case "DELETE": vk = 0x2E; return true;
            case "HOME": vk = 0x24; return true;
            case "END": vk = 0x23; return true;
            case "PGUP": vk = 0x21; return true;
            case "PGDN": vk = 0x22; return true;
            case "PAUSE": vk = 0x13; return true;
            case "SCROLLLOCK": vk = 0x91; return true;
        }
        return false;
    }

    public static string FormatHotkey(uint mods, uint vk) {
        string k = KeyName(vk);
        if (k == null) return "?";
        string s = "";
        if ((mods & 0x2) != 0) s += "Ctrl+";
        if ((mods & 0x1) != 0) s += "Alt+";
        if ((mods & 0x4) != 0) s += "Shift+";
        if ((mods & 0x8) != 0) s += "Win+";
        return s + k;
    }

    static bool ParseHotkey(string s, out uint mods, out uint vk) {
        mods = 0; vk = 0;
        if (s == null) return false;
        string[] parts = s.Split('+');
        for (int i = 0; i < parts.Length; i++) {
            string p = parts[i].Trim().ToUpperInvariant();
            if (p.Length == 0) return false;
            if (i < parts.Length - 1) {
                if (p == "CTRL" || p == "CONTROL") mods |= 0x2;
                else if (p == "ALT") mods |= 0x1;
                else if (p == "SHIFT") mods |= 0x4;
                else if (p == "WIN") mods |= 0x8;
                else return false;
            } else {
                uint k;
                if (!KeyCode(p, out k)) return false;
                vk = k;
            }
        }
        return vk != 0;
    }

    protected override void OnHandleDestroyed(EventArgs e) {
        if (IsHandleCreated) {
            UnregisterHotKey(Handle, HOTKEY_STOP);
            UnregisterHotKey(Handle, HOTKEY_TOGGLE);
            UnregisterHotKey(Handle, HOTKEY_PICK);
        }
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == WM_HOTKEY) {
            int id = m.WParam.ToInt32();
            if (id == HOTKEY_STOP) {
                if (Running) Finish("已停止");
            } else if (id == HOTKEY_TOGGLE) {
                if (!holdEnabled) ToggleRun();
            } else if (id == HOTKEY_PICK) {
                if (!Running) RecordPos();
            }
        }
        base.WndProc(ref m);
    }

    // ---------------- 间隔解析 ----------------
    bool ReadPeriod() {
        string s = delay.Text.Trim();
        if (s.EndsWith("s", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 1).Trim();
        decimal seconds;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (!decimal.TryParse(s, System.Globalization.NumberStyles.AllowDecimalPoint, culture, out seconds)
            || seconds < 0.0001m || seconds > 60m || decimal.Round(seconds, 4) != seconds) return false;
        period = (long)(seconds * TimeSpan.TicksPerSecond);
        delay.Text = seconds.ToString("0.####", culture) + "s";
        return true;
    }

    static string VerbFor(int idx) {
        switch (idx) {
            case 0: return "上滚";
            case 1: return "下滚";
            case 2: return "连点";
            case 3: return "右键";
            case 4: return "中键";
            default: return "双击";
        }
    }

    string StartText() { return "开始" + VerbFor(mode.SelectedIndex); }

    // ---------------- 启动 / 停止 ----------------
    void ToggleRun() {
        if (Running) Finish("已停止");
        else StartRun(false);
    }

    void SetInputsEnabled(bool on) {
        mode.Enabled = count.Enabled = delay.Enabled = jitter.Enabled = on;
        runSeconds.Enabled = countdown.Enabled = fixedPos.Enabled = on;
        posX.Enabled = posY.Enabled = pickPos.Enabled = on;
        holdChk.Enabled = btnHotkeys.Enabled = on;
    }

    void StartRun(bool viaHold) {
        if (Running) return;
        if (pickTimer.Enabled) { pickTimer.Stop(); pickPos.Enabled = true; }
        if (!ReadPeriod()) {
            status.Text = "请输入 0.0001 到 60 秒，最多 4 位小数。";
            delay.Focus();
            return;
        }
        CacheSettings();
        sent = 0;
        holdRun = viaHold;
        SetInputsEnabled(false);
        toggle.Text = "停止（" + FormatHotkey(hkStopMods, hkStopVk) + "）";
        if (!viaHold && countdown.Value > 0) {
            remainingSeconds = (int)countdown.Value;
            status.Text = remainingSeconds + " 秒后开始";
            timer.Interval = 1000;
            timer.Start();
        } else {
            StartEmitting();
        }
    }

    void CacheSettings() {
        jitterPct = (int)jitter.Value;
        limitCount = (int)count.Value;
        limitSeconds = (long)runSeconds.Value;
        useFixed = fixedPos.Checked;
        fx = (int)posX.Value;
        fy = (int)posY.Value;
        clickMode = mode.SelectedIndex >= 2;
        verb = VerbFor(mode.SelectedIndex);
        BuildSequence(mode.SelectedIndex);
    }

    void BuildSequence(int idx) {
        switch (idx) {
            case 0: seqFlags = new uint[] { WHEEL }; seqData = new int[] { 120 }; break;
            case 1: seqFlags = new uint[] { WHEEL }; seqData = new int[] { -120 }; break;
            case 2: seqFlags = new uint[] { LEFTDOWN, LEFTUP }; seqData = new int[] { 0, 0 }; break;
            case 3: seqFlags = new uint[] { RIGHTDOWN, RIGHTUP }; seqData = new int[] { 0, 0 }; break;
            case 4: seqFlags = new uint[] { MIDDLEDOWN, MIDDLEUP }; seqData = new int[] { 0, 0 }; break;
            default: seqFlags = new uint[] { LEFTDOWN, LEFTUP, LEFTDOWN, LEFTUP }; seqData = new int[] { 0, 0, 0, 0 }; break;
        }
    }

    void Step() {
        if (remainingSeconds > 0) {
            remainingSeconds--;
            if (remainingSeconds > 0) {
                status.Text = remainingSeconds + " 秒后开始";
                return;
            }
            StartEmitting();
            return;
        }
        EmitOnce();
    }

    void StartEmitting() {
        timer.Stop();
        runClock = Stopwatch.StartNew();
        lastUi = 0;
        SetTrayState(true);
        ManualResetEvent signal = stop = new ManualResetEvent(false);
        Task.Factory.StartNew(delegate { RunFast(signal, period); },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    void RunFast(ManualResetEvent signal, long baseInterval) {
        using (signal)
        using (AutoResetEvent tick = new AutoResetEvent(false)) {
            try {
                var handle = CreateClock(IntPtr.Zero, IntPtr.Zero, 2, 0x100002);
                if (handle.IsInvalid) handle = CreateClock(IntPtr.Zero, IntPtr.Zero, 0, 0x100002);
                tick.SafeWaitHandle = handle;
                WaitHandle[] waits = new WaitHandle[] { signal, tick };
                Stopwatch clock = Stopwatch.StartNew();
                long next = NextInterval(baseInterval);
                while (!signal.WaitOne(0)) {
                    long now = clock.Elapsed.Ticks;
                    if (now < next) {
                        long wait = next - now;
                        if (wait < 20000) {
                            while (clock.Elapsed.Ticks < next && !signal.WaitOne(0)) Thread.SpinWait(12);
                        } else {
                            long due = now - next;
                            if (!handle.IsInvalid && SetWaitableTimer(handle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) {
                                if (WaitHandle.WaitAny(waits) == 0) break;
                            } else if (signal.WaitOne((int)Math.Ceiling(wait / 10000.0))) break;
                        }
                    }
                    if (signal.WaitOne(0)) break;
                    EmitOnce();
                    next = Math.Max(next + NextInterval(baseInterval), clock.Elapsed.Ticks + baseInterval / 2);
                }
            } catch (InvalidOperationException) {
                // 窗口已关闭
            } catch (Exception ex) {
                Finish("出错：" + ex.Message);
            }
        }
    }

    long NextInterval(long baseInterval) {
        if (jitterPct <= 0) return baseInterval;
        double factor = 1.0 + (rnd.NextDouble() * 2.0 - 1.0) * jitterPct / 100.0;
        return (long)(baseInterval * factor);
    }

    void EmitOnce() {
        if (clickMode && mouseOverWindow) { Finish("鼠标位于工具窗口，已停止"); return; }
        if (useFixed) SetCursorPos(fx, fy);
        for (int i = 0; i < seqFlags.Length; i++) emit(seqFlags[i], seqData[i]);
        sent++;
        if (limitSeconds > 0 && runClock != null && runClock.Elapsed.TotalSeconds >= limitSeconds) {
            Finish("已运行 " + limitSeconds + " 秒");
            return;
        }
        if (limitCount > 0 && sent >= limitCount) {
            Finish("已完成");
            return;
        }
        UpdateStatus();
    }

    void UpdateStatus() {
        long now = Stopwatch.GetTimestamp();
        if (now - lastUi < Stopwatch.Frequency / 10) return;
        lastUi = now;
        string text = "已" + verb + " " + sent + " 次";
        if (InvokeRequired) {
            try { BeginInvoke((Action)delegate { if (Running) status.Text = text; }); } catch { }
        } else if (Running) status.Text = text;
    }

    void Finish(string reason) {
        ManualResetEvent s = stop;
        if (s != null) { try { s.Set(); } catch { } }
        if (InvokeRequired) {
            try { BeginInvoke((Action)delegate { FinishCore(reason); }); } catch { }
            return;
        }
        FinishCore(reason);
    }

    void FinishCore(string reason) {
        stop = null;
        holdRun = false;
        timer.Stop();
        SetTrayState(false);
        SetInputsEnabled(true);
        toggle.Text = StartText();
        status.Text = reason + "，共" + verb + " " + sent + " 次";
    }

    void SetTrayState(bool running) {
        try {
            tray.Icon = running ? iconRunning : iconIdle;
            tray.Text = running ? "Mirch鼠标连点器 - 运行中" : "Mirch鼠标连点器";
        } catch { }
    }

    static Icon MakeRunningIcon(Icon baseIcon) {
        try {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                if (baseIcon != null) {
                    using (Icon big = new Icon(baseIcon, 32, 32)) {
                        g.DrawIcon(big, new Rectangle(0, 0, 32, 32));
                    }
                }
                using (SolidBrush br = new SolidBrush(Color.FromArgb(0, 200, 80)))
                    g.FillEllipse(br, 17, 17, 15, 15);
                using (Pen p = new Pen(Color.White, 2))
                    g.DrawEllipse(p, 17, 17, 15, 15);
            }
            return Icon.FromHandle(bmp.GetHicon());
        } catch { return baseIcon; }
    }

    static void SendMouse(uint flags, int data) {
        INPUT inp = new INPUT();
        inp.type = 0;
        inp.u.mi.dx = 0;
        inp.u.mi.dy = 0;
        inp.u.mi.mouseData = (uint)data;
        inp.u.mi.dwFlags = flags;
        inp.u.mi.time = 0;
        inp.u.mi.dwExtraInfo = IntPtr.Zero;
        SendInput(1, ref inp, Marshal.SizeOf(typeof(INPUT)));
    }

    // ---------------- 设置持久化 ----------------
    static decimal Clamp(decimal v, decimal min, decimal max) {
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }

    static string SettingsFile() {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MirchMouseTool", "settings.ini");
    }

    void LoadSettings() {
        try {
            string p = SettingsFile();
            if (!File.Exists(p)) return;
            foreach (string raw in File.ReadAllLines(p)) {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                decimal num;
                int mi;
                switch (k) {
                    case "mode":
                        if (int.TryParse(v, out mi) && mi >= 0 && mi < ModeNames.Length) mode.SelectedIndex = mi;
                        break;
                    case "count":
                        if (decimal.TryParse(v, out num)) count.Value = Clamp(num, count.Minimum, count.Maximum);
                        break;
                    case "delay":
                        if (v.Length > 0) delay.Text = v;
                        break;
                    case "jitter":
                        if (decimal.TryParse(v, out num)) jitter.Value = Clamp(num, jitter.Minimum, jitter.Maximum);
                        break;
                    case "runSeconds":
                        if (decimal.TryParse(v, out num)) runSeconds.Value = Clamp(num, runSeconds.Minimum, runSeconds.Maximum);
                        break;
                    case "countdown":
                        if (decimal.TryParse(v, out num)) countdown.Value = Clamp(num, countdown.Minimum, countdown.Maximum);
                        break;
                    case "fixed":
                        fixedPos.Checked = v == "1";
                        break;
                    case "posX":
                        if (decimal.TryParse(v, out num)) posX.Value = Clamp(num, posX.Minimum, posX.Maximum);
                        break;
                    case "posY":
                        if (decimal.TryParse(v, out num)) posY.Value = Clamp(num, posY.Minimum, posY.Maximum);
                        break;
                    case "hold":
                        holdChk.Checked = v == "1";
                        break;
                    case "hkPick": {
                        uint hm, hv;
                        if (ParseHotkey(v, out hm, out hv)) { hkPickMods = hm; hkPickVk = hv; }
                        break;
                    }
                    case "hkStop": {
                        uint hm, hv;
                        if (ParseHotkey(v, out hm, out hv)) { hkStopMods = hm; hkStopVk = hv; }
                        break;
                    }
                    case "hkToggle": {
                        uint hm, hv;
                        if (ParseHotkey(v, out hm, out hv)) { hkToggleMods = hm; hkToggleVk = hv; }
                        break;
                    }
                }
            }
        } catch { }
    }

    void SaveSettings() {
        try {
            string p = SettingsFile();
            string dir = Path.GetDirectoryName(p);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            List<string> lines = new List<string>();
            lines.Add("mode=" + mode.SelectedIndex);
            lines.Add("count=" + (int)count.Value);
            lines.Add("delay=" + delay.Text);
            lines.Add("jitter=" + (int)jitter.Value);
            lines.Add("runSeconds=" + (int)runSeconds.Value);
            lines.Add("countdown=" + (int)countdown.Value);
            lines.Add("fixed=" + (fixedPos.Checked ? "1" : "0"));
            lines.Add("posX=" + (int)posX.Value);
            lines.Add("posY=" + (int)posY.Value);
            lines.Add("hold=" + (holdChk.Checked ? "1" : "0"));
            lines.Add("hkPick=" + FormatHotkey(hkPickMods, hkPickVk));
            lines.Add("hkStop=" + FormatHotkey(hkStopMods, hkStopVk));
            lines.Add("hkToggle=" + FormatHotkey(hkToggleMods, hkToggleVk));
            File.WriteAllLines(p, lines.ToArray());
        } catch { }
    }

    // ---------------- 自测 ----------------
    static int RunTests(ScrollUp form) {
        int events = 0;
        form.emit = delegate(uint flags, int data) { events++; };
        IntPtr hwnd = form.Handle; // 先创建窗口句柄，BeginInvoke 才能工作

        // 1. 间隔解析
        foreach (string bad in new string[] { "0", "0.00001s", "61s", "abc", "0.01ms", "", "-1s" }) {
            form.delay.Text = bad;
            if (form.ReadPeriod()) return 6;
        }
        foreach (string preset in DelayPresets) {
            form.delay.Text = preset;
            if (!form.ReadPeriod()) return 7;
        }
        form.delay.Text = "0.01s";
        if (!form.ReadPeriod() || form.period != 100000) return 8;

        // 2. 模式序列
        for (int i = 0; i < ModeNames.Length; i++) {
            form.mode.SelectedIndex = i;
            form.CacheSettings();
            if (form.seqFlags.Length == 0) return 10;
        }

        // 3. 次数上限
        form.mode.SelectedIndex = 2;
        form.count.Value = 7;
        form.runSeconds.Value = 0;
        form.fixedPos.Checked = false;
        form.jitter.Value = 0;
        form.delay.Text = "0.1s";
        if (!form.ReadPeriod()) return 12;
        form.CacheSettings();
        form.sent = 0;
        events = 0;
        form.stop = new ManualResetEvent(false);
        for (int i = 0; i < 100 && form.Running; i++) form.EmitOnce();
        if (form.sent != 7) return 4;
        if (form.Running) return 4;
        if (events != 14) return 4;

        // 4. 抖动范围
        form.jitter.Value = 10;
        form.CacheSettings();
        for (int i = 0; i < 2000; i++) {
            long v = form.NextInterval(1000000);
            if (v < 900000 || v > 1100000) return 11;
        }
        form.jitter.Value = 0;

        // 5. 高速循环
        form.mode.SelectedIndex = 0;
        form.count.Value = 200;
        form.runSeconds.Value = 0;
        form.delay.Text = "0.001s";
        if (!form.ReadPeriod()) return 12;
        form.CacheSettings();
        form.sent = 0;
        events = 0;
        Stopwatch sw = Stopwatch.StartNew();
        form.StartEmitting();
        while (form.Running && sw.ElapsedMilliseconds < 10000) {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        if (form.Running) return 13;
        if (form.sent != 200) return 14;
        if (events != 200) return 14;

        // 6. F8 热键停止
        form.mode.SelectedIndex = 0;
        form.count.Value = 0;
        form.delay.Text = "0.01s";
        if (!form.ReadPeriod()) return 12;
        form.CacheSettings();
        form.sent = 0;
        form.StartEmitting();
        Thread.Sleep(80);
        Application.DoEvents();
        Message msg = Message.Create(hwnd, WM_HOTKEY, (IntPtr)HOTKEY_STOP, IntPtr.Zero);
        form.WndProc(ref msg);
        for (int i = 0; i < 50 && form.Running; i++) {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (form.Running) return 15;

        // 7. 热键解析
        uint hm, hv;
        if (!ParseHotkey("F7", out hm, out hv) || hm != 0 || hv != 0x76) return 16;
        if (!ParseHotkey("Ctrl+Shift+F9", out hm, out hv) || hm != 6 || hv != 0x78) return 16;
        if (ParseHotkey("Ctrl+Nope", out hm, out hv)) return 16;
        if (ParseHotkey("", out hm, out hv)) return 16;
        if (FormatHotkey(6, 0x78) != "Ctrl+Shift+F9") return 16;

        return 0;
    }

    [STAThread] static int Main(string[] args) {
        bool created;
        using (Mutex mutex = new Mutex(true, "MirchMouseTool_SingleInstance", out created)) {
            if (!created) {
                MessageBox.Show("程序已经在运行了。", "Mirch鼠标连点器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            Application.EnableVisualStyles();
            using (ScrollUp form = new ScrollUp()) {
                if (args.Length == 1 && args[0] == "--test") return RunTests(form);
                Application.Run(form);
            }
            return 0;
        }
    }
}

class HotkeyDialog : Form {
    readonly Button[] buttons = new Button[3];
    readonly uint[] mods = new uint[3];
    readonly uint[] vks = new uint[3];
    int capturing = -1;

    public uint[] Mods { get { return mods; } }
    public uint[] Vks { get { return vks; } }

    public HotkeyDialog(uint[] m, uint[] v) {
        Text = "热键设置";
        Font = SystemFonts.MessageBoxFont;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(380, 220);
        KeyPreview = true;
        string[] names = { "记录坐标", "停止", "开始 / 停止" };
        for (int i = 0; i < 3; i++) {
            mods[i] = m[i];
            vks[i] = v[i];
            Label lb = new Label();
            lb.Text = names[i];
            lb.SetBounds(20, 22 + i * 42, 120, 26);
            Controls.Add(lb);
            Button b = new Button();
            b.SetBounds(150, 18 + i * 42, 210, 32);
            b.Text = ScrollUp.FormatHotkey(mods[i], vks[i]);
            int idx = i;
            b.Click += delegate {
                capturing = idx;
                b.Text = "请按下新热键…";
            };
            Controls.Add(b);
            buttons[i] = b;
        }
        Button ok = new Button();
        ok.Text = "确定";
        ok.SetBounds(150, 168, 100, 32);
        ok.DialogResult = DialogResult.OK;
        Controls.Add(ok);
        Button cancel = new Button();
        cancel.Text = "取消";
        cancel.SetBounds(260, 168, 100, 32);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);

        KeyDown += delegate(object s, KeyEventArgs e) {
            if (capturing < 0) return;
            int vk = e.KeyValue;
            if (vk == 16 || vk == 17 || vk == 18 || vk == 91 || vk == 92) return;
            if (vk == 27) {
                buttons[capturing].Text = ScrollUp.FormatHotkey(mods[capturing], vks[capturing]);
                capturing = -1;
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            uint md = 0;
            if ((Control.ModifierKeys & Keys.Control) == Keys.Control) md |= 0x2;
            if ((Control.ModifierKeys & Keys.Alt) == Keys.Alt) md |= 0x1;
            if ((Control.ModifierKeys & Keys.Shift) == Keys.Shift) md |= 0x4;
            mods[capturing] = md;
            vks[capturing] = (uint)vk;
            buttons[capturing].Text = ScrollUp.FormatHotkey(md, (uint)vk);
            capturing = -1;
            e.Handled = true;
            e.SuppressKeyPress = true;
        };
    }
}
