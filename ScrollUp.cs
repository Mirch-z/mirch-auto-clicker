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
    readonly Label status = new Label { Text = "准备就绪" };
    readonly Timer timer = new Timer();
    readonly Timer watcher = new Timer();
    readonly Timer pickTimer = new Timer();
    int pickCountdown;
    readonly NotifyIcon tray = new NotifyIcon();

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
        ClientSize = new Size(420, 452);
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

        // 提示
        Place(new Label { Text = "F7 记录鼠标坐标 · F8 停止 · F9 开始/停止" }, 20, 314, 384, 26);

        // 开始按钮
        Place(toggle, 20, 348, 380, 42);

        // 状态
        Place(status, 20, 402, 380, 28);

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

        watcher.Interval = 100;
        watcher.Tick += delegate {
            mouseOverWindow = Visible && WindowState != FormWindowState.Minimized && Bounds.Contains(Cursor.Position);
        };
        watcher.Start();

        // 托盘
        tray.Icon = Icon != null ? Icon : SystemIcons.Application;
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
        if (!RegisterHotKey(Handle, HOTKEY_STOP, MOD_NOREPEAT, 0x77)) status.Text = "F8 注册失败，可能被其他程序占用";
        if (!RegisterHotKey(Handle, HOTKEY_TOGGLE, MOD_NOREPEAT, 0x78)) status.Text = "F9 注册失败，可能被其他程序占用";
        if (!RegisterHotKey(Handle, HOTKEY_PICK, MOD_NOREPEAT, 0x76)) status.Text = "F7 注册失败，可能被其他程序占用";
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
                ToggleRun();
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
        else StartRun();
    }

    void SetInputsEnabled(bool on) {
        mode.Enabled = count.Enabled = delay.Enabled = jitter.Enabled = on;
        runSeconds.Enabled = countdown.Enabled = fixedPos.Enabled = on;
        posX.Enabled = posY.Enabled = pickPos.Enabled = on;
    }

    void StartRun() {
        if (Running) return;
        if (pickTimer.Enabled) { pickTimer.Stop(); pickPos.Enabled = true; }
        if (!ReadPeriod()) {
            status.Text = "请输入 0.0001 到 60 秒，最多 4 位小数。";
            delay.Focus();
            return;
        }
        CacheSettings();
        sent = 0;
        SetInputsEnabled(false);
        toggle.Text = "停止（F8）";
        if (countdown.Value > 0) {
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
        timer.Stop();
        SetInputsEnabled(true);
        toggle.Text = StartText();
        status.Text = reason + "，共" + verb + " " + sent + " 次";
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
