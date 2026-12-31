using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

static class AppInfo
{
    public const string Version = "1.7.0";
    // GitHub 仓库，格式：用户名/仓库名
    public const string Repo = "lotusVienna/Launcher";
}

enum Edge { Left, Right, Top, Bottom }

class Item
{
    public string Name, Path;
    public bool Admin;                                   // 以管理员身份运行
    public string Group = "";                            // 所属分组，空 = 未分组
    public string Hotkey = "";                           // 全局快捷键，如 Ctrl+Alt+1
    public string Web = "";                              // 网页项的打开方式："" 普通 / "incognito" 无痕 / "profile:Profile 1" 指定用户
    public List<Process> Procs = new List<Process>();   // 同一项可同时运行多个实例
    public Panel Row;
    public Label Dot, NameLbl;
    public Button Start, Stop;

    // 提权进程的句柄有时读不到退出状态，改按进程号确认是否还在
    static bool Alive(Process p)
    {
        try { Process.GetProcessById(p.Id); return true; } catch { return false; }
    }

    public int Count
    {
        get
        {
            for (int i = Procs.Count - 1; i >= 0; i--)
            {
                bool dead;
                try { dead = Procs[i].HasExited; } catch { dead = !Alive(Procs[i]); }
                if (dead) Procs.RemoveAt(i);
            }
            return Procs.Count;
        }
    }
}

class GroupTab
{
    public string Key;                 // 分组名，"" 表示未分组
    public Label Lbl;
}

// ================= 弹出的小列表 =================
class ListForm : Form
{
    public Panel Host = new Panel();
    public Panel TabBar = new Panel();      // 顶部横排的分组标签
    public Label Empty = new Label();

    public ListForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        Padding = new Padding(1);
        Font = new Font("Microsoft YaHei UI", 9f);
        Size = new Size(260, 80);

        Host.Dock = DockStyle.Fill;
        Host.AutoScroll = true;
        Host.BackColor = Color.White;
        Controls.Add(Host);

        TabBar.Dock = DockStyle.Top;
        TabBar.Height = 0;
        TabBar.Visible = false;
        TabBar.BackColor = Color.White;
        TabBar.Paint += delegate (object s, PaintEventArgs e)
        {
            using (var pen = new Pen(Color.FromArgb(226, 229, 234)))
                e.Graphics.DrawLine(pen, 0, TabBar.Height - 1, TabBar.Width, TabBar.Height - 1);
        };
        Controls.Add(TabBar);

        Empty.Text = "还没有项目\n把文件拖到小方块上，\n或在托盘菜单里选“添加项目”";
        Empty.TextAlign = ContentAlignment.MiddleCenter;
        Empty.ForeColor = Color.FromArgb(110, 118, 129);
        Empty.Dock = DockStyle.Fill;
        Empty.Font = new Font("Microsoft YaHei UI", 8.5f);
        Host.Controls.Add(Empty);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000;   // 阴影
            cp.ExStyle |= 0x80;         // 不出现在 Alt+Tab
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using (var pen = new Pen(Color.FromArgb(214, 218, 224)))
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}

// ================= 桌面常驻小方块（主窗体） =================
class LauncherForm : Form
{
    // ---------- 单实例：唤出列表 ----------
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string msg);
    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    static readonly uint WM_SHOWME = RegisterWindowMessage("Lofla.Launcher.ShowMe");

    // ---------- 全屏检测 ----------
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr h, int idx);

    // ---------- 逐像素透明窗口（圆角无锯齿） ----------
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, IntPtr pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(IntPtr hDC);
    [DllImport("gdi32.dll")]
    static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObj);
    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObj);

    // ---------- 快捷键 / 发送按键 / 置顶 ----------
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public INPUTUNION u; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    static readonly uint MyPid = (uint)Process.GetCurrentProcess().Id;

    public static void NotifyExisting()
    {
        PostMessage((IntPtr)0xFFFF, WM_SHOWME, IntPtr.Zero, IntPtr.Zero);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312) { HandleHotkey((int)m.WParam); return; }     // WM_HOTKEY
        if (m.Msg == (int)WM_SHOWME)
        {
            if (!Visible) { Show(); }
            shown = true; leaveTick = 0;
            ShowList();
            return;
        }
        base.WndProc(ref m);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80;          // TOOLWINDOW：不进 Alt+Tab
            cp.ExStyle |= 0x08000000;    // NOACTIVATE：点击不抢焦点
            cp.ExStyle |= 0x80000;       // LAYERED：逐像素透明，边缘抗锯齿
            return cp;
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    // ---------- 配色 ----------
    static readonly Color Brand = Color.FromArgb(22, 163, 74);
    static readonly Color Accent = Color.FromArgb(37, 99, 235);
    static readonly Color Line = Color.FromArgb(226, 229, 234);
    static readonly Color Muted = Color.FromArgb(110, 118, 129);
    static readonly Color Green = Color.FromArgb(22, 163, 74);
    static readonly Color Danger = Color.FromArgb(220, 38, 38);
    static readonly Color DangerBg = Color.FromArgb(254, 226, 226);
    static readonly Color OffBg = Color.FromArgb(238, 240, 243);
    static readonly Color OffFg = Color.FromArgb(160, 166, 175);

    static readonly string Dir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Launcher");
    static readonly string Cfg = System.IO.Path.Combine(Dir, "launcher.cfg");
    // 旧版配置（exe 同目录），首次运行时自动迁移
    static readonly string OldCfg = System.IO.Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "launcher.cfg");

    const int S = 44;      // 小方块边长
    const int PEEK = 6;    // 收起后露出的像素
    const string TempGroup = "临时";   // 拖入的文件/文件夹自动放进这个固定分组

    List<Item> items = new List<Item>();
    ListForm popup = new ListForm();
    System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    NotifyIcon tray;
    ContextMenuStrip trayMenu = new ContextMenuStrip();
    ToolTip tip = new ToolTip();

    bool keep = true, multi = true, autoUpdate = true;
    List<string> groups = new List<string>();                       // 分组（保持用户创建的顺序）
    string curTab = "";                                             // 当前选中的分组标签，"" = 未分组
    Dictionary<string, GroupTab> tabs = new Dictionary<string, GroupTab>();
    Label plusTab;
    string dragHot;                                                 // 拖动项目时，鼠标正悬在哪个标签上
    static readonly Font TabFont = new Font("Microsoft YaHei UI", 8.5f);
    // 长按分组标签拖动排序
    string pressTab, dragTab, tabDropKey;
    int pressTabTime;
    Point pressTabPos;
    bool tabDragging = false, tabDropAfter = false, suppressTabClick = false;
    Panel tabLine;
    bool alwaysTop = true;                                          // 始终置顶
    string listKey = "Ctrl+Alt+L";                                  // 呼出/收起列表的全局快捷键，空 = 关闭
    Dictionary<int, Item> hotkeyMap = new Dictionary<int, Item>();  // 已注册的项目快捷键
    List<string> hkFailed = new List<string>();
    IntPtr lastTarget = IntPtr.Zero;                                // 之前在用的窗口：发送按键时发给它
    // 长按拖动排序
    Item pressItem, dragItem, dropBefore;
    int pressTime;
    Point pressPos;
    bool reordering = false;
    string dropGroup;
    Panel dropLine;
    bool exiting = false, loading = true, updating = false, busy = false;
    Edge edge = Edge.Right;
    int ax, ay;                           // 小方块中心的记忆位置
    bool shown = true, pressed = false, dragging = false;
    int enterTick = 0, leaveTick = -30, statusTick = 0, menuOpen = 0, running = 0;
    Point downCursor, downLoc;

    public LauncherForm()
    {
        Text = "启动器";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(S, S);
        BackColor = Brand;
        Cursor = Cursors.Hand;
        AllowDrop = true;
        DoubleBuffered = true;
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // ---- 列表弹层 ----
        popup.Host.ClientSizeChanged += delegate { Layout_(); };
        popup.Deactivate += delegate { if (!busy && menuOpen == 0) popup.Hide(); };
        DragEventHandler enter = delegate (object s, DragEventArgs e) { e.Effect = DragDropEffects.Copy; };
        DragEventHandler drop = delegate (object s, DragEventArgs e)
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files == null) return;
            DropFiles(files);
        };
        DragEnter += enter; DragDrop += drop;
        popup.DragEnter += enter; popup.DragDrop += drop;
        popup.AllowDrop = true; popup.Host.AllowDrop = true;
        popup.Host.DragEnter += enter; popup.Host.DragDrop += drop;

        // ---- 托盘 ----
        tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "启动器", Visible = true };
        trayMenu.Opening += delegate { BuildTrayMenu(); };
        tray.ContextMenuStrip = trayMenu;
        tray.MouseDoubleClick += delegate (object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { shown = true; leaveTick = 0; ShowList(); }
        };

        CleanOld();
        if (IsAutoStart()) SetAutoStart(true);   // 程序被移动过位置时，自动修正开机启动路径

        // 默认位置：主屏右侧偏上
        var wa0 = Screen.PrimaryScreen.WorkingArea;
        ax = wa0.Right - S / 2; ay = wa0.Top + wa0.Height / 3;

        Load_();
        loading = false;
        ApplyTopMost();
        if (items.Count > 0 && !File.Exists(Cfg)) Save();

        Location = Calc(true).Location;      // 启动时先露出，稍后自动收起
        ResizePopup();
        Refresh_();

        timer.Interval = 25;
        timer.Tick += delegate { Tick_(); };
        timer.Start();

        // 启动 3 秒后静默检查更新
        if (autoUpdate && !AppInfo.Repo.StartsWith("YOUR_", StringComparison.Ordinal))
        {
            var t = new System.Windows.Forms.Timer { Interval = 3000 };
            t.Tick += delegate { t.Stop(); t.Dispose(); CheckUpdate(true); };
            t.Start();
        }
    }

    // ================= 绘制 =================
    static GraphicsPath Round(Rectangle r, int rad)
    {
        var p = new GraphicsPath();
        int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateSkin();
        RegisterHotkeys();
    }

    // 把小方块画成带透明通道的位图，交给系统逐像素合成
    void UpdateSkin()
    {
        if (!IsHandleCreated) return;
        using (var bmp = new Bitmap(S, S, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                DrawSkin(g);
            }
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBmp = IntPtr.Zero, oldObj = IntPtr.Zero;
            try
            {
                hBmp = bmp.GetHbitmap(Color.FromArgb(0));
                oldObj = SelectObject(memDc, hBmp);
                var size = new SIZE(); size.cx = S; size.cy = S;
                var src = new POINT();
                var bf = new BLENDFUNCTION();
                bf.BlendOp = 0; bf.BlendFlags = 0; bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
                UpdateLayeredWindow(Handle, screenDc, IntPtr.Zero, ref size, memDc, ref src, 0, ref bf, 2);
            }
            finally
            {
                if (hBmp != IntPtr.Zero) { SelectObject(memDc, oldObj); DeleteObject(hBmp); }
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    void DrawSkin(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float k = S / 96f;
        using (var gp = Round(new Rectangle(0, 0, S - 1, S - 1), 11))
        using (var br = new SolidBrush(Brand))
            g.FillPath(br, gp);
        using (var pen = new Pen(Color.White, 10 * k))
        {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
            g.DrawLines(pen, new PointF[] {
                new PointF(32 * k, 24 * k), new PointF(32 * k, 68 * k), new PointF(66 * k, 68 * k) });
        }
        g.FillEllipse(Brushes.White, 62 * k, 24 * k, 12 * k, 12 * k);
        if (running > 0)
        {
            // 有项目在运行：右上角小圆点
            g.FillEllipse(Brushes.White, S - 13, 2, 11, 11);
            using (var br = new SolidBrush(Color.FromArgb(245, 158, 11)))
                g.FillEllipse(br, S - 11, 4, 7, 7);
        }
    }

    // ================= 贴边 / 收起 / 滑出 =================
    static int Clamp(int v, int lo, int hi)
    {
        if (hi < lo) hi = lo;
        return Math.Max(lo, Math.Min(hi, v));
    }

    Rectangle Calc(bool shownState)
    {
        var wa = Screen.FromPoint(new Point(ax, ay)).WorkingArea;
        int x, y;
        if (edge == Edge.Left || edge == Edge.Right)
        {
            y = Clamp(ay - S / 2, wa.Top, wa.Bottom - S);
            if (edge == Edge.Left) x = shownState ? wa.Left : wa.Left + PEEK - S;
            else x = shownState ? wa.Right - S : wa.Right - PEEK;
        }
        else
        {
            x = Clamp(ax - S / 2, wa.Left, wa.Right - S);
            if (edge == Edge.Top) y = shownState ? wa.Top : wa.Top + PEEK - S;
            else y = shownState ? wa.Bottom - S : wa.Bottom - PEEK;
        }
        return new Rectangle(x, y, S, S);
    }

    bool InHot(Point c)
    {
        var d = Calc(true);
        var wa = Screen.FromPoint(new Point(ax, ay)).WorkingArea;
        int t = 6, m = 14;
        Rectangle r;
        switch (edge)
        {
            case Edge.Left: r = new Rectangle(wa.Left, d.Top - m, t, S + 2 * m); break;
            case Edge.Right: r = new Rectangle(wa.Right - t, d.Top - m, t, S + 2 * m); break;
            case Edge.Top: r = new Rectangle(d.Left - m, wa.Top, S + 2 * m, t); break;
            default: r = new Rectangle(d.Left - m, wa.Bottom - t, S + 2 * m, t); break;
        }
        return r.Contains(c);
    }

    bool IsFullscreen()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero || h == Handle) return false;
            if (popup.IsHandleCreated && h == popup.Handle) return false;
            RECT r;
            if (!GetWindowRect(h, out r)) return false;
            var sb = new StringBuilder(64);
            GetClassName(h, sb, 64);
            string cn = sb.ToString();
            if (cn == "Progman" || cn == "WorkerW" || cn == "Shell_TrayWnd") return false;
            if ((GetWindowLong(h, -16) & 0xC00000) == 0xC00000) return false;   // 有标题栏，不是全屏
            var b = Screen.FromHandle(h).Bounds;
            return r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
        }
        catch { return false; }
    }

    static int Step(int d)
    {
        if (Math.Abs(d) <= 2) return d;
        return (int)Math.Round(d * 0.35);
    }

    void Animate()
    {
        Point t = Calc(shown).Location;
        if (t == Location) return;
        Location = new Point(Left + Step(t.X - Left), Top + Step(t.Y - Top));
    }

    // 托盘菜单带子菜单：点在子菜单里也算“在菜单内”
    bool InTrayMenu(Point c)
    {
        if (trayMenu.Bounds.Contains(c)) return true;
        foreach (ToolStripItem i in trayMenu.Items)
        {
            var mi = i as ToolStripMenuItem;
            if (mi != null && mi.DropDown.Visible && mi.DropDown.Bounds.Contains(c)) return true;
        }
        return false;
    }

    void Tick_()
    {
        if (++statusTick >= 32) { statusTick = 0; Refresh_(); KeepOnTop(); }
        Point c = Cursor.Position;

        // 右键菜单：小方块不抢焦点，系统不会替我们处理“点空白处关闭”，这里自己判断
        if (trayMenu.Visible && Control.MouseButtons != MouseButtons.None && !InTrayMenu(c))
            trayMenu.Close();

        TrackTarget();
        ProcessReorder(c);
        if (!Visible || dragging) return;

        // 点击列表和小方块之外：收起列表
        if (popup.Visible && !busy && menuOpen == 0 && !reordering && !tabDragging && !trayMenu.Visible && Control.MouseButtons != MouseButtons.None)
        {
            if (!popup.Bounds.Contains(c) && !Bounds.Contains(c)) popup.Hide();
        }

        if (shown)
        {
            Rectangle near = Rectangle.Inflate(Calc(true), 24, 24);
            bool keepOpen = popup.Visible || busy || trayMenu.Visible || menuOpen > 0 || pressed || near.Contains(c);
            if (keepOpen) leaveTick = 0;
            else if (++leaveTick >= 28) { shown = false; leaveTick = 0; }   // 约 0.7 秒后收起
        }
        else
        {
            if (InHot(c) && !IsFullscreen())
            {
                if (++enterTick >= 5) { shown = true; enterTick = 0; leaveTick = 0; }   // 停留约 0.12 秒滑出
            }
            else enterTick = 0;
        }
        Animate();
    }

    // ---------- 拖动与点击 ----------
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        pressed = true; dragging = false;
        downCursor = Cursor.Position; downLoc = Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!pressed) return;
        Point c = Cursor.Position;
        if (!dragging && (Math.Abs(c.X - downCursor.X) > 4 || Math.Abs(c.Y - downCursor.Y) > 4))
        {
            dragging = true;
            popup.Hide();
        }
        if (dragging)
            Location = new Point(downLoc.X + c.X - downCursor.X, downLoc.Y + c.Y - downCursor.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) { ShowDockMenu(); return; }
        if (!pressed || e.Button != MouseButtons.Left) return;
        pressed = false;
        if (dragging) { dragging = false; SnapToEdge(); }
        else ToggleList();
    }

    // 右键菜单：锚定在小方块朝屏幕内侧的边缘，确保菜单不会覆盖小方块
    void ShowDockMenu()
    {
        popup.Hide();
        BuildTrayMenu();

        shown = true;
        leaveTick = 0;

        // 使用控件锚点和明确弹出方向，避免屏幕坐标定位造成菜单压住小方块。
        // 贴右边：向左弹；贴左边：向右弹；贴顶部：向下弹；贴底部：向上弹。
        Point anchor;
        ToolStripDropDownDirection direction;

        switch (edge)
        {
            case Edge.Left:
                anchor = new Point(S, 0);
                direction = ToolStripDropDownDirection.Right;
                break;
            case Edge.Right:
                anchor = new Point(0, 0);
                direction = ToolStripDropDownDirection.Left;
                break;
            case Edge.Top:
                anchor = new Point(0, S);
                direction = ToolStripDropDownDirection.BelowRight;
                break;
            default: // Edge.Bottom
                anchor = new Point(0, 0);
                direction = ToolStripDropDownDirection.AboveRight;
                break;
        }

        trayMenu.Show(this, anchor, direction);
    }

    void SnapToEdge()
    {
        var c = new Point(Left + S / 2, Top + S / 2);
        var wa = Screen.FromPoint(c).WorkingArea;
        int dl = c.X - wa.Left, dr = wa.Right - c.X, dt = c.Y - wa.Top, db = wa.Bottom - c.Y;
        int m = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
        edge = m == dl ? Edge.Left : (m == dr ? Edge.Right : (m == dt ? Edge.Top : Edge.Bottom));
        ax = c.X; ay = c.Y;
        shown = true; leaveTick = 0;
        var b = Calc(true);
        ax = b.X + S / 2; ay = b.Y + S / 2;
        Save();
    }

    // ================= 列表弹层 =================
    void ResizePopup()
    {
        int ch = Layout_();
        bool empty = items.Count == 0 && groups.Count == 0;
        int h = empty ? 80 : Math.Min(Math.Max(ch + 8, 60), 340);
        popup.Size = new Size(260, h);
        Layout_();
        if (popup.Visible) PlacePopup();
    }

    void PlacePopup()
    {
        var d = Calc(true);
        var wa = Screen.FromPoint(new Point(ax, ay)).WorkingArea;
        int w = popup.Width, h = popup.Height, x, y;
        switch (edge)
        {
            case Edge.Left:
                x = d.Right + 6; y = Clamp(d.Top, wa.Top, wa.Bottom - h); break;
            case Edge.Right:
                x = d.Left - w - 6; y = Clamp(d.Top, wa.Top, wa.Bottom - h); break;
            case Edge.Top:
                y = d.Bottom + 6; x = Clamp(d.Left, wa.Left, wa.Right - w); break;
            default:
                y = d.Top - h - 6; x = Clamp(d.Left, wa.Left, wa.Right - w); break;
        }
        popup.Location = new Point(x, y);
    }

    void ShowList()
    {
        if (!Visible) Show();
        ResizePopup();
        PlacePopup();
        popup.Show();
        popup.BringToFront();
        if (alwaysTop && popup.IsHandleCreated) SetWindowPos(popup.Handle, HWND_TOPMOST, 0, 0, 0, 0, 0x13);
        popup.Activate();
    }

    void ToggleList()
    {
        if (popup.Visible) { popup.Hide(); return; }
        shown = true; leaveTick = 0;
        ShowList();
    }

    // ================= 配置 =================
    void Load_()
    {
        string src = File.Exists(Cfg) ? Cfg : (File.Exists(OldCfg) ? OldCfg : null);
        if (src == null) return;
        foreach (var line in File.ReadAllLines(src, Encoding.UTF8))
        {
            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                var kv = line.Substring(1).Split(new char[] { '=' });
                if (kv.Length == 2)
                {
                    string key = kv[0], val = kv[1].Trim();
                    if (key == "keep") keep = val == "1";
                    else if (key == "multi") multi = val == "1";
                    else if (key == "autoupdate") autoUpdate = val == "1";
                    else if (key == "ontop") alwaysTop = val == "1";
                    else if (key == "listkey") listKey = val;
                    else if (key == "group") { EnsureGroup(NormGroup(val)); }
                    else if (key == "tab") curTab = val == "*" ? "" : val;
                    else if (key == "edge")
                    {
                        if (val == "left") edge = Edge.Left;
                        else if (val == "top") edge = Edge.Top;
                        else if (val == "bottom") edge = Edge.Bottom;
                        else edge = Edge.Right;
                    }
                    else if (key == "pos")
                    {
                        var ps = val.Split(new char[] { ',' });
                        int px, py;
                        if (ps.Length == 2 && int.TryParse(ps[0], out px) && int.TryParse(ps[1], out py))
                        { ax = px; ay = py; }
                    }
                }
                continue;
            }
            int i = line.IndexOf('|');
            if (i > 0)
            {
                var parts = line.Substring(i + 1).Split(new char[] { '|' });
                bool adm = false;
                string grp = "", hk = "", web = "";
                for (int q = 1; q < parts.Length; q++)
                {
                    if (parts[q] == "admin") adm = true;
                    else if (parts[q].StartsWith("g:", StringComparison.Ordinal)) grp = NormGroup(parts[q].Substring(2));
                    else if (parts[q].StartsWith("k:", StringComparison.Ordinal)) hk = parts[q].Substring(2).Trim();
                    else if (parts[q].StartsWith("w:", StringComparison.Ordinal)) web = parts[q].Substring(2).Trim();
                }
                AddItem(line.Substring(0, i), parts[0], adm, grp, hk, web);
            }
        }
    }

    void Save()
    {
        if (loading) return;
        var sb = new StringBuilder();
        sb.AppendLine("#keep=" + (keep ? "1" : "0"));
        sb.AppendLine("#multi=" + (multi ? "1" : "0"));
        sb.AppendLine("#autoupdate=" + (autoUpdate ? "1" : "0"));
        sb.AppendLine("#ontop=" + (alwaysTop ? "1" : "0"));
        sb.AppendLine("#listkey=" + listKey);
        sb.AppendLine("#edge=" + edge.ToString().ToLowerInvariant());
        sb.AppendLine("#pos=" + ax + "," + ay);
        foreach (var g in groups) sb.AppendLine("#group=" + g);
        sb.AppendLine("#tab=" + (curTab.Length == 0 ? "*" : curTab));
        foreach (var it in items)
            sb.AppendLine(it.Name + "|" + it.Path + (it.Admin ? "|admin" : "") + (it.Group.Length > 0 ? "|g:" + it.Group : "") + (it.Hotkey.Length > 0 ? "|k:" + it.Hotkey : "") + (it.Web.Length > 0 ? "|w:" + it.Web : ""));
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Cfg, sb.ToString(), new UTF8Encoding(false));
        RegisterHotkeys();
    }

    // ================= 网页项（用 Chrome 打开：普通 / 指定用户 / 无痕，三选一） =================
    class ProfileInfo
    {
        public string Dir = "", Name = "", Account = "";
        public override string ToString()
        {
            return Name + (Account.Length > 0 ? "（" + Account + "）" : "") + "  ·  " + Dir;
        }
    }

    List<ProfileInfo> chromeProfiles;

    static bool IsWeb(Item it) { return it.Path.StartsWith("web:", StringComparison.Ordinal); }

    // 读 Chrome 自己的用户列表（Local State 里的 info_cache），不用手填文件夹名
    List<ProfileInfo> GetProfiles()
    {
        if (chromeProfiles != null) return chromeProfiles;
        var r = new List<ProfileInfo>();
        try
        {
            string path = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Google\Chrome\User Data\Local State");
            if (File.Exists(path))
            {
                string json;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    json = sr.ReadToEnd();
                int ic = json.IndexOf("\"info_cache\"", StringComparison.Ordinal);
                if (ic >= 0)
                {
                    string sub = json.Substring(ic);
                    var ms = Regex.Matches(sub, "\"(Default|Profile [0-9]+)\"\\s*:\\s*\\{");
                    for (int i = 0; i < ms.Count; i++)
                    {
                        int st = ms[i].Index;
                        int en = i + 1 < ms.Count ? ms[i + 1].Index : Math.Min(sub.Length, st + 6000);
                        string seg = sub.Substring(st, en - st);
                        var p = new ProfileInfo();
                        p.Dir = ms[i].Groups[1].Value;
                        var nm = Regex.Match(seg, "\"name\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                        if (nm.Success) p.Name = Regex.Unescape(nm.Groups[1].Value);
                        var un = Regex.Match(seg, "\"user_name\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                        if (un.Success) p.Account = Regex.Unescape(un.Groups[1].Value);
                        if (p.Name.Length == 0) p.Name = p.Dir;
                        r.Add(p);
                    }
                }
            }
        }
        catch { }
        if (r.Count == 0)
        {
            foreach (var d in new string[] { "Default", "Profile 1", "Profile 2" })
            {
                var p = new ProfileInfo();
                p.Dir = d; p.Name = d;
                r.Add(p);
            }
        }
        chromeProfiles = r;
        return r;
    }

    string ProfileLabel(string dir)
    {
        foreach (var p in GetProfiles()) if (p.Dir == dir) return p.Name;
        return dir;
    }

    string WebTag(Item it)
    {
        if (!IsWeb(it)) return "";
        if (it.Web == "incognito") return "（无痕）";
        if (it.Web.StartsWith("profile:", StringComparison.Ordinal)) return "（" + ProfileLabel(it.Web.Substring(8)) + "）";
        return "";
    }

    string WebTipTail(Item it)
    {
        if (it.Web == "incognito") return "\n（Chrome 无痕窗口）";
        if (it.Web.StartsWith("profile:", StringComparison.Ordinal)) return "\n（Chrome 用户：" + ProfileLabel(it.Web.Substring(8)) + "）";
        return "\n（Chrome）";
    }

    static string FindChrome()
    {
        string[] subs = new string[] {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe" };
        foreach (var root in new RegistryKey[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var sub in subs)
            {
                try
                {
                    using (var k = root.OpenSubKey(sub))
                    {
                        if (k == null) continue;
                        string v = k.GetValue("") as string;
                        if (!string.IsNullOrEmpty(v) && File.Exists(v)) return v;
                    }
                }
                catch { }
            }
        }
        string[] cands = new string[] {
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe") };
        foreach (var c in cands) if (File.Exists(c)) return c;
        return null;
    }

    void RunWeb(Item it)
    {
        string chrome = FindChrome();
        if (chrome == null)
        {
            Msg("没有找到 Google Chrome，请确认已经安装。", "打开网页", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string args = "";
        if (it.Web == "incognito") args = "--incognito ";
        else if (it.Web.StartsWith("profile:", StringComparison.Ordinal))
            args = "--profile-directory=\"" + it.Web.Substring(8) + "\" ";
        args += "\"" + it.Path.Substring(4) + "\"";
        try
        {
            var psi = new ProcessStartInfo(chrome, args);
            psi.UseShellExecute = false;
            Process.Start(psi);
        }
        catch (Exception ex) { Msg(ex.Message, "打开网页失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    // 添加 / 编辑网页项（it == null 表示新建）
    void WebDialog(Item it)
    {
        bool isNew = it == null;
        chromeProfiles = null;                       // 每次打开都重新读，Chrome 里新加的用户也能看到
        var profiles = GetProfiles();
        busy = true;
        try
        {
            var f = new Form
            {
                Text = isNew ? "添加网页" : "编辑网页", Size = new Size(460, 305),
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, TopMost = true
            };
            f.Font = new Font("Microsoft YaHei UI", 9f);
            string mode = isNew ? "" : it.Web;
            bool isProfile = mode.StartsWith("profile:", StringComparison.Ordinal);

            var l1 = new Label { Text = "名称", Left = 12, Top = 16, Width = 40 };
            var n = new TextBox { Left = 56, Top = 12, Width = 370, Text = isNew ? "" : it.Name };
            var l2 = new Label { Text = "网址", Left = 12, Top = 50, Width = 40 };
            var url = new TextBox { Left = 56, Top = 46, Width = 370, Text = isNew ? "" : it.Path.Substring(4) };

            var rbN = new RadioButton { Text = "普通", Left = 56, Top = 78, Width = 70, Checked = mode.Length == 0 };
            var rbP = new RadioButton { Text = "指定用户", Left = 130, Top = 78, Width = 90, Checked = isProfile };
            var rbI = new RadioButton { Text = "无痕", Left = 226, Top = 78, Width = 70, Checked = mode == "incognito" };
            var pc = new ComboBox { Left = 56, Top = 104, Width = 370, DropDownStyle = ComboBoxStyle.DropDownList };
            foreach (var p in profiles) pc.Items.Add(p);
            string wantDir = isProfile ? mode.Substring(8) : "";
            for (int i = 0; i < pc.Items.Count; i++)
                if (((ProfileInfo)pc.Items[i]).Dir == wantDir) pc.SelectedIndex = i;
            if (pc.SelectedIndex < 0)
            {
                if (wantDir.Length > 0)
                {
                    var extra = new ProfileInfo();
                    extra.Dir = wantDir; extra.Name = wantDir + "（未找到）";
                    pc.Items.Add(extra);
                    pc.SelectedItem = extra;
                }
                else if (pc.Items.Count > 0) pc.SelectedIndex = 0;
            }
            pc.Enabled = rbP.Checked;
            EventHandler upd = delegate { pc.Enabled = rbP.Checked; };
            rbN.CheckedChanged += upd; rbP.CheckedChanged += upd; rbI.CheckedChanged += upd;
            var hint = new Label
            {
                Text = "无痕窗口里不带登录状态，所以“指定用户”和“无痕”只能二选一。",
                Left = 56, Top = 130, Width = 370, Height = 18, ForeColor = Muted
            };

            var l3 = new Label { Text = "分组", Left = 12, Top = 160, Width = 40 };
            var cmb = MkGroupCombo(isNew ? "" : it.Group, 156);
            var l4 = new Label { Text = "快捷键", Left = 12, Top = 194, Width = 44 };
            var hk = MkHotkeyCombo(isNew ? "" : it.Hotkey, 190);
            var ok = new Button { Text = "确定", Left = 270, Top = 232, Width = 76 };
            var cancel = new Button { Text = "取消", Left = 350, Top = 232, Width = 76, DialogResult = DialogResult.Cancel };
            ok.Click += delegate
            {
                if (url.Text.Trim().Length == 0) { MessageBox.Show(f, "请填写网址。", "网页"); return; }
                if (rbP.Checked && pc.SelectedItem == null)
                { MessageBox.Show(f, "没有找到 Chrome 用户，请先在 Chrome 里登录一个用户。", "网页"); return; }
                f.DialogResult = DialogResult.OK;
            };
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.Controls.AddRange(new Control[] { l1, n, l2, url, rbN, rbP, rbI, pc, hint, l3, cmb, l4, hk, ok, cancel });
            if (f.ShowDialog() != DialogResult.OK) return;

            string u = url.Text.Trim().Replace("|", "%7C");
            if (u.IndexOf("://", StringComparison.Ordinal) < 0) u = "https://" + u;
            string wm = rbI.Checked ? "incognito" : (rbP.Checked ? "profile:" + ((ProfileInfo)pc.SelectedItem).Dir : "");
            string name = n.Text.Trim().Replace("|", " ");
            if (name.Length == 0)
            {
                try { name = new Uri(u).Host; } catch { name = u; }
            }
            string ng = NormGroup(cmb.Text);
            EnsureGroup(ng);
            string hkv = HkFromCombo(hk.Text);
            if (isNew) AddItem(name, "web:" + u, false, ng, hkv, wm);
            else
            {
                it.Name = name; it.Path = "web:" + u; it.Group = ng; it.Hotkey = hkv; it.Web = wm;
                UpdateTip(it);
            }
            Save(); ResizePopup(); Refresh_();
        }
        finally { busy = false; }
    }

    // ================= 拖入文件 / 文件夹：自动生成项目，放进固定分组“临时” =================
    // 打开方式不用设置：.exe/.ps1/.bat/.cmd 直接运行，其他文件用系统默认程序打开，文件夹用资源管理器打开
    void DropFiles(string[] files)
    {
        int added = 0, skipped = 0;
        foreach (var f in files)
        {
            if (string.IsNullOrEmpty(f)) continue;
            bool exists = false;
            foreach (var it in items)
                if (string.Equals(it.Path, f, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
            if (exists) { skipped++; continue; }
            bool isDir = Directory.Exists(f);
            string name = isDir
                ? System.IO.Path.GetFileName(f.TrimEnd(new char[] { '\\', '/' }))
                : System.IO.Path.GetFileNameWithoutExtension(f);
            if (string.IsNullOrEmpty(name)) name = f;
            name = name.Replace("|", " ");
            AddItem(name, f, false, TempGroup);
            added++;
        }
        Save();
        ResizePopup();
        Refresh_();
        if (added > 0)
        {
            tray.ShowBalloonTip(1500, "启动器", "已加入“" + TempGroup + "”分组：" + added + " 项" + (skipped > 0 ? "（另有 " + skipped + " 项已在列表里）" : ""), ToolTipIcon.Info);
            // 拖放还没结束就弹窗口不稳，等一拍再展开列表
            BeginInvoke(new Action(delegate { shown = true; leaveTick = 0; ShowList(); }));
        }
        else if (skipped > 0)
            tray.ShowBalloonTip(1500, "启动器", "这些文件已经在列表里了。", ToolTipIcon.Info);
    }

    void ClearTemp()
    {
        var list = ItemsIn(TempGroup);
        if (list.Count == 0) return;
        if (Msg("清空“" + TempGroup + "”分组？\n里面的 " + list.Count + " 个项目会从启动器里移除，电脑上的文件不会被删除。",
            "清空临时分组", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        foreach (var it in list)
        {
            popup.Host.Controls.Remove(it.Row);
            items.Remove(it);
        }
        Save(); ResizePopup(); Refresh_();
    }

    // ================= 置顶 =================
    void ApplyTopMost()
    {
        TopMost = alwaysTop;
        popup.TopMost = alwaysTop;
    }

    // 其他置顶窗口、任务栏会把我们顶下去：定期重新置顶（有菜单或对话框时不动，免得盖住它们）
    void KeepOnTop()
    {
        if (!alwaysTop || busy || menuOpen > 0 || trayMenu.Visible) return;
        if (Visible && IsHandleCreated) SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, 0x13);
        if (popup.Visible && popup.IsHandleCreated) SetWindowPos(popup.Handle, HWND_TOPMOST, 0, 0, 0, 0, 0x13);
    }

    // ================= 按键组合（作为启动项发送，或绑定全局快捷键） =================
    class Chord
    {
        public List<ushort> Mods = new List<ushort>();
        public ushort Key;
        public bool Ext;
    }

    static bool IsKeys(Item it) { return it.Path.StartsWith("keys:", StringComparison.Ordinal); }

    static ushort VkOf(string t, out bool ext)
    {
        ext = false;
        string u = t.Trim().ToLowerInvariant();
        if (u.Length == 1)
        {
            char ch = u[0];
            if (ch >= 'a' && ch <= 'z') return (ushort)char.ToUpperInvariant(ch);
            if (ch >= '0' && ch <= '9') return (ushort)ch;
            return 0;
        }
        if (u.Length >= 2 && u[0] == 'f')
        {
            int n;
            if (int.TryParse(u.Substring(1), out n) && n >= 1 && n <= 24) return (ushort)(0x70 + n - 1);
        }
        switch (u)
        {
            case "enter": case "return": return 0x0D;
            case "esc": case "escape": return 0x1B;
            case "tab": return 0x09;
            case "space": return 0x20;
            case "backspace": return 0x08;
            case "delete": case "del": ext = true; return 0x2E;
            case "insert": case "ins": ext = true; return 0x2D;
            case "home": ext = true; return 0x24;
            case "end": ext = true; return 0x23;
            case "pageup": case "pgup": ext = true; return 0x21;
            case "pagedown": case "pgdn": ext = true; return 0x22;
            case "up": ext = true; return 0x26;
            case "down": ext = true; return 0x28;
            case "left": ext = true; return 0x25;
            case "right": ext = true; return 0x27;
            case "printscreen": case "prtsc": ext = true; return 0x2C;
            case "comma": return 0xBC;
            case "period": return 0xBE;
            case "minus": return 0xBD;
            case "plus": return 0xBB;
            case "semicolon": return 0xBA;
            case "slash": return 0xBF;
            case "backquote": return 0xC0;
            case "lbracket": return 0xDB;
            case "backslash": return 0xDC;
            case "rbracket": return 0xDD;
            case "quote": return 0xDE;
        }
        return 0;
    }

    // "Ctrl+Alt+Shift+F12" → Chord；无法识别返回 null
    static Chord ParseChord(string text)
    {
        var c = new Chord();
        foreach (var part in text.Split(new char[] { '+' }))
        {
            string u = part.Trim().ToLowerInvariant();
            if (u == "ctrl" || u == "control") c.Mods.Add(0x11);
            else if (u == "alt") c.Mods.Add(0x12);
            else if (u == "shift") c.Mods.Add(0x10);
            else if (u == "win" || u == "windows") c.Mods.Add(0x5B);
            else
            {
                if (c.Key != 0) return null;
                bool ext;
                c.Key = VkOf(part, out ext);
                c.Ext = ext;
                if (c.Key == 0) return null;
            }
        }
        return c.Key == 0 ? null : c;
    }

    // "Ctrl+K, Ctrl+C" → 依次发送的多组按键
    static List<Chord> ParseSpec(string spec)
    {
        var r = new List<Chord>();
        foreach (var part in spec.Split(new char[] { ',' }))
        {
            string t = part.Trim();
            if (t.Length == 0) continue;
            var c = ParseChord(t);
            if (c == null) return null;
            r.Add(c);
        }
        return r.Count > 0 ? r : null;
    }

    static INPUT Kb(ushort vk, bool up, bool ext)
    {
        var i = new INPUT();
        i.type = 1;
        i.u.ki.wVk = vk;
        i.u.ki.dwFlags = (up ? 2u : 0u) | (ext ? 1u : 0u);
        return i;
    }

    static void SendChord(Chord c)
    {
        var list = new List<INPUT>();
        foreach (var m in c.Mods) list.Add(Kb(m, false, m == 0x5B));
        list.Add(Kb(c.Key, false, c.Ext));
        list.Add(Kb(c.Key, true, c.Ext));
        for (int i = c.Mods.Count - 1; i >= 0; i--) list.Add(Kb(c.Mods[i], true, c.Mods[i] == 0x5B));
        SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf(typeof(INPUT)));
    }

    static bool ModifierDown()
    {
        int[] vks = new int[] { 0x10, 0x11, 0x12, 0x5B, 0x5C };
        foreach (int vk in vks) if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        return false;
    }

    // 记住“之前在用的窗口”（不是启动器自己，也不是任务栏），点启动项发送按键时发给它
    void TrackTarget()
    {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == lastTarget || h == Handle) return;
        if (popup.IsHandleCreated && h == popup.Handle) return;
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        if (pid == MyPid) return;
        var sb = new StringBuilder(64);
        GetClassName(h, sb, 64);
        string cn = sb.ToString();
        if (cn == "Shell_TrayWnd" || cn == "Shell_SecondaryTrayWnd" || cn == "NotifyIconOverflowWindow"
            || cn == "TopLevelWindowForOverflowXamlIsland" || cn == "XamlExplorerHostIslandWindow"
            || cn == "Windows.UI.Core.CoreWindow") return;
        lastTarget = h;
    }

    void RunKeys(Item it, bool fromHotkey)
    {
        var chords = ParseSpec(it.Path.Substring(5));
        if (chords == null)
        {
            tray.ShowBalloonTip(2500, "启动器", "按键组合无法识别：" + it.Name, ToolTipIcon.Warning);
            return;
        }
        if (!fromHotkey)
        {
            popup.Hide();
            if (lastTarget != IntPtr.Zero && IsWindow(lastTarget)) SetForegroundWindow(lastTarget);
        }
        bool delay = !fromHotkey;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                if (delay) Thread.Sleep(200);                                   // 等目标窗口切到前台
                for (int i = 0; i < 80 && ModifierDown(); i++) Thread.Sleep(25); // 等触发用的修饰键松开
                foreach (var c in chords) { SendChord(c); Thread.Sleep(90); }
            }
            catch { }
        });
    }

    // ================= 全局快捷键 =================
    static string[] HotkeyPresets()
    {
        var l = new List<string>();
        l.Add("无");
        for (int i = 1; i <= 9; i++) l.Add("Ctrl+Alt+" + i);
        for (int i = 1; i <= 12; i++) l.Add("Ctrl+Alt+F" + i);
        return l.ToArray();
    }

    ComboBox MkHotkeyCombo(string init, int top)
    {
        var c = new ComboBox { Left = 56, Top = top, Width = 370, DropDownStyle = ComboBoxStyle.DropDownList };
        c.Items.AddRange(HotkeyPresets());
        string want = string.IsNullOrEmpty(init) ? "无" : init;
        if (!c.Items.Contains(want)) c.Items.Add(want);
        c.SelectedItem = want;
        tip.SetToolTip(c, "在任何程序里按这个组合键，就能直接启动这一项");
        return c;
    }

    static string HkFromCombo(string text)
    {
        return (text == null || text == "无") ? "" : text.Trim();
    }

    bool RegKey(int id, string spec)
    {
        var c = ParseChord(spec);
        if (c == null) return false;
        uint mods = 0x4000;                         // NOREPEAT
        foreach (var m in c.Mods)
        {
            if (m == 0x11) mods |= 2;
            else if (m == 0x12) mods |= 1;
            else if (m == 0x10) mods |= 4;
            else if (m == 0x5B) mods |= 8;
        }
        return RegisterHotKey(Handle, id, mods, c.Key);
    }

    void RegisterHotkeys()
    {
        if (!IsHandleCreated) return;
        UnregisterHotKey(Handle, 1);
        foreach (int id in hotkeyMap.Keys) UnregisterHotKey(Handle, id);
        hotkeyMap.Clear();
        var failed = new List<string>();
        if (listKey.Length > 0 && !RegKey(1, listKey)) failed.Add(listKey);
        int next = 100;
        foreach (var it in items)
        {
            if (it.Hotkey.Length == 0) continue;
            int id = next++;
            if (RegKey(id, it.Hotkey)) hotkeyMap[id] = it;
            else failed.Add(it.Hotkey);
        }
        foreach (var f in failed)
            if (!hkFailed.Contains(f))
                tray.ShowBalloonTip(3500, "启动器", "快捷键 " + f + " 已被其他程序占用或无法识别，未能注册。", ToolTipIcon.Warning);
        hkFailed = failed;
    }

    void HandleHotkey(int id)
    {
        if (id == 1)
        {
            if (popup.Visible) { popup.Hide(); return; }
            if (!Visible) Show();
            shown = true; leaveTick = 0;
            ShowList();
            return;
        }
        Item it;
        if (!hotkeyMap.TryGetValue(id, out it)) return;
        if (IsKeys(it)) RunKeys(it, true);
        else Run(it);
    }

    void UpdateTip(Item it)
    {
        string t = IsKeys(it) ? "⌨ " + it.Path.Substring(5) : (IsWeb(it) ? it.Path.Substring(4) + WebTipTail(it) : it.Path);
        if (it.Hotkey.Length > 0) t += "\n全局快捷键：" + it.Hotkey;
        tip.SetToolTip(it.NameLbl, t + "\n（双击启动，长按拖动排序，右键更多）");
    }

    static string KeyName(Keys k)
    {
        if (k >= Keys.A && k <= Keys.Z) return k.ToString();
        if (k >= Keys.D0 && k <= Keys.D9) return ((int)k - (int)Keys.D0).ToString();
        if (k >= Keys.F1 && k <= Keys.F24) return k.ToString();
        switch (k)
        {
            case Keys.Return: return "Enter";
            case Keys.Escape: return "Esc";
            case Keys.Back: return "Backspace";
            case Keys.Prior: return "PageUp";
            case Keys.Next: return "PageDown";
            case Keys.Space: return "Space";
            case Keys.Tab: return "Tab";
            case Keys.Delete: return "Delete";
            case Keys.Insert: return "Insert";
            case Keys.Home: return "Home";
            case Keys.End: return "End";
            case Keys.Up: return "Up";
            case Keys.Down: return "Down";
            case Keys.Left: return "Left";
            case Keys.Right: return "Right";
            case Keys.PrintScreen: return "PrintScreen";
            case Keys.Oemcomma: return "Comma";
            case Keys.OemPeriod: return "Period";
            case Keys.OemMinus: return "Minus";
            case Keys.Oemplus: return "Plus";
            case Keys.Oem1: return "Semicolon";
            case Keys.Oem2: return "Slash";
            case Keys.Oem3: return "Backquote";
            case Keys.Oem4: return "LBracket";
            case Keys.Oem5: return "Backslash";
            case Keys.Oem6: return "RBracket";
            case Keys.Oem7: return "Quote";
        }
        return null;
    }

    // 添加 / 编辑“按键组合”启动项（it == null 表示新建）
    void KeysDialog(Item it)
    {
        bool isNew = it == null;
        busy = true;
        try
        {
            var f = new Form
            {
                Text = isNew ? "添加快捷键" : "编辑快捷键", Size = new Size(460, 275),
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, TopMost = true, KeyPreview = true
            };
            f.Font = new Font("Microsoft YaHei UI", 9f);
            var l1 = new Label { Text = "名称", Left = 12, Top = 16, Width = 40 };
            var n = new TextBox { Left = 56, Top = 12, Width = 370, Text = isNew ? "" : it.Name };
            var l2 = new Label { Text = "按键", Left = 12, Top = 50, Width = 40 };
            var keysBox = new TextBox { Left = 56, Top = 46, Width = 262, Text = isNew ? "" : it.Path.Substring(5) };
            var rec = new Button { Text = "录制", Left = 324, Top = 44, Width = 102 };
            var hint = new Label
            {
                Text = "多个按键用逗号隔开，如 Ctrl+K, Ctrl+C。点“录制”后直接按下组合键即可填入（Enter、Esc、Tab、Win 键请手动输入）。",
                Left = 56, Top = 72, Width = 370, Height = 34, ForeColor = Muted
            };
            var l3 = new Label { Text = "分组", Left = 12, Top = 118, Width = 40 };
            var cmb = MkGroupCombo(isNew ? "" : it.Group, 114);
            var l4 = new Label { Text = "快捷键", Left = 12, Top = 152, Width = 44 };
            var hk = MkHotkeyCombo(isNew ? "" : it.Hotkey, 148);
            var ok = new Button { Text = "确定", Left = 270, Top = 196, Width = 76 };
            var cancel = new Button { Text = "取消", Left = 350, Top = 196, Width = 76, DialogResult = DialogResult.Cancel };

            bool recording = false;
            rec.Click += delegate
            {
                recording = true;
                rec.Text = "请按下组合键…";
                keysBox.Focus();
            };
            f.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (!recording) return;
                e.Handled = true; e.SuppressKeyPress = true;
                Keys k = e.KeyCode;
                if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return;
                string kn = KeyName(k);
                if (kn == null) return;
                string chord = (e.Control ? "Ctrl+" : "") + (e.Alt ? "Alt+" : "") + (e.Shift ? "Shift+" : "") + kn;
                string cur = keysBox.Text.Trim().TrimEnd(new char[] { ',' }).Trim();
                keysBox.Text = cur.Length == 0 ? chord : cur + ", " + chord;
                recording = false;
                rec.Text = "录制";
            };
            ok.Click += delegate
            {
                if (ParseSpec(keysBox.Text.Trim()) == null)
                {
                    MessageBox.Show(f, "按键组合无法识别，请检查格式，例如 Ctrl+Alt+Shift+F12", "按键组合");
                    return;
                }
                f.DialogResult = DialogResult.OK;
            };
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.Controls.AddRange(new Control[] { l1, n, l2, keysBox, rec, hint, l3, cmb, l4, hk, ok, cancel });
            if (f.ShowDialog() != DialogResult.OK) return;

            string spec = keysBox.Text.Trim();
            string name = n.Text.Trim().Replace("|", " ");
            if (name.Length == 0) name = spec;
            string ng = NormGroup(cmb.Text);
            EnsureGroup(ng);
            string hkv = HkFromCombo(hk.Text);
            if (isNew) AddItem(name, "keys:" + spec, false, ng, hkv);
            else
            {
                it.Name = name; it.Path = "keys:" + spec; it.Group = ng; it.Hotkey = hkv;
                UpdateTip(it);
            }
            Save(); ResizePopup(); Refresh_();
        }
        finally { busy = false; }
    }

    // ================= 长按分组标签拖动排序 =================
    // 返回 true 表示这一拍由标签排序占用（正在判断长按或正在拖动）
    bool ProcessTabReorder(Point c)
    {
        bool left = Control.MouseButtons == MouseButtons.Left;
        if (!tabDragging)
        {
            if (pressTab == null) return false;
            if (!left) { pressTab = null; return false; }
            if (Math.Abs(c.X - pressTabPos.X) > 6 || Math.Abs(c.Y - pressTabPos.Y) > 6) { pressTab = null; return false; }
            if (Environment.TickCount - pressTabTime >= 350)
            {
                tabDragging = true;
                dragTab = pressTab;
                pressTab = null;
                tabDropKey = null;
                popup.Cursor = Cursors.SizeAll;
                StyleTabs();
            }
            return true;
        }
        if (!left) { FinishTabReorder(); return true; }
        UpdateTabDrop(c);
        return true;
    }

    // 鼠标在哪个标签的左半/右半，就插在它前面/后面；悬在“未分组”上 = 放到所有分组最前面
    void UpdateTabDrop(Point c)
    {
        GroupTab over = null;
        foreach (var kv in tabs)
        {
            var lbl = kv.Value.Lbl;
            if (lbl.Visible && lbl.RectangleToScreen(lbl.ClientRectangle).Contains(c)) { over = kv.Value; break; }
        }
        if (over == null || over.Key == dragTab) return;       // 不在任何标签上：保持上一次的位置

        string refKey;
        bool after;
        if (over.Key.Length == 0)
        {
            if (groups.Count == 0) return;
            refKey = groups[0]; after = false;
        }
        else
        {
            refKey = over.Key;
            var r = over.Lbl.RectangleToScreen(over.Lbl.ClientRectangle);
            after = c.X >= r.Left + r.Width / 2;
        }
        tabDropKey = refKey; tabDropAfter = after;

        GroupTab rt;
        if (!tabs.TryGetValue(refKey, out rt)) return;
        if (tabLine == null)
        {
            tabLine = new Panel { BackColor = Accent, Width = 3, Height = 26 };
            popup.TabBar.Controls.Add(tabLine);
        }
        tabLine.Location = new Point(after ? rt.Lbl.Right + 1 : rt.Lbl.Left - 3, rt.Lbl.Top);
        tabLine.Visible = true;
        tabLine.BringToFront();
    }

    void FinishTabReorder()
    {
        tabDragging = false;
        string d = dragTab;
        dragTab = null;
        popup.Cursor = Cursors.Default;
        if (tabLine != null) tabLine.Visible = false;
        suppressTabClick = true;                               // 松手时不要当成“点击了标签”
        if (d != null && tabDropKey != null && tabDropKey != d && groups.Contains(d))
        {
            groups.Remove(d);
            int idx = groups.IndexOf(tabDropKey);
            if (idx < 0) groups.Add(d);
            else groups.Insert(tabDropAfter ? idx + 1 : idx, d);
            Save();
            ResizePopup();
        }
        tabDropKey = null;
        Refresh_();
    }

    // ================= 长按拖动排序 =================
    void PressItem(Item it, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        pressItem = it;
        pressTime = Environment.TickCount;
        pressPos = Cursor.Position;
    }

    // 每个定时器周期调用：按住约 0.35 秒不动 → 进入拖动；松开 → 落下
    void ProcessReorder(Point c)
    {
        if (ProcessTabReorder(c)) return;
        bool left = Control.MouseButtons == MouseButtons.Left;
        if (!reordering)
        {
            if (pressItem == null) return;
            if (!left) { pressItem = null; return; }
            if (Math.Abs(c.X - pressPos.X) > 6 || Math.Abs(c.Y - pressPos.Y) > 6) { pressItem = null; return; }
            if (Environment.TickCount - pressTime >= 350)
            {
                reordering = true;
                dragItem = pressItem;
                pressItem = null;
                dragItem.Row.BackColor = Color.FromArgb(219, 234, 254);
                popup.Cursor = Cursors.SizeAll;
            }
            return;
        }
        if (!left) { FinishReorder(); return; }

        var pt = popup.Host.PointToClient(c);
        if (pt.Y < 24)
            popup.Host.AutoScrollPosition = new Point(0, Math.Max(0, -popup.Host.AutoScrollPosition.Y - 14));
        else if (pt.Y > popup.Host.ClientSize.Height - 24)
            popup.Host.AutoScrollPosition = new Point(0, -popup.Host.AutoScrollPosition.Y + 14);
        UpdateDrop(c);
    }

    // 根据鼠标位置算出“落在哪个分组、哪一项之前”：悬在某个标签上 = 放进那个分组；在列表里 = 当前分组里的位置
    void UpdateDrop(Point c)
    {
        string over = null;
        foreach (var kv in tabs)
        {
            var lbl = kv.Value.Lbl;
            if (lbl.Visible && lbl.RectangleToScreen(lbl.ClientRectangle).Contains(c)) { over = kv.Key; break; }
        }
        if (over != null)
        {
            dragHot = over;
            dropGroup = over; dropBefore = null;
            if (dropLine != null) dropLine.Visible = false;
            StyleTabs();
            return;
        }
        dragHot = null;

        var pt = popup.Host.PointToClient(c);
        string group = groups.Count > 0 ? curTab : "";
        Item before = null;
        int lineY = 6;
        foreach (var it in ItemsIn(group))
        {
            if (it == dragItem) continue;
            if (pt.Y < it.Row.Top + it.Row.Height / 2) { before = it; lineY = it.Row.Top - 2; break; }
            lineY = it.Row.Bottom + 1;
        }
        dropGroup = group; dropBefore = before;

        if (dropLine == null)
        {
            dropLine = new Panel { BackColor = Accent, Height = 3 };
            popup.Host.Controls.Add(dropLine);
        }
        dropLine.SetBounds(8, lineY, Math.Max(popup.Host.ClientSize.Width - 16, 100), 3);
        dropLine.Visible = true;
        dropLine.BringToFront();
        StyleTabs();
    }

    void FinishReorder()
    {
        reordering = false;
        var d = dragItem;
        dragItem = null;
        dragHot = null;
        if (d != null) d.Row.BackColor = Color.White;
        if (dropLine != null) dropLine.Visible = false;
        popup.Cursor = Cursors.Default;
        if (d != null && dropGroup != null) ApplyDrop(d);
        dropGroup = null; dropBefore = null;
        StyleTabs();
    }

    void ApplyDrop(Item d)
    {
        string g = dropGroup;
        Item before = dropBefore;
        if (before == d) return;
        items.Remove(d);
        d.Group = g;
        int idx;
        if (before != null && items.Contains(before)) idx = items.IndexOf(before);
        else
        {
            idx = -1;
            for (int i = 0; i < items.Count; i++) if (items[i].Group == g) idx = i;
            idx = idx >= 0 ? idx + 1 : items.Count;
        }
        items.Insert(idx, d);
        Save(); ResizePopup(); Refresh_();
    }

    // ================= 分组 =================
    static string NormGroup(string g)
    {
        if (g == null) return "";
        g = g.Trim().Replace("|", " ").Replace("=", " ").Replace("\r", " ").Replace("\n", " ");
        if (g == "未分组" || g == "*") return "";
        return g;
    }

    void EnsureGroup(string g)
    {
        if (g.Length > 0 && !groups.Contains(g)) groups.Add(g);
    }

    List<Item> ItemsIn(string g)
    {
        var r = new List<Item>();
        foreach (var it in items) if (it.Group == g) r.Add(it);
        return r;
    }


    void SelectTab(string g)
    {
        curTab = g;
        Save();
        ResizePopup();
        Refresh_();
    }

    void NewGroup()
    {
        string g = NormGroup(Prompt("新建分组", "分组名称", ""));
        if (g.Length == 0) return;
        EnsureGroup(g);
        curTab = g;
        Save(); ResizePopup(); Refresh_();
    }

    void RenameGroup(string old)
    {
        string g = NormGroup(Prompt("重命名分组", "新名称", old));
        if (g.Length == 0 || g == old) return;
        if (groups.Contains(g))
        {
            Msg("已经有叫“" + g + "”的分组了。", "重命名分组", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        int idx = groups.IndexOf(old);
        if (idx >= 0) groups[idx] = g;
        foreach (var it in items) if (it.Group == old) it.Group = g;
        if (curTab == old) curTab = g;
        Save(); ResizePopup(); Refresh_();
    }

    void DeleteGroup(string g)
    {
        int n = ItemsIn(g).Count;
        string tail = n > 0 ? "\n里面的 " + n + " 个项目会回到“未分组”，不会被删除。" : "";
        if (Msg("删除分组“" + g + "”？" + tail, "删除分组", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        foreach (var it in items) if (it.Group == g) it.Group = "";
        groups.Remove(g);
        if (curTab == g) curTab = "";
        Save(); ResizePopup(); Refresh_();
    }

    void StartGroup(string g)
    {
        foreach (var it in ItemsIn(g)) if (it.Count == 0 && !IsKeys(it)) Run(it);     // 已在运行的不重复启动
    }

    void StopGroup(string g)
    {
        foreach (var it in ItemsIn(g)) if (it.Count > 0) Kill(it, false);
    }

    void MoveTo(Item it, string g)
    {
        g = NormGroup(g);
        EnsureGroup(g);
        it.Group = g;
        Save(); ResizePopup(); Refresh_();
    }

    void BuildMoveMenu(ToolStripMenuItem parent, Item it)
    {
        parent.DropDownItems.Clear();
        var none = new ToolStripMenuItem("未分组") { Checked = it.Group.Length == 0 };
        none.Click += delegate { MoveTo(it, ""); };
        parent.DropDownItems.Add(none);
        foreach (var g0 in groups)
        {
            string g = g0;
            var mi = new ToolStripMenuItem(g) { Checked = it.Group == g };
            mi.Click += delegate { MoveTo(it, g); };
            parent.DropDownItems.Add(mi);
        }
        parent.DropDownItems.Add(new ToolStripSeparator());
        parent.DropDownItems.Add("新建分组并移入…").Click += delegate
        {
            string ng = NormGroup(Prompt("新建分组", "分组名称", ""));
            if (ng.Length > 0) MoveTo(it, ng);
        };
    }

    ContextMenuStrip MkMenu()
    {
        var m = new ContextMenuStrip();
        m.Opened += delegate { menuOpen++; };
        m.Closed += delegate { if (menuOpen > 0) menuOpen--; };
        return m;
    }

    ComboBox MkGroupCombo(string init, int top = 80)
    {
        var c = new ComboBox { Left = 56, Top = top, Width = 370, DropDownStyle = ComboBoxStyle.DropDown };
        c.Items.Add("未分组");
        foreach (var g in groups) c.Items.Add(g);
        c.Text = init.Length == 0 ? "未分组" : init;
        tip.SetToolTip(c, "从列表选择，或直接输入新的分组名");
        return c;
    }

    // ================= 列表项 =================
    static Button MkBtn(string text, Color back, Color fore, int w, int h)
    {
        var b = new Button
        {
            Text = text, Width = w, Height = h, FlatStyle = FlatStyle.Flat,
            BackColor = back, ForeColor = fore, Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false, Font = new Font("Microsoft YaHei UI", 8f)
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    static void SetBtn(Button b, bool on, Color backOn, Color foreOn)
    {
        b.Enabled = on;
        b.BackColor = on ? backOn : OffBg;
        b.ForeColor = on ? foreOn : OffFg;
        b.Cursor = on ? Cursors.Hand : Cursors.Default;
    }

    void AddItem(string name, string path, bool admin = false, string group = "", string hotkey = "", string web = "")
    {
        var it = new Item { Name = name, Path = path, Admin = admin, Group = NormGroup(group), Hotkey = (hotkey ?? "").Trim(), Web = (web ?? "").Trim() };
        EnsureGroup(it.Group);
        if (!loading) curTab = it.Group;

        it.Row = new Panel { Height = 32, BackColor = Color.White };
        it.Dot = new Label
        {
            Text = "●", ForeColor = OffFg, AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Microsoft YaHei UI", 8f)
        };
        it.NameLbl = new Label { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Cursor = Cursors.Hand };
        it.Start = MkBtn("▶", Accent, Color.White, 30, 24);
        it.Stop = MkBtn("■", DangerBg, Danger, 30, 24);
        it.Start.Click += delegate { Run(it); };
        it.Stop.Click += delegate { Kill(it, false); };
        it.NameLbl.DoubleClick += delegate { Run(it); };
        // 长按拖动排序：按下时只记录，是否进入拖动由定时器判断
        MouseEventHandler press = delegate (object s, MouseEventArgs e) { PressItem(it, e); };
        it.Row.MouseDown += press; it.NameLbl.MouseDown += press; it.Dot.MouseDown += press;

        UpdateTip(it);
        tip.SetToolTip(it.Start, "启动");
        tip.SetToolTip(it.Stop, "关闭");

        var menu = MkMenu();
        menu.Items.Add("编辑…").Click += delegate { if (IsKeys(it)) KeysDialog(it); else if (IsWeb(it)) WebDialog(it); else EditItem(it); };
        var moveMi = new ToolStripMenuItem("移动到分组");
        menu.Opening += delegate { BuildMoveMenu(moveMi, it); };
        menu.Items.Add(moveMi);
        var adminMi = new ToolStripMenuItem("以管理员身份运行");
        adminMi.Click += delegate { it.Admin = !it.Admin; Save(); Refresh_(); };
        menu.Opening += delegate { adminMi.Checked = it.Admin; };
        menu.Items.Add(adminMi);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭最近启动的一个").Click += delegate { Kill(it, true); };
        menu.Items.Add("关闭全部").Click += delegate { Kill(it, false); };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("移除此项").Click += delegate
        {
            Kill(it, false);
            popup.Host.Controls.Remove(it.Row);
            items.Remove(it); Save(); ResizePopup();
        };
        it.Row.ContextMenuStrip = menu;
        it.Dot.ContextMenuStrip = menu;
        it.NameLbl.ContextMenuStrip = menu;

        it.Row.Controls.Add(it.Dot); it.Row.Controls.Add(it.NameLbl);
        it.Row.Controls.Add(it.Start); it.Row.Controls.Add(it.Stop);
        popup.Host.Controls.Add(it.Row);
        items.Add(it);
        Layout_();
        Refresh_();
    }

    // 编辑：名称、路径、是否管理员，一个对话框里改完
    void EditItem(Item it)
    {
        busy = true;
        try
        {
            var f = new Form
            {
                Text = "编辑", Size = new Size(460, 275), FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, TopMost = true
            };
            f.Font = new Font("Microsoft YaHei UI", 9f);
            var l1 = new Label { Text = "名称", Left = 12, Top = 16, Width = 40 };
            var n = new TextBox { Left = 56, Top = 12, Width = 370, Text = it.Name };
            var l2 = new Label { Text = "路径", Left = 12, Top = 50, Width = 40 };
            var p = new TextBox { Left = 56, Top = 46, Width = 300, Text = it.Path };
            var b = new Button { Text = "浏览", Left = 362, Top = 44, Width = 64 };
            var l3 = new Label { Text = "分组", Left = 12, Top = 84, Width = 40 };
            var cmb = MkGroupCombo(it.Group);
            var l4 = new Label { Text = "快捷键", Left = 12, Top = 118, Width = 44 };
            var hk = MkHotkeyCombo(it.Hotkey, 114);
            var adm = new CheckBox { Text = "以管理员身份运行（启动时会弹出 UAC 确认）", Left = 56, Top = 148, Width = 370, Checked = it.Admin };
            var ok = new Button { Text = "确定", Left = 270, Top = 186, Width = 76, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", Left = 350, Top = 186, Width = 76, DialogResult = DialogResult.Cancel };
            b.Click += delegate
            {
                var d = new OpenFileDialog { Filter = "脚本/程序|*.ps1;*.bat;*.cmd;*.exe|所有文件|*.*" };
                try { string cur = System.IO.Path.GetDirectoryName(p.Text.Trim().Trim(new char[] { '"' })); if (Directory.Exists(cur)) d.InitialDirectory = cur; } catch { }
                if (d.ShowDialog() == DialogResult.OK) p.Text = d.FileName;
            };
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.Controls.AddRange(new Control[] { l1, n, l2, p, b, l3, cmb, l4, hk, adm, ok, cancel });
            if (f.ShowDialog() != DialogResult.OK) return;

            string path = p.Text.Trim().Trim(new char[] { '"' });
            if (path.Length == 0) return;
            string name = n.Text.Trim().Replace("|", " ");
            if (name.Length == 0) name = System.IO.Path.GetFileNameWithoutExtension(path);
            it.Name = name; it.Path = path; it.Admin = adm.Checked;
            string ng = NormGroup(cmb.Text);
            EnsureGroup(ng);
            it.Group = ng;
            it.Hotkey = HkFromCombo(hk.Text);
            UpdateTip(it);
            Save();
            ResizePopup();
            Refresh_();
        }
        finally { busy = false; }
    }

    int PlaceRow(Item it, int y, int w, int indent)
    {
        int ww = w - indent;
        it.Row.SetBounds(4 + indent, y, ww, 32);
        it.Dot.SetBounds(2, 4, 20, 24);
        it.NameLbl.SetBounds(24, 4, Math.Max(ww - 24 - 30 - 30 - 12, 40), 24);
        it.Start.SetBounds(ww - 30 - 4 - 30 - 4, 4, 30, 24);
        it.Stop.SetBounds(ww - 30 - 4, 4, 30, 24);
        return y + 34;
    }

    GroupTab GetTab(string key)
    {
        GroupTab t;
        if (tabs.TryGetValue(key, out t)) return t;
        t = new GroupTab();
        t.Key = key;
        t.Lbl = new Label
        {
            Text = key.Length == 0 ? "未分组" : key, TextAlign = ContentAlignment.MiddleCenter,
            Height = 26, Cursor = Cursors.Hand, Font = TabFont, BackColor = OffBg
        };
        string k = key;
        t.Lbl.MouseClick += delegate (object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && !suppressTabClick) SelectTab(k);
        };
        t.Lbl.MouseDown += delegate (object s, MouseEventArgs e)
        {
            suppressTabClick = false;
            if (e.Button == MouseButtons.Left && k.Length > 0)      // “未分组”固定在最前，不能拖
            {
                pressTab = k;
                pressTabTime = Environment.TickCount;
                pressTabPos = Cursor.Position;
            }
        };
        var m = MkMenu();
        m.Items.Add("启动整组").Click += delegate { StartGroup(k); };
        m.Items.Add("关闭整组").Click += delegate { StopGroup(k); };
        m.Items.Add(new ToolStripSeparator());
        if (k == TempGroup)
        {
            m.Items.Add("清空临时分组…").Click += delegate { ClearTemp(); };
            m.Items.Add(new ToolStripSeparator());
        }
        else if (k.Length > 0)
        {
            m.Items.Add("重命名分组…").Click += delegate { RenameGroup(k); };
            m.Items.Add("删除分组…").Click += delegate { DeleteGroup(k); };
            m.Items.Add(new ToolStripSeparator());
        }
        m.Items.Add("新建分组…").Click += delegate { NewGroup(); };
        t.Lbl.ContextMenuStrip = m;
        popup.TabBar.Controls.Add(t.Lbl);
        tabs[key] = t;
        return t;
    }

    // 顶部横排标签：放不下就自动换行，返回标签栏高度
    int LayoutTabs()
    {
        var keys = new List<string>();
        if (ItemsIn("").Count > 0) keys.Add("");
        foreach (var g in groups) keys.Add(g);
        if (!keys.Contains(curTab)) curTab = keys.Count > 0 ? keys[0] : "";

        if (plusTab == null)
        {
            plusTab = new Label
            {
                Text = "＋", TextAlign = ContentAlignment.MiddleCenter, Height = 26, Cursor = Cursors.Hand,
                Font = TabFont, BackColor = Color.White, ForeColor = Muted
            };
            plusTab.MouseClick += delegate (object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) NewGroup();
            };
            tip.SetToolTip(plusTab, "新建分组");
            popup.TabBar.Controls.Add(plusTab);
        }

        int w = Math.Max(popup.ClientSize.Width - 2, 200);
        foreach (var kv in tabs) kv.Value.Lbl.Visible = keys.Contains(kv.Key);
        int x = 4, y = 4;
        foreach (var k in keys)
        {
            var t = GetTab(k);
            int tw = Math.Min(TextRenderer.MeasureText(t.Lbl.Text, TabFont).Width + 20, w - 8);
            if (x + tw > w - 4 && x > 4) { x = 4; y += 30; }
            t.Lbl.SetBounds(x, y, tw, 26);
            x += tw + 4;
        }
        if (x + 28 > w - 4 && x > 4) { x = 4; y += 30; }
        plusTab.SetBounds(x, y, 28, 26);
        int h = y + 26 + 6;
        if (popup.TabBar.Height != h) popup.TabBar.Height = h;
        return h;
    }

    // 标签配色：选中 = 蓝底白字；组里有项目在运行 = 绿字；拖动项目悬在它上面 = 浅蓝
    void StyleTabs()
    {
        foreach (var kv in tabs)
        {
            int run = 0;
            foreach (var mi in ItemsIn(kv.Key)) if (mi.Count > 0) run++;
            bool sel = kv.Key == curTab;
            bool hot = reordering && dragHot != null && dragHot == kv.Key;
            bool lifted = tabDragging && dragTab == kv.Key;
            kv.Value.Lbl.BackColor = lifted ? Color.FromArgb(147, 197, 253) : (hot ? Color.FromArgb(191, 219, 254) : (sel ? Accent : OffBg));
            kv.Value.Lbl.ForeColor = sel ? Color.White : (run > 0 ? Green : Color.FromArgb(55, 65, 81));
        }
    }

    // 排版：没有分组时和以前一样；有分组时按“未分组 → 各分组”依次排列，折叠的分组只显示标题
    int Layout_()
    {
        bool hasGroups = groups.Count > 0;
        popup.TabBar.Visible = hasGroups;
        int tabH = hasGroups ? LayoutTabs() : 0;
        bool emptyView = items.Count == 0 && !hasGroups;
        bool emptyGroup = hasGroups && ItemsIn(curTab).Count == 0;
        popup.Empty.Visible = emptyView || emptyGroup;
        if (emptyGroup) popup.Empty.Text = "这个分组还是空的\n把项目拖到上面的标签里，\n或右键项目选“移动到分组”";
        else popup.Empty.Text = "还没有项目\n把文件拖到小方块上，\n或在托盘菜单里选“添加项目”";

        int y = 6;
        int w = Math.Max(popup.Host.ClientSize.Width - 8, 200);
        foreach (var it in items)
        {
            bool vis = !hasGroups || it.Group == curTab;
            it.Row.Visible = vis;
            if (vis) y = PlaceRow(it, y, w, 0);
        }
        if (emptyGroup) y = 70;
        return y + tabH;
    }

    void Refresh_()
    {
        int total = 0;
        foreach (var it in items)
        {
            int n = it.Count;
            total += n;
            it.NameLbl.Text = (IsKeys(it) ? "⌨ " : (IsWeb(it) ? "↗ " : "")) + it.Name + WebTag(it) + (it.Admin && !IsKeys(it) && !IsWeb(it) ? "（管理员）" : "") + (n > 1 ? "  ×" + n : "");
            it.Dot.ForeColor = n > 0 ? Green : OffFg;
            it.NameLbl.ForeColor = n > 0 ? Green : SystemColors.ControlText;
            SetBtn(it.Start, multi || n == 0, Accent, Color.White);
            SetBtn(it.Stop, n > 0, DangerBg, Danger);
        }
        StyleTabs();
        if (total != running) { running = total; UpdateSkin(); }
        tray.Text = total > 0 ? "启动器 · 运行中 " + total : "启动器";
    }

    // ================= 启动 / 关闭 =================
    void Run(Item it)
    {
        if (IsKeys(it)) { RunKeys(it, false); return; }
        if (IsWeb(it)) { RunWeb(it); return; }
        if (!multi && it.Count > 0) return;
        try
        {
            var psi = new ProcessStartInfo();
            string ext = System.IO.Path.GetExtension(it.Path).ToLowerInvariant();
            psi.WorkingDirectory = System.IO.Path.GetDirectoryName(it.Path);
            psi.UseShellExecute = true;
            if (it.Admin) psi.Verb = "runas";      // 弹出 UAC 确认
            if (ext == ".ps1")
            {
                psi.FileName = "powershell.exe";
                psi.Arguments = "-NoProfile -ExecutionPolicy Bypass " + (keep ? "-NoExit " : "")
                              + "-File \"" + it.Path + "\"";
            }
            else if (ext == ".bat" || ext == ".cmd")
            {
                psi.FileName = "cmd.exe";
                psi.Arguments = (keep ? "/k" : "/c") + " \"\"" + it.Path + "\"\"";
            }
            else psi.FileName = it.Path;
            var p = Process.Start(psi);
            if (p != null) it.Procs.Add(p);
        }
        catch (System.ComponentModel.Win32Exception wex)
        {
            if (wex.NativeErrorCode != 1223)      // 1223 = 用户在 UAC 里点了“否”，不用提示
                Msg(wex.Message, "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex) { Msg(ex.Message, "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        Refresh_();
    }

    void Kill(Item it, bool lastOnly)
    {
        if (it.Count == 0) return;
        var targets = new List<Process>();
        if (lastOnly) targets.Add(it.Procs[it.Procs.Count - 1]);
        else targets.AddRange(it.Procs);
        if (it.Admin)
        {
            // 提权进程只有提权的 taskkill 才结束得了：把所有进程号合并成一次，只弹一次 UAC
            var args = new StringBuilder();
            foreach (var p in targets) args.Append("/PID " + p.Id + " ");
            args.Append("/T /F");
            try
            {
                var k = Process.Start(new ProcessStartInfo("taskkill", args.ToString())
                    { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                if (k != null) k.WaitForExit(5000);
            }
            catch (System.ComponentModel.Win32Exception) { }   // 用户取消了 UAC，保持运行状态
            catch { }
        }
        else
        {
            foreach (var p in targets)
            {
                try
                {
                    // 连同子进程（如 ssh）一起结束
                    var k = Process.Start(new ProcessStartInfo("taskkill", "/PID " + p.Id + " /T /F")
                        { CreateNoWindow = true, UseShellExecute = false });
                    k.WaitForExit(3000);
                }
                catch { try { p.Kill(); } catch { } }
            }
        }
        Refresh_();
    }

    // ================= 托盘菜单（其他功能都在这里） =================
    ToolStripMenuItem MenuForItem(Item it)
    {
        int n = it.Count;
        string pre = IsKeys(it) ? "⌨ " : (IsWeb(it) ? "↗ " : (n > 0 ? "● " : "○ "));
        var mi = new ToolStripMenuItem(pre + it.Name + WebTag(it) + (it.Admin && !IsKeys(it) && !IsWeb(it) ? "（管理员）" : "") + (n > 1 ? "  ×" + n : ""));
        mi.ToolTipText = it.Path;
        mi.Enabled = multi || n == 0;
        mi.Click += delegate { Run(it); };
        return mi;
    }

    void BuildTrayMenu()
    {
        trayMenu.Items.Clear();
        trayMenu.Items.Add("打开列表").Click += delegate { shown = true; leaveTick = 0; ShowList(); };
        trayMenu.Items.Add(Visible ? "隐藏小方块" : "显示小方块").Click += delegate
        {
            if (Visible) { popup.Hide(); Hide(); }
            else { Show(); shown = true; leaveTick = -30; Location = Calc(true).Location; }
        };
        trayMenu.Items.Add(new ToolStripSeparator());

        bool any = false;
        foreach (var it0 in items) if (it0.Count > 0) any = true;
        foreach (var it0 in ItemsIn("")) trayMenu.Items.Add(MenuForItem(it0));
        foreach (var g0 in groups)
        {
            string g = g0;
            var members = ItemsIn(g);
            int run = 0;
            foreach (var mb in members) if (mb.Count > 0) run++;
            var gm = new ToolStripMenuItem((run > 0 ? "● " : "○ ") + g + "（" + members.Count + "）");
            foreach (var mb in members) gm.DropDownItems.Add(MenuForItem(mb));
            if (members.Count > 0) gm.DropDownItems.Add(new ToolStripSeparator());
            var sa = new ToolStripMenuItem("启动整组") { Enabled = members.Count > 0 };
            sa.Click += delegate { StartGroup(g); };
            var st = new ToolStripMenuItem("关闭整组") { Enabled = run > 0 };
            st.Click += delegate { StopGroup(g); };
            gm.DropDownItems.Add(sa); gm.DropDownItems.Add(st);
            trayMenu.Items.Add(gm);
        }
        if (items.Count > 0 || groups.Count > 0) trayMenu.Items.Add(new ToolStripSeparator());

        trayMenu.Items.Add("＋ 添加项目…").Click += delegate { AddDialog(); };
        trayMenu.Items.Add("＋ 添加网页…").Click += delegate { WebDialog(null); };
        trayMenu.Items.Add("＋ 添加快捷键…").Click += delegate { KeysDialog(null); };
        trayMenu.Items.Add("＋ 新建分组…").Click += delegate { NewGroup(); };
        trayMenu.Items.Add(new ToolStripSeparator());

        var o1 = new ToolStripMenuItem("结束后保持窗口（防闪退）") { Checked = keep };
        o1.Click += delegate { keep = !keep; Save(); };
        var o2 = new ToolStripMenuItem("允许多开") { Checked = multi };
        o2.Click += delegate { multi = !multi; Save(); Refresh_(); };
        var o3 = new ToolStripMenuItem("启动时检查更新") { Checked = autoUpdate };
        o3.Click += delegate { autoUpdate = !autoUpdate; Save(); };
        var o4 = new ToolStripMenuItem("开机自启动") { Checked = IsAutoStart() };
        o4.Click += delegate { SetAutoStart(!IsAutoStart()); };
        var o5 = new ToolStripMenuItem("始终置顶") { Checked = alwaysTop };
        o5.Click += delegate { alwaysTop = !alwaysTop; ApplyTopMost(); Save(); };
        var hkm = new ToolStripMenuItem("呼出列表快捷键");
        foreach (var ps in new string[] { "Ctrl+Alt+L", "Ctrl+Alt+Space", "Ctrl+Shift+Space", "Ctrl+Alt+Q", "" })
        {
            string pv = ps;
            var pi = new ToolStripMenuItem(pv.Length == 0 ? "关闭" : pv) { Checked = listKey == pv };
            pi.Click += delegate { listKey = pv; Save(); };
            hkm.DropDownItems.Add(pi);
        }
        trayMenu.Items.Add(o1); trayMenu.Items.Add(o2); trayMenu.Items.Add(o3); trayMenu.Items.Add(o4);
        trayMenu.Items.Add(o5); trayMenu.Items.Add(hkm);
        trayMenu.Items.Add(new ToolStripSeparator());

        trayMenu.Items.Add("检查更新").Click += delegate { CheckUpdate(false); };
        var ver = trayMenu.Items.Add("版本 v" + AppInfo.Version);
        ver.Enabled = false;
        var closeAll = trayMenu.Items.Add("关闭全部运行项");
        closeAll.Enabled = any;
        closeAll.Click += delegate { foreach (var it in items) Kill(it, false); };
        trayMenu.Items.Add("退出").Click += delegate { ExitApp(); };
    }

    // ================= 开机自启动（当前用户，写入注册表 Run） =================
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "LoflaLauncher";

    static bool IsAutoStart()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }
        catch { return false; }
    }

    void SetAutoStart(bool on)
    {
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(RunName, false);
            }
        }
        catch (Exception ex)
        {
            Msg("设置开机自启动失败：" + ex.Message, "开机自启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void ExitApp()
    {
        exiting = true;
        timer.Stop();
        popup.Hide();
        tray.Visible = false;
        tray.Dispose();
        Application.Exit();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            return;
        }
        tray.Visible = false;
        base.OnFormClosing(e);
    }

    // ================= 程序内更新（GitHub Releases） =================
    // 发布时：新建 Release，tag 形如 v1.2.1，并上传编译好的 exe 作为附件
    void CheckUpdate(bool silent)
    {
        if (updating) return;
        if (AppInfo.Repo.StartsWith("YOUR_", StringComparison.Ordinal))
        {
            if (!silent) Msg("更新功能暂不可用：程序未设置更新来源。", "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!silent) tray.ShowBalloonTip(1500, "启动器", "正在检查更新…", ToolTipIcon.Info);
        ThreadPool.QueueUserWorkItem(delegate
        {
            string latest = null, url = null, err = null;
            try
            {
                var wc = NewClient();
                string json = wc.DownloadString("https://api.github.com/repos/" + AppInfo.Repo + "/releases/latest");
                var tm = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?([0-9][0-9.]*)\"");
                var um = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+\\.exe)\"");
                if (tm.Success) latest = tm.Groups[1].Value;
                if (um.Success) url = um.Groups[1].Value;
                if (latest == null || url == null) err = "最新 Release 里没有找到版本号或 exe 附件。";
            }
            catch (Exception ex) { err = ex.Message; }
            try { BeginInvoke(new Action(delegate { OnCheckDone(silent, latest, url, err); })); } catch { }
        });
    }

    void OnCheckDone(bool silent, string latest, string url, string err)
    {
        if (err != null)
        {
            if (!silent) Msg("检查更新失败：" + err, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Version cur = new Version(AppInfo.Version), nw;
        try { nw = new Version(latest); } catch { return; }
        if (nw > cur)
        {
            if (Msg("发现新版本 v" + latest + "（当前 v" + AppInfo.Version + "），是否立即更新？\n更新后会自动重启。",
                "发现新版本", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                DoUpdate(url);
        }
        else if (!silent)
            Msg("当前已是最新版本（v" + AppInfo.Version + "）。", "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void DoUpdate(string url)
    {
        updating = true;
        tray.ShowBalloonTip(2000, "启动器", "正在下载更新…", ToolTipIcon.Info);
        string cur = Application.ExecutablePath;
        string tmp = cur + ".new";
        ThreadPool.QueueUserWorkItem(delegate
        {
            string err = null;
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
                NewClient().DownloadFile(url, tmp);
                var fi = new FileInfo(tmp);
                bool ok = fi.Length > 10240;
                if (ok)
                {
                    using (var fs = File.OpenRead(tmp)) ok = fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
                }
                if (!ok) err = "下载的文件不是有效的程序。";
            }
            catch (Exception ex) { err = ex.Message; }
            try { BeginInvoke(new Action(delegate { ApplyUpdate(tmp, err); })); } catch { }
        });
    }

    void ApplyUpdate(string tmp, string err)
    {
        updating = false;
        if (err != null)
        {
            try { File.Delete(tmp); } catch { }
            Msg("更新失败：" + err, "更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string cur = Application.ExecutablePath;
        string old = cur + ".old";
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(cur, old);          // 运行中的 exe 可以改名，但不能覆盖
            File.Move(tmp, cur);
            Process.Start(new ProcessStartInfo(cur, "--restart") { UseShellExecute = false });
            ExitApp();
        }
        catch (Exception ex)
        {
            try { if (!File.Exists(cur) && File.Exists(old)) File.Move(old, cur); } catch { }
            Msg("替换程序失败：" + ex.Message, "更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    static WebClient NewClient()
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;   // TLS 1.2
        var wc = new WebClient { Encoding = Encoding.UTF8 };
        wc.Headers["User-Agent"] = "Lofla-Launcher/" + AppInfo.Version;
        return wc;
    }

    static void CleanOld()
    {
        try
        {
            string old = Application.ExecutablePath + ".old";
            if (File.Exists(old)) File.Delete(old);
            string nw = Application.ExecutablePath + ".new";
            if (File.Exists(nw)) File.Delete(nw);
        }
        catch { }
    }

    // ================= 对话框 =================
    // 小方块贴在屏幕边缘，对话框统一居中、置顶显示
    DialogResult Msg(string text, string caption, MessageBoxButtons b, MessageBoxIcon i)
    {
        busy = true;
        try
        {
            using (var o = new Form
            {
                TopMost = true, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterScreen,
                Size = new Size(1, 1), Opacity = 0, FormBorderStyle = FormBorderStyle.None
            })
            {
                o.Show();
                return MessageBox.Show(o, text, caption, b, i);
            }
        }
        finally { busy = false; }
    }

    string Prompt(string title, string label, string init)
    {
        busy = true;
        try
        {
            var f = new Form
            {
                Text = title, Size = new Size(400, 150), FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, TopMost = true
            };
            f.Font = new Font("Microsoft YaHei UI", 9f);
            var l = new Label { Text = label, Left = 14, Top = 18, Width = 60 };
            var t = new TextBox { Left = 78, Top = 14, Width = 290, Text = init };
            var ok = new Button { Text = "确定", Left = 208, Top = 58, Width = 76, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", Left = 292, Top = 58, Width = 76, DialogResult = DialogResult.Cancel };
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.Controls.AddRange(new Control[] { l, t, ok, cancel });
            f.Shown += delegate { t.SelectAll(); t.Focus(); };
            return f.ShowDialog() == DialogResult.OK ? t.Text : null;
        }
        finally { busy = false; }
    }

    void AddDialog()
    {
        busy = true;
        try
        {
            var f = new Form
            {
                Text = "添加", Size = new Size(460, 275), FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, TopMost = true
            };
            f.Font = new Font("Microsoft YaHei UI", 9f);
            var l1 = new Label { Text = "名称", Left = 12, Top = 16, Width = 40 };
            var n = new TextBox { Left = 56, Top = 12, Width = 370 };
            var l2 = new Label { Text = "路径", Left = 12, Top = 50, Width = 40 };
            var p = new TextBox { Left = 56, Top = 46, Width = 300 };
            var b = new Button { Text = "浏览", Left = 362, Top = 44, Width = 64 };
            var l3 = new Label { Text = "分组", Left = 12, Top = 84, Width = 40 };
            var cmb = MkGroupCombo("");
            var l4 = new Label { Text = "快捷键", Left = 12, Top = 118, Width = 44 };
            var hk = MkHotkeyCombo("", 114);
            var adm = new CheckBox { Text = "以管理员身份运行（启动时会弹出 UAC 确认）", Left = 56, Top = 148, Width = 370 };
            var ok = new Button { Text = "确定", Left = 270, Top = 186, Width = 76, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", Left = 350, Top = 186, Width = 76, DialogResult = DialogResult.Cancel };
            b.Click += delegate
            {
                var d = new OpenFileDialog { Filter = "脚本/程序|*.ps1;*.bat;*.cmd;*.exe|所有文件|*.*" };
                if (d.ShowDialog() == DialogResult.OK)
                {
                    p.Text = d.FileName;
                    if (n.Text.Length == 0) n.Text = System.IO.Path.GetFileNameWithoutExtension(d.FileName);
                }
            };
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.Controls.AddRange(new Control[] { l1, n, l2, p, b, l3, cmb, l4, hk, adm, ok, cancel });
            if (f.ShowDialog() == DialogResult.OK && p.Text.Trim().Length > 0)
            {
                string name = n.Text.Trim().Length > 0 ? n.Text.Trim().Replace("|", " ")
                            : System.IO.Path.GetFileNameWithoutExtension(p.Text.Trim());
                AddItem(name, p.Text.Trim().Trim(new char[] { '"' }), adm.Checked, NormGroup(cmb.Text), HkFromCombo(hk.Text));
                Save();
                ResizePopup();
            }
        }
        finally { busy = false; }
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // --restart：更新后由旧进程拉起，稍等旧实例退出
        bool restart = Array.IndexOf(args, "--restart") >= 0;
        bool created = false;
        Mutex mtx = null;
        for (int i = 0; i < 40; i++)
        {
            mtx = new Mutex(true, "Local\\Lofla.Launcher.SingleInstance", out created);
            if (created || !restart) break;
            mtx.Close();
            Thread.Sleep(200);
        }
        if (!created)
        {
            LauncherForm.NotifyExisting();   // 已有实例：唤出它的列表（即使小方块已隐藏）
            return;
        }
        Application.EnableVisualStyles();
        Application.Run(new LauncherForm());
        GC.KeepAlive(mtx);
    }
}
