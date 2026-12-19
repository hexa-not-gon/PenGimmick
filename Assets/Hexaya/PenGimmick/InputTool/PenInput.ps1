# PenGimmick 入力ツール
#  左クリック長押し・描く手のトリガー → Pen/Draw
#  右クリック・描く手のグリップ       → Pen/Undo（握るたびに 1 つ取り消す）
#  描く手のトリガーの押し込み (0..1)  → Pen/Pressure（線の太さ。マウスは 1）
#    アバターの「強弱のなめらかさ」(Pen/PressureSmooth, 0..1 = 0..2 秒) の時間をかけて追いつかせ、押し込みのぶれをならす
#  誤爆防止（VRChat はメニューの開閉を外に知らせないので、別の入力で判断する）:
#   VR  : 描いている途中に握ったグリップは取り消しにしない（一度離してから握り直すと取り消す）
#   PC  : マウスカーソルが表示されている（メニューを開くと出る）・R キーを押している間はクリックで描かない
# を OSC で VRChat のアバターに送る。アバターの「ペンを出す」がオンの間だけ入力を読む。
#
# 使い方: PenInput.bat（右手で持つ版）/ PenInput_Left.bat（左手で持つ版）をダブルクリック。
#         ウィンドウは出ず、タスクトレイ（画面右下）のペンのアイコンで動く。右クリックでログ表示・終了。
#         VRChat の OSC を有効にしておく（Action Menu > Options > OSC > Enabled）。
# オプション:
#   -Left          左手で持つ版（左トリガーで描き、左グリップで取り消す）
#   -Tray          タスクトレイで動く（.bat はこれを付けてウィンドウなしで起動する）。ログは %LOCALAPPDATA%\PenGimmick\PenInput.log
#   -Stay          VRChat を終了しても終わらず、次の起動を待つ（スタートアップに入れるとき用）
#   -OutPort 9000  VRChat へ送るポート / -InPort 9001  VRChat から受け取るポート
#   -Test          VRChat の起動を待たずに動く（動作確認用）
param(
    [switch]$Left,
    [switch]$Tray,
    [switch]$Stay,
    [int]$OutPort = 9000,
    [int]$InPort = 9001,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'

$source = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Drawing;
using System.Windows.Forms;

public static class PenInput
{
    // ---- Windows ----
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [StructLayout(LayoutKind.Sequential)] struct CursorInfo { public int size, flags; public IntPtr cursor; public int x, y; }
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibrary(string path);

    // ---- OpenVR（SteamVR）: openvr_api.cs (IVRSystem_026) と同じ並び ----
    [DllImport("openvr_api", EntryPoint = "VR_InitInternal2", CallingConvention = CallingConvention.Cdecl)]
    static extern uint VRInit(ref int error, int applicationType, [MarshalAs(UnmanagedType.LPStr)] string startupInfo);
    [DllImport("openvr_api", EntryPoint = "VR_ShutdownInternal", CallingConvention = CallingConvention.Cdecl)]
    static extern void VRShutdown();
    [DllImport("openvr_api", EntryPoint = "VR_GetGenericInterface", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr VRGetInterface([MarshalAs(UnmanagedType.LPStr)] string version, ref int error);
    [DllImport("openvr_api", EntryPoint = "VR_IsInterfaceVersionValid", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool VRIsVersionValid([MarshalAs(UnmanagedType.LPStr)] string version);

    const string SystemVersion = "IVRSystem_026";
    const int AppBackground = 3;       // EVRApplicationType.VRApplication_Background（SteamVR が動いていないときは起動しない）
    const int IndexGetRoleIndex = 18;  // IVRSystem の FnTable: GetTrackedDeviceIndexForControllerRole
    const int IndexGetInt32Prop = 24;  // IVRSystem の FnTable: GetInt32TrackedDeviceProperty
    const int PropAxis0Type = 3002;    // ETrackedDeviceProperty.Prop_Axis0Type_Int32（Axis1..4 は +1..+4）
    const int AxisTrigger = 3, AxisJoystick = 2, AxisTrackPad = 1; // EVRControllerAxisType
    const int IndexGetState = 37;      // IVRSystem の FnTable: GetControllerState
    const int RoleLeft = 1, RoleRight = 2;
    const uint InvalidIndex = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)] struct Axis { public float x, y; }
    [StructLayout(LayoutKind.Sequential)]
    struct ControllerState
    {
        public uint packetNum; public ulong buttonPressed; public ulong buttonTouched;
        public Axis axis0, axis1, axis2, axis3, axis4; // どの軸がトリガーかはコントローラーごとに違う（TriggerAxis で調べる）
        public float AxisX(int i) { switch (i) { case 0: return axis0.x; case 1: return axis1.x; case 2: return axis2.x; case 3: return axis3.x; default: return axis4.x; } }
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint GetRoleIndexFn(int role);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetInt32PropFn(uint index, int prop, ref int error);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    delegate bool GetStateFn(uint index, ref ControllerState state, uint size);

    static bool vrLoaded, vrReady;
    static GetRoleIndexFn getRoleIndex;
    static GetStateFn getState;
    static GetInt32PropFn getInt32Prop;
    static Dictionary<uint, int> triggerAxis = new Dictionary<uint, int>(); // デバイス番号 → トリガーの軸
    static DateTime nextVrTry = DateTime.MinValue;

    // ---- 設定・状態 ----
    const float DrawOn = 0.08f, DrawOff = 0.04f;    // 描く: 軽く触れた程度から描き始め、押し込むほど太くする
    const double MinDraw = 0.15, MinUndo = 0.3;     // 短く押しても周りの人に届くよう、この秒数は送り続ける
    const string AddrEnable = "/avatar/parameters/Pen/Enable";
    const string AddrDraw = "/avatar/parameters/Pen/Draw";
    const string AddrUndo = "/avatar/parameters/Pen/Undo";
    const string AddrPressure = "/avatar/parameters/Pen/Pressure";
    const string AddrToolOn = "/avatar/parameters/Pen/ToolOn"; // ツール使用中はアバター側のグーで描く予備操作を止める
    const float PressureStep = 0.01f;               // これ以上変わったら送る
    const ulong GripButton = 1UL << 2;              // k_EButton_Grip: グリップを握った（Index は握り込み、Quest は中指のボタン）。取り消しに使う
    static bool gripLeft, gripRight, gripWaitRelease;
    static bool cursorSeenHidden, menuLogged;

    static UdpClient sender, receiver;
    static IPEndPoint target;
    static bool active, alwaysActive, trigDraw, trigUndo;
    static float sentPressure = -1;
    // 強弱のなめらかさ: 押し込みを変えてから太さが追いつくまでの秒数（だいたいこの時間で 95% 追いつく）
    const string AddrPressureSmooth = "/avatar/parameters/Pen/PressureSmooth";
    const float SmoothMaxSeconds = 2f;              // メニューの 100%
    static float smoothSeconds = 0.5f;              // 初期値（メニューの 25%）。最後に受け取った値は設定ファイルに残す
    static float smoothPressure;
    static bool wasDrawing;
    static DateTime lastTick = DateTime.Now;

    class Output
    {
        public string Address; public double MinHold; public bool Sent; public DateTime Changed = DateTime.MinValue;
        public void Update(bool want, bool force)
        {
            if (!force && want == Sent) return;
            if (!force && !want && (DateTime.Now - Changed).TotalSeconds < MinHold) return; // 最低時間まで押したままにする
            Send(Address, want);
            Sent = want; Changed = DateTime.Now;
        }
    }
    static Output draw = new Output { Address = AddrDraw, MinHold = MinDraw };
    static Output undo = new Output { Address = AddrUndo, MinHold = MinUndo };

    static readonly object logLock = new object();
    static string logPath;
    static void Log(string s)
    {
        string line = DateTime.Now.ToString("HH:mm:ss") + "  " + s;
        Console.WriteLine(line);
        if (logPath == null) return;
        lock (logLock) { try { File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8); } catch { } }
    }

    // ---- タスクトレイ ----
    static volatile bool quit;                // トレイの「終了」で立てる。メインの処理が気づいて後片付けして終わる
    static NotifyIcon trayIcon;
    static Control trayUi;                    // トレイの更新を UI のスレッドで行うための窓口
    static Icon iconIdle, iconActive;
    static string handName;
    static Mutex single;

    public static void Run(bool left, bool tray, bool stay, int outPort, int inPort, bool test)
    {
        handName = left ? "左手" : "右手";
        // 二重起動を防ぐ（スタートアップで動いているのに .bat を開いた、など）。両方が同じポートで送ると入力がぶつかる
        bool created;
        single = new Mutex(true, @"Local\PenGimmick.PenInput", out created);
        if (!created && !test)
        {
            string msg = "PenGimmick 入力ツールはすでに動いています（タスクトレイのペンのアイコン）。";
            Console.WriteLine(msg);
            if (tray) MessageBox.Show(msg, "PenGimmick", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (tray) StartTray(stay);

        Log(left ? "左手で持つ版: 左トリガー / 左クリック長押しで描く、左グリップ / 右クリックで 1 つ取り消す"
                 : "右手で持つ版: 右トリガー / 左クリック長押しで描く、右グリップ / 右クリックで 1 つ取り消す");
        LoadSettings();
        target = new IPEndPoint(IPAddress.Loopback, outPort);
        sender = new UdpClient();
        do
        {
            if (!test) WaitForVRChat();
            if (quit) break;
            OpenReceiver(inPort);
            Loop(left, test);
            Deactivate();
            if (receiver != null) { receiver.Close(); receiver = null; }
            if (!quit) Log("VRChat が終了しました。");
        } while (stay && !test && !quit);
        if (vrReady) { try { VRShutdown(); } catch { } }
        Log("入力ツールを終了しました。");
        StopTray();
    }

    static void WaitForVRChat()
    {
        if (VRChatRunning()) return;
        Log("VRChat の起動を待っています...");
        SetTrayStatus("VRChat の起動待ち", false);
        while (!VRChatRunning() && !quit) Thread.Sleep(1000);
    }

    static void StartTray(bool stay)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PenGimmick");
        try { Directory.CreateDirectory(dir); logPath = Path.Combine(dir, "PenInput.log"); File.WriteAllText(logPath, "", Encoding.UTF8); }
        catch { logPath = null; }
        iconIdle = MakePenIcon(Color.FromArgb(150, 150, 150));
        iconActive = MakePenIcon(Color.FromArgb(40, 170, 255));
        var ready = new ManualResetEvent(false);
        var t = new Thread(() =>
        {
            trayUi = new Control();
            trayUi.CreateControl();
            var menu = new ContextMenuStrip();
            menu.Items.Add("ログを開く", null, (o, e) => OpenLog());
            menu.Items.Add("終了", null, (o, e) => { quit = true; });
            trayIcon = new NotifyIcon { Icon = iconIdle, ContextMenuStrip = menu, Visible = true, Text = TrayText("起動中") };
            trayIcon.DoubleClick += (o, e) => OpenLog();
            // 手で開いたときだけ知らせる（スタートアップで毎回出ると邪魔なので -Stay のときは出さない）
            if (!stay) trayIcon.ShowBalloonTip(5000, "PenGimmick 入力ツール", "タスクトレイで動いています（" + handName + "で持つ版）。右クリックでログ表示・終了。", ToolTipIcon.Info);
            ready.Set();
            Application.Run();
            trayIcon.Visible = false;
            trayIcon.Dispose();
        });
        t.IsBackground = true;
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.WaitOne(5000);
    }

    static void StopTray()
    {
        if (trayUi == null) return;
        try { trayUi.Invoke((MethodInvoker)(() => { trayIcon.Visible = false; Application.ExitThread(); })); } catch { }
    }

    static string TrayText(string status)
    {
        string t = "PenGimmick 入力ツール（" + handName + "）: " + status;
        return t.Length > 63 ? t.Substring(0, 63) : t; // トレイの説明は 63 文字まで
    }

    static void SetTrayStatus(string status, bool on)
    {
        if (trayUi == null) return;
        try { trayUi.BeginInvoke((MethodInvoker)(() => { trayIcon.Text = TrayText(status); trayIcon.Icon = on ? iconActive : iconIdle; })); } catch { }
    }

    static void OpenLog()
    {
        if (logPath != null && File.Exists(logPath)) { try { Process.Start("notepad.exe", "\"" + logPath + "\""); } catch { } }
    }

    // ペンの形のアイコン（ペン先が左下を向いた斜めの軸）。オンのときは色付き、待機中は灰色
    static Icon MakePenIcon(Color body)
    {
        using (var bmp = new Bitmap(32, 32))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var pen = new Pen(Color.FromArgb(30, 30, 30), 9f)) g.DrawLine(pen, 9, 23, 27, 5);
                using (var pen = new Pen(body, 6f)) g.DrawLine(pen, 10, 22, 26, 6);
                using (var b = new SolidBrush(Color.FromArgb(30, 30, 30))) g.FillPolygon(b, new[] { new Point(3, 29), new Point(6, 19), new Point(13, 26) });
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    static bool VRChatRunning() { return Process.GetProcessesByName("VRChat").Length > 0; }

    static void OpenReceiver(int port)
    {
        try
        {
            receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            alwaysActive = false;
            Log("VRChat に接続しました。アバターの「ペンを出す」をオンにすると入力を読み始めます。");
            Log("（すでにオンなら、一度オフにしてからオンにしてください）");
        }
        catch (SocketException)
        {
            // ほかの OSC ツールがポートを使っている。ペンのオン・オフは分からないので、VRChat が動いている間ずっと読む
            receiver = null;
            alwaysActive = true;
            Log("ポート " + port + " をほかのツールが使っているため、ペンのオン・オフに関係なく入力を送ります。");
        }
        SetActive(alwaysActive);
    }

    static void Loop(bool left, bool test)
    {
        var lastCheck = DateTime.Now;
        while (!quit)
        {
            ReceiveAll();
            if ((DateTime.Now - lastCheck).TotalSeconds > 2)
            {
                lastCheck = DateTime.Now;
                if (!test && !VRChatRunning()) return;
            }
            if (active)
            {
                bool wantDraw, wantUndo; float pressure;
                ReadInputs(left, out wantDraw, out wantUndo, out pressure);
                if (wantDraw) wantUndo = false; // 描いている間は取り消さない
                pressure = Smooth(pressure, wantDraw);
                // 押し込みは描く前に送る（描き始めの太さに間に合わせる）
                if (wantDraw && Math.Abs(pressure - sentPressure) >= PressureStep) { SendFloat(AddrPressure, pressure); sentPressure = pressure; }
                draw.Update(wantDraw, false);
                undo.Update(wantUndo, false);
                Thread.Sleep(10);
            }
            else Thread.Sleep(50);
        }
    }

    // 押し込みをなめらかにする。描き始めはその時の押し込みから始め、あとは指数的に追いつく
    // （時定数 = 設定秒数 / 3 で、設定秒数でおよそ 95% 追いつく）。0 秒ならそのまま
    static float Smooth(float raw, bool drawing)
    {
        var now = DateTime.Now;
        double dt = Math.Min((now - lastTick).TotalSeconds, 0.2);
        lastTick = now;
        if (!drawing || !wasDrawing || smoothSeconds < 0.01f) smoothPressure = raw;
        else smoothPressure += (raw - smoothPressure) * (float)(1 - Math.Exp(-dt * 3 / smoothSeconds));
        wasDrawing = drawing;
        return smoothPressure;
    }

    static string SettingsPath()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"PenGimmick\settings.txt");
    }

    // ツールを起動した直後は VRChat から設定値が届かない（変えたときだけ届く）ので、前回受け取った値を使う
    static void LoadSettings()
    {
        try
        {
            foreach (var line in File.ReadAllLines(SettingsPath()))
            {
                var kv = line.Split('=');
                float v;
                if (kv.Length == 2 && kv[0].Trim() == "PressureSmoothSeconds" &&
                    float.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v))
                    smoothSeconds = Math.Max(0f, Math.Min(SmoothMaxSeconds, v));
            }
        }
        catch { }
        Log("強弱のなめらかさ: " + smoothSeconds.ToString("0.00") + " 秒");
    }

    static void SetSmooth(float menuValue)
    {
        float s = Math.Max(0f, Math.Min(1f, menuValue)) * SmoothMaxSeconds;
        if (Math.Abs(s - smoothSeconds) < 0.005f) return;
        smoothSeconds = s;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath()));
            File.WriteAllText(SettingsPath(), "PressureSmoothSeconds=" + s.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + Environment.NewLine);
        }
        catch { }
    }

    static void SetActive(bool on)
    {
        if (on == active) return;
        active = on;
        trigDraw = trigUndo = false;
        gripWaitRelease = true; // オンにした時点で握っていたグリップでは取り消さない
        cursorSeenHidden = false;
        if (on) Log("ペンがオンになりました。入力を読んでいます。");
        else Log("ペンがオフになりました。待機中です。");
        SetTrayStatus(on ? "入力中（ペンがオン）" : "待機中（ペンがオフ）", on);
        draw.Update(false, true);
        undo.Update(false, true);
        SendFloat(AddrPressure, 1f); sentPressure = 1f;
        Send(AddrToolOn, on);
    }

    static void Deactivate() { if (active) SetActive(false); }

    // ---- 入力 ----
    static void ReadInputs(bool left, out bool wantDraw, out bool wantUndo, out float pressure)
    {
        // マウス: VRChat の画面が前面にあるときだけ。左右を入れ替えている設定なら物理ボタンも入れ替える
        bool mouseDraw = false, mouseUndo = false;
        if (VRChatInFront() && !DesktopMenuOpen())
        {
            bool swap = GetSystemMetrics(23) != 0; // SM_SWAPBUTTON
            bool l = (GetAsyncKeyState(0x01) & 0x8000) != 0, r = (GetAsyncKeyState(0x02) & 0x8000) != 0;
            mouseDraw = swap ? r : l;
            mouseUndo = swap ? l : r;
        }

        // トリガー: 押した・離したの間を空けてばたつきを防ぐ
        float drawValue;
        if (ReadTrigger(left, out drawValue))
        {
            trigDraw = trigDraw ? drawValue > DrawOff : drawValue > DrawOn;
            // 取り消し: 描く手のグリップ。描いている途中に握ったときは取り消さず、離すまで待つ
            // （描き終わりにまだ握っていて、意図せず取り消すのを防ぐ）
            bool grip = left ? gripLeft : gripRight;
            if (trigDraw && grip) gripWaitRelease = true;
            if (!grip) gripWaitRelease = false;
            trigUndo = grip && !trigDraw && !gripWaitRelease;
        }
        else trigDraw = trigUndo = false;

        wantDraw = mouseDraw || trigDraw;
        wantUndo = mouseUndo || trigUndo;
        // マウスには押し込みがないので 1。トリガーは描き始めの値を 0 として 0..1 に広げる
        float trig = trigDraw ? Math.Max(0f, Math.Min(1f, (drawValue - DrawOn) / (1f - DrawOn))) : 0f;
        pressure = mouseDraw ? 1f : trig;
    }

    // デスクトップ: 遊んでいる間はカーソルが消え、メニューを開くと出る。一度でも消えたのを見てから使う
    // （常に出ている環境でクリックが効かなくなるのを防ぐ）。R キー（Action Menu）を押している間も止める
    static bool DesktopMenuOpen()
    {
        var info = new CursorInfo { size = Marshal.SizeOf(typeof(CursorInfo)) };
        bool shown = GetCursorInfo(ref info) && (info.flags & 1) != 0 && info.cursor != IntPtr.Zero;
        if (!shown) cursorSeenHidden = true;
        bool open = (cursorSeenHidden && shown) || (GetAsyncKeyState(0x52) & 0x8000) != 0;
        if (open && !menuLogged) { menuLogged = true; Log("メニューを開いている間はクリックで描きません（この表示は最初の 1 回だけ）。"); }
        return open;
    }


    static bool VRChatInFront()
    {
        uint pid;
        GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        foreach (var p in Process.GetProcessesByName("VRChat")) if (p.Id == pid) return true;
        return false;
    }

    static bool ReadTrigger(bool left, out float drawValue)
    {
        drawValue = 0;
        if (!vrReady && !TryInitVR()) return false;
        drawValue = Trigger(left ? RoleLeft : RoleRight);
        return true;
    }

    static float Trigger(int role)
    {
        bool grip = false;
        float value = 0;
        uint index = getRoleIndex(role);
        var state = new ControllerState();
        if (index != InvalidIndex && getState(index, ref state, (uint)Marshal.SizeOf(typeof(ControllerState))))
        {
            value = state.AxisX(TriggerAxis(index, role));
            grip = (state.buttonPressed & GripButton) != 0;
        }
        if (role == RoleLeft) gripLeft = grip; else gripRight = grip;
        return value;
    }

    // トリガーの軸をコントローラーに問い合わせる。決め打ち（軸 1）だと、軸の並びが違うコントローラーで
    // スティックをトリガーと読んでしまう。最初に見つかった「トリガー」の軸を使い、どれもなければ軸 1
    static int TriggerAxis(uint index, int role)
    {
        int axis;
        if (triggerAxis.TryGetValue(index, out axis)) return axis;
        axis = -1;
        var names = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            int error = 0;
            int type = getInt32Prop(index, PropAxis0Type + i, ref error);
            if (error != 0) type = 0;
            names.Add(i + "=" + (type == AxisTrigger ? "トリガー" : type == AxisJoystick ? "スティック" : type == AxisTrackPad ? "トラックパッド" : "なし"));
            if (type == AxisTrigger && axis < 0) axis = i;
        }
        if (axis < 0) axis = 1;
        triggerAxis[index] = axis;
        Log((role == RoleLeft ? "左" : "右") + "コントローラーの軸: " + string.Join(", ", names.ToArray()) + " → 軸 " + axis + " をトリガーとして読みます");
        return axis;
    }

    // SteamVR が動いていれば裏方（Background）として接続する。動いていなければ 5 秒おきに試す
    static bool TryInitVR()
    {
        if (DateTime.Now < nextVrTry) return false;
        nextVrTry = DateTime.Now.AddSeconds(5);
        try
        {
            if (!vrLoaded)
            {
                string dll = FindOpenVR();
                if (dll == null) { nextVrTry = DateTime.MaxValue; Log("openvr_api.dll が見つからないため、トリガーは使いません（マウスのみ）。"); return false; }
                LoadLibrary(dll);
                vrLoaded = true;
            }
            int error = 0;
            VRInit(ref error, AppBackground, "");
            if (error != 0) return false; // SteamVR が動いていない（デスクトップ）
            if (!VRIsVersionValid(SystemVersion))
            {
                VRShutdown(); nextVrTry = DateTime.MaxValue;
                Log("SteamVR が古いため（" + SystemVersion + " 非対応）、トリガーは使いません。SteamVR を更新してください。");
                return false;
            }
            IntPtr table = VRGetInterface("FnTable:" + SystemVersion, ref error);
            if (table == IntPtr.Zero || error != 0) { VRShutdown(); return false; }
            getRoleIndex = (GetRoleIndexFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, IndexGetRoleIndex * IntPtr.Size), typeof(GetRoleIndexFn));
            getState = (GetStateFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, IndexGetState * IntPtr.Size), typeof(GetStateFn));
            getInt32Prop = (GetInt32PropFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, IndexGetInt32Prop * IntPtr.Size), typeof(GetInt32PropFn));
            triggerAxis.Clear();
            vrReady = true;
            Log("SteamVR に接続しました。トリガーを読みます。");
            return true;
        }
        catch (Exception e)
        {
            nextVrTry = DateTime.MaxValue;
            Log("SteamVR に接続できないため、トリガーは使いません: " + e.Message);
            return false;
        }
    }

    // SteamVR の場所は %LOCALAPPDATA%\openvr\openvrpaths.vrpath に書かれている
    static string FindOpenVR()
    {
        var candidates = new List<string>();
        try
        {
            string vrpath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"openvr\openvrpaths.vrpath");
            if (File.Exists(vrpath))
            {
                string json = File.ReadAllText(vrpath);
                int i = json.IndexOf("\"runtime\"");
                if (i >= 0)
                {
                    int a = json.IndexOf('"', json.IndexOf('[', i) + 1), b = json.IndexOf('"', a + 1);
                    if (a > 0 && b > a) candidates.Add(Path.Combine(json.Substring(a + 1, b - a - 1).Replace(@"\\", @"\"), @"bin\win64\openvr_api.dll"));
                }
            }
        }
        catch { }
        candidates.Add(@"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\bin\win64\openvr_api.dll");
        foreach (var c in candidates) if (File.Exists(c)) return c;
        return null;
    }

    // ---- OSC ----
    static byte[] Pad(string s)
    {
        var b = Encoding.ASCII.GetBytes(s);
        var r = new byte[(b.Length / 4 + 1) * 4]; // 終端の 0 を含めて 4 の倍数
        Array.Copy(b, r, b.Length);
        return r;
    }

    static void Send(string address, bool value)
    {
        var a = Pad(address); var t = Pad(value ? ",T" : ",F");
        var msg = new byte[a.Length + t.Length];
        Array.Copy(a, msg, a.Length); Array.Copy(t, 0, msg, a.Length, t.Length);
        sender.Send(msg, msg.Length, target);
    }

    static void SendFloat(string address, float value)
    {
        var a = Pad(address); var t = Pad(",f");
        var v = BitConverter.GetBytes(value);
        if (BitConverter.IsLittleEndian) Array.Reverse(v); // OSC はビッグエンディアン
        var msg = new byte[a.Length + t.Length + 4];
        Array.Copy(a, msg, a.Length); Array.Copy(t, 0, msg, a.Length, t.Length); Array.Copy(v, 0, msg, a.Length + t.Length, 4);
        sender.Send(msg, msg.Length, target);
    }

    static void ReceiveAll()
    {
        if (receiver == null) return;
        while (receiver.Available > 0)
        {
            IPEndPoint from = null;
            byte[] data;
            try { data = receiver.Receive(ref from); } catch (SocketException) { return; }
            try { Parse(data, 0, data.Length); } catch { }
        }
    }

    static string ReadString(byte[] d, ref int p, int end)
    {
        int s = p;
        while (p < end && d[p] != 0) p++;
        var str = Encoding.ASCII.GetString(d, s, p - s);
        p = (p / 4 + 1) * 4;
        return str;
    }

    static int ReadInt(byte[] d, int p) { return (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3]; }

    static void Parse(byte[] d, int start, int end)
    {
        int p = start;
        string address = ReadString(d, ref p, end);
        if (address == "#bundle")
        {
            p += 8; // timetag
            while (p + 4 <= end)
            {
                int size = ReadInt(d, p); p += 4;
                Parse(d, p, Math.Min(p + size, end));
                p += size;
            }
            return;
        }
        if (address == "/avatar/change") { if (!alwaysActive) SetActive(false); return; }
        if (address == AddrPressureSmooth)
        {
            string st = ReadString(d, ref p, end);
            if (st.Length >= 2 && st[1] == 'f' && p + 4 <= end) SetSmooth(BitConverter.ToSingle(BitConverter.GetBytes(ReadInt(d, p)), 0));
            return;
        }
        if (address != AddrEnable || alwaysActive) return;
        string tags = ReadString(d, ref p, end);
        if (tags.Length < 2) return;
        bool on;
        switch (tags[1])
        {
            case 'T': on = true; break;
            case 'F': on = false; break;
            case 'i': on = ReadInt(d, p) != 0; break;
            case 'f': on = BitConverter.ToSingle(BitConverter.GetBytes(ReadInt(d, p)), 0) > 0.5f; break;
            default: return;
        }
        SetActive(on);
    }
}
'@

try {
    if (-not ('PenInput' -as [type])) { Add-Type -TypeDefinition $source -Language CSharp -ReferencedAssemblies System.Windows.Forms, System.Drawing }
    $host.UI.RawUI.WindowTitle = 'PenGimmick 入力ツール（閉じると止まります）'
    [PenInput]::Run([bool]$Left, [bool]$Tray, [bool]$Stay, $OutPort, $InPort, [bool]$Test)
}
catch {
    # ウィンドウなしで動かしているときは、エラーを画面に出せないのでメッセージボックスで知らせる
    if ($Tray) {
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.MessageBox]::Show("PenGimmick 入力ツールを起動できませんでした。`n`n" + $_, 'PenGimmick') | Out-Null
    }
    throw
}
