using System;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;

class ScrollUp : Form {
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd,int id,uint mods,uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,int x,int y,int delta,UIntPtr extra);

    readonly NumericUpDown count = new NumericUpDown { Minimum=0, Maximum=1000000, Value=100 };
    readonly ComboBox delay = new ComboBox { MaxDropDownItems=14 };
    long period=1000000;
    bool ReadPeriod() {
        string s=delay.Text.Trim();
        if(s.EndsWith("s",StringComparison.OrdinalIgnoreCase)) s=s.Substring(0,s.Length-1).Trim();
        decimal seconds;
        var culture=System.Globalization.CultureInfo.InvariantCulture;
        if(!decimal.TryParse(s,System.Globalization.NumberStyles.AllowDecimalPoint,culture,out seconds)
            || seconds<0.0001m || seconds>60m || decimal.Round(seconds,4)!=seconds) return false;
        period=(long)(seconds*TimeSpan.TicksPerSecond);
        delay.Text=seconds.ToString("0.####",culture)+"s";
        return true;
    }
    readonly Button toggle = new Button { Text="开始上滚" };
    readonly Label status = new Label { Text="准备就绪" };
    readonly Timer timer = new Timer();
    [DllImport("kernel32.dll", EntryPoint="CreateWaitableTimerExW")]
    static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateClock(IntPtr attr,IntPtr name,uint flags,uint access);
    [DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(Microsoft.Win32.SafeHandles.SafeWaitHandle handle,ref long due,int period,IntPtr callback,IntPtr arg,bool resume);
    System.Threading.ManualResetEvent stop;
    bool Running { get { return timer.Enabled || stop!=null; } }
    long sent;
    int remainingSeconds;
    readonly ComboBox mode = new ComboBox { DropDownStyle=ComboBoxStyle.DropDownList };
    bool Clicking { get { return mode.SelectedIndex==1; } }
    string Verb { get { return Clicking ? "点击" : "上滚"; } }
    Action<uint,int> emit = (flags,data) => mouse_event(flags,0,0,data,UIntPtr.Zero);

    ScrollUp() {
        Text="Mirch鼠标连点器";
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font=new Font("Microsoft YaHei UI",10);
        AutoScaleMode=AutoScaleMode.Font;
        AutoScaleDimensions=new SizeF(8,20);
        ClientSize=new Size(366,282);
        FormBorderStyle=FormBorderStyle.FixedDialog;
        MaximizeBox=false;
        StartPosition=FormStartPosition.CenterScreen;
        Place(new Label {Text="执行次数（0 为不限）"},20,23,193,30);
        Place(count,218,20,128,30);
        Place(new Label {Text="间隔（秒，可输入）"},20,65,193,30);
        delay.Items.AddRange(new string[]{"0.0001s","0.0002s","0.0005s","0.001s","0.002s","0.005s","0.01s","0.02s","0.05s","0.1s","0.2s","0.5s","1s","2s","5s","10s","30s","60s"});
        delay.SelectedItem="0.1s";
        Place(delay,218,62,128,30);
        Place(new Label {Text="开始后有 3 秒移到目标，按 F8 随时停止。"},20,106,336,30);
        Place(toggle,20,141,326,42);
        Place(status,20,196,330,32);
        foreach(Control c in Controls) c.Top+=44;
        Place(new Label {Text="操作模式"},20,23,193,30);
        mode.Items.AddRange(new string[] {"滚轮上滚","左键连点"});
        mode.SelectedIndexChanged+=delegate {
            toggle.Text=Clicking ? "开始连点" : "开始上滚";
            status.Text="准备就绪";
        };
        mode.SelectedIndex=0;
        Place(mode,218,20,128,30);
        toggle.Click+=delegate {
            if(Running) { Finish("已停止"); return; }
            if(!ReadPeriod()) {
                status.Text="请输入 0.0001 到 60 秒，最多 4 位小数。";
                delay.Focus();
                return;
            }
            if(!RegisterHotKey(Handle,1,0x4000,(uint)Keys.F8)) {
                status.Text="无法注册 F8，请关闭占用快捷键的程序。";
                return;
            }
            mode.Enabled=count.Enabled=delay.Enabled=false;
            sent=0;
            remainingSeconds=3;
            status.Text="3 秒后开始";
            toggle.Text="停止（F8）";
            timer.Interval=1000;
            timer.Start();
        };
        timer.Tick+=delegate { Step(); };
        FormClosed+=delegate { if(Running) Finish("已停止"); timer.Dispose(); };
    }
    void Place(Control c,int x,int y,int w,int h) {
        c.SetBounds(x,y,w,h);
        Controls.Add(c);
    }
    void RunFast(System.Threading.ManualResetEvent signal,long interval) {
        using(signal)
        using(var tick=new System.Threading.AutoResetEvent(false)) {
            try {
                var handle=CreateClock(IntPtr.Zero,IntPtr.Zero,2,0x100002);
                if(handle.IsInvalid) handle=CreateClock(IntPtr.Zero,IntPtr.Zero,0,0x100002);
                tick.SafeWaitHandle=handle;
                var waits=new System.Threading.WaitHandle[]{signal,tick};
                var clock=System.Diagnostics.Stopwatch.StartNew();
                long next=interval;
                while(!signal.WaitOne(0)) {
                    long now=clock.Elapsed.Ticks;
                    if(interval<10000L) {
                        while(clock.Elapsed.Ticks<next) System.Threading.Thread.SpinWait(12);
                    } else if(now<next) {
                        long due=now-next;
                        if(!handle.IsInvalid && SetWaitableTimer(handle,ref due,0,IntPtr.Zero,IntPtr.Zero,false)) {
                            if(System.Threading.WaitHandle.WaitAny(waits)==0) break;
                        } else if(signal.WaitOne((int)Math.Ceiling(-due/10000.0))) break;
                    }
                    next=Math.Max(next+interval,clock.Elapsed.Ticks+interval/2);
                    Invoke((Action)delegate { if(stop==signal) Step(); });
                }
            } catch(InvalidOperationException) {
                // The window was closed while a tick was pending.
            }
        }
    }
    void Step() {
        if(remainingSeconds>0) {
            if(--remainingSeconds>0) {
                status.Text=remainingSeconds+" 秒后开始";
                return;
            }
            long interval=period;
            if(interval<160000 || interval%10000!=0) {
                timer.Stop();
                var signal=stop=new System.Threading.ManualResetEvent(false);
                System.Threading.Tasks.Task.Factory.StartNew(()=>RunFast(signal,interval),
                    System.Threading.CancellationToken.None,System.Threading.Tasks.TaskCreationOptions.LongRunning,
                    System.Threading.Tasks.TaskScheduler.Default);
            } else timer.Interval=(int)(interval/10000);
        }
        if(Clicking) {
            if(Visible && WindowState!=FormWindowState.Minimized && Bounds.Contains(Cursor.Position)) {
                Finish("鼠标位于工具窗口，已停止");
                return;
            }
            emit(0x0002,0);
            emit(0x0004,0);
        } else {
            emit(0x0800,120);
        }
        sent++;
        if(stop==null || sent%Math.Max(1,500000/period)==1 || period>250000) status.Text="已"+Verb+" "+sent+" 次";
        if(count.Value>0 && sent>=count.Value) Finish("已完成");
    }
    void Finish(string reason) {
        timer.Stop();
        if(stop!=null) { stop.Set(); stop=null; }
        if(IsHandleCreated) UnregisterHotKey(Handle,1);
        mode.Enabled=count.Enabled=delay.Enabled=true;
        toggle.Text=Clicking ? "开始连点" : "开始上滚";
        status.Text=reason+"，共"+Verb+" "+sent+" 次";
    }
    protected override void WndProc(ref Message m) {
        if(m.Msg==0x312 && m.WParam.ToInt32()==1 && Running) Finish("已停止");
        base.WndProc(ref m);
    }
    [STAThread] static int Main(string[] args) {
        Application.EnableVisualStyles();
        using(var form=new ScrollUp()) {
            if(args.Length==1 && args[0]=="--test") {
                int events=0;
                bool valid=true;
                form.emit=delegate(uint flags,int data) {
                    valid &= form.Clicking ? (flags==(events%2==0?2u:4u) && data==0) : (flags==0x0800 && data==120);
                    events++;
                };
                foreach(int index in new[]{0,1,0})
                foreach(int n in new[]{1,7,0}) {
                    form.mode.SelectedIndex=index;
                    form.count.Value=n;
                    form.sent=events=0;
                    form.remainingSeconds=3;
                    form.timer.Start();
                    form.Step(); form.Step();
                    if(events!=0) return 1;
                    for(int i=0;i<20 && form.timer.Enabled;i++) form.Step();
                    if(!valid || events!=(n==0?20:n)*(index+1) || form.timer.Enabled!=(n==0)) return 2;
                    form.Finish("已停止");
                    if(form.timer.Enabled) return 3;
                }
                var hwnd=form.Handle;
                foreach(string bad in new[]{"0","0.00001s","61s","abc","0.01ms"}) {
                    form.delay.Text=bad;
                    if(form.ReadPeriod()) return 6;
                }
                foreach(string preset in form.delay.Items) {
                    form.delay.Text=preset;
                    if(!form.ReadPeriod()) return 7;
                }
                form.delay.Text="0.01s";
                if(!form.ReadPeriod() || form.period!=100000) return 8;
                foreach(string speed in new[]{"0.001s","0.0005s","0.0001s"})
                foreach(int index in new[]{0,1}) {
                    form.mode.SelectedIndex=index;
                    form.delay.Text=speed;
                    if(!form.ReadPeriod()) return 9;
                    form.count.Value=1001;
                    form.sent=events=0;
                    form.remainingSeconds=1;
                    var sw=System.Diagnostics.Stopwatch.StartNew();
                    form.Step();
                    while(form.Running && sw.ElapsedMilliseconds<6000) {
                        Application.DoEvents();
                        System.Threading.Thread.Yield();
                    }
                    Console.WriteLine(speed+" mode {0}: {1} actions, {2} ms",index,form.sent,sw.ElapsedMilliseconds);
                    if(!valid || form.Running || events!=1001*(index+1)) return 4;
                }
                form.count.Value=0;
                form.sent=events=0;
                form.remainingSeconds=1;
                form.Step();
                var msg=Message.Create(hwnd,0x312,(IntPtr)1,IntPtr.Zero);
                form.WndProc(ref msg);
                System.Threading.Thread.Sleep(20);
                Application.DoEvents();
                if(form.Running || form.sent!=1) return 5;
            } else Application.Run(form);
        }
        return 0;
    }
}






