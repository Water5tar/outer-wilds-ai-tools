using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

internal static class OuterWildsInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Mouse { public int X, Y; public uint Data, Flags, Time; public UIntPtr Info; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Info; }
    [StructLayout(LayoutKind.Explicit)]
    private struct Payload
    {
        [FieldOffset(0)] public Mouse Mouse;
        [FieldOffset(0)] public Keyboard Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public Payload Payload; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int Size, Flags; public IntPtr Cursor; public Point Position; }

    [DllImport("user32", SetLastError=true)] private static extern uint SendInput(uint count, Input[] data, int size);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32")] private static extern uint MapVirtualKey(uint key, uint map);
    [DllImport("user32")] private static extern bool SetProcessDPIAware();
    [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out Rect bounds);
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("winmm")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm")] private static extern uint timeEndPeriod(uint period);

    private static IntPtr window;
    private static MemoryMappedFile cameraMap;
    private static MemoryMappedViewAccessor cameraView;
    private static MemoryMappedViewAccessor captureState, groundState, flightState;
    private const int GuardedMove = 0x4F574D31;
    private static bool recordedInput, heldCamera;
    private static bool cockpitOnly, evaOnly;
    private sealed class StepEnded : Exception { public StepEnded(string message) : base(message) {} }

    private static MemoryMappedViewAccessor ReadChannel(string name)
    {
        try
        {
            using (var map = MemoryMappedFile.OpenExisting("Local\\CodexOuterWilds" + name,
                                                           MemoryMappedFileRights.Read))
                return map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        }
        catch (System.IO.FileNotFoundException) { return null; }
    }

    private static void CheckStep()
    {
        if (captureState == null) return;
        if (captureState.ReadInt32(52) != 0)
            throw new StepEnded("Action stopped at the frozen frame.");
        if (evaOnly && (groundState==null || groundState.ReadInt32(12)==0 || groundState.ReadInt32(16)!=0 ||
                        (flightState!=null && flightState.ReadInt32(16)!=0)))
            throw new StepEnded("空中短推已结束，核对脚下和当前画面。");
        if (cockpitOnly && (flightState == null || flightState.ReadInt32(16) == 0))
            throw new StepEnded("驾驶输入已停止，请核对是否仍在驾驶座。");
    }

    // The camera consumes the counter even during a legacy timed resume. A locked
    // camera observed at READY belongs to this recorded action until the keys are up.
    // Add both axes atomically, including when two test drivers publish simultaneously.
    private static unsafe bool ForwardGuardedMove(int x, int y)
    {
        if (cameraView == null) return false;
        bool advertised = cameraView.ReadInt32(40) == GuardedMove;
        // Focus can return after READY. The player's live feedback also confirms
        // a locked camera once the game has consumed the resume.
        if (recordedInput && (advertised || (groundState != null && groundState.ReadInt32(12) != 0)))
            heldCamera = true;
        if (!heldCamera && !advertised) return false;
        byte* ptr = null;
        cameraView.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            long* totals = (long*)(ptr + cameraView.PointerOffset + 48);
            long observed;
            long next;
            do
            {
                observed = Interlocked.Read(ref *totals);
                uint sumX = unchecked((uint)((int)observed + x));
                uint sumY = unchecked((uint)((int)(observed >> 32) + y));
                next = unchecked((long)(((ulong)sumY << 32) | sumX));
            } while (Interlocked.CompareExchange(ref *totals, next, observed) != observed);
            return true;
        }
        finally { cameraView.SafeMemoryMappedViewHandle.ReleasePointer(); }
    }
    private static ushort Scan(string key)
    {
        if (key=="SP") return 57;
        if (key=="ESC") return 1;
        if (key=="SHIFT") return 42;
        if (key=="CTRL") return 29;
        if (key=="TAB") return 15;
        if (key=="ENTER") return 28;
        if (key=="ALT") return 56;
        if (key.Length==1 && char.IsLetterOrDigit(key[0])) return (ushort)MapVirtualKey(char.ToUpperInvariant(key[0]),0);
        throw new ArgumentException("Unknown key: "+key);
    }

    private static Input Key(ushort scan, bool up)
    {
        return new Input { Type=1, Payload=new Payload { Keyboard=new Keyboard { Scan=scan, Flags=(uint)(up?10:8) } } };
    }

    private static Input MouseInput(int x, int y, uint flags)
    {
        return new Input { Payload=new Payload { Mouse=new Mouse { X=x, Y=y, Flags=flags } } };
    }

    private static void CheckFocus()
    {
        if (GetForegroundWindow()!=window) throw new InvalidOperationException("Outer Wilds is not the focused window.");
    }

    private static void Send(Input[] input, bool needsFocus=true)
    {
        if (input.Length==0) return;
        if (needsFocus) CheckFocus();
        if (SendInput((uint)input.Length,input,Marshal.SizeOf(typeof(Input)))!=input.Length)
            throw new InvalidOperationException("Windows rejected the input: "+Marshal.GetLastWin32Error());
    }

    private static void SelectMoveCamera(string keyList, int dx, int dy)
    {
        if (!recordedInput || cameraView == null || (dx == 0 && dy == 0)) return;
        // WASD plus a turn is one gameplay stroke even when Unity has not
        // published its first live cursor/ground frame after a long hold.
        foreach (string key in keyList.ToUpperInvariant().Split('+'))
            if (key=="W" || key=="A" || key=="S" || key=="D") { heldCamera=true; return; }
    }

    private static readonly HashSet<ushort> carried = new HashSet<ushort>();

    private static void RunMove(string keyList, int millis, int dx, int dy, bool glance=false, string following=null)
    {
        if (millis<18 || millis>15000 || Math.Abs(dx)>5000 || Math.Abs(dy)>5000) throw new ArgumentOutOfRangeException("input duration or distance");
        if(Array.Exists(keyList.Split('+'),k=>string.Equals(k,"X",StringComparison.OrdinalIgnoreCase))){
            var route=ReadRoute(true);
            if((route.cockpit || cockpitOnly) && !route.flying && route.reason!=0)
                throw new InvalidOperationException(route.message);
        }
        var down = new List<Input>();
        var released = new List<ushort>();
        var nextKeys = new HashSet<string>((following ?? "").Split('+'),StringComparer.OrdinalIgnoreCase);
        if (keyList!="-")
        {
            foreach(string key in keyList.Split('+'))
            {
                ushort scan=Scan(key);
                if(carried.Add(scan)) down.Add(Key(scan,false));
                // Only locomotion may stay held across two adjacent move strokes.
                if(!nextKeys.Contains(key) || " W A S D SHIFT ".IndexOf(" "+key.ToUpperInvariant()+" ",StringComparison.Ordinal)<0)
                    released.Add(scan);
            }
        }
        SelectMoveCamera(keyList, dx, dy);
        CheckStep();
        CheckFocus();
        var clock=Stopwatch.StartNew();
        try
        {
            Send(down.ToArray());
            int x=0,y=0;
            while (true)
            {
                CheckFocus();
                CheckStep();
                double elapsed=clock.Elapsed.TotalMilliseconds;
                // With free look, give the held modifier time to take effect before moving the mouse.
                double t=Math.Max(0,Math.Min((elapsed-(glance ? 100 : 0))/millis,1));
                double ramp=t*t*t*(t*(6*t-15)+10);
                int nextX=(int)Math.Round(dx*ramp);
                int nextY=(int)Math.Round(dy*ramp);
                if ((nextX!=x || nextY!=y) && !ForwardGuardedMove(nextX-x,nextY-y))
                    Send(new []{MouseInput(nextX-x,nextY-y,0x2001)});
                x=nextX;
                y=nextY;
                if (t>=1 && (!glance || elapsed>=millis+350)) break;
                Thread.Sleep(8);
            }
            if (glance)
                Console.WriteLine("glance_ms="+(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-100));
        }
        finally
        {
            foreach(ushort scan in released) {Send(new[]{Key(scan,true)},false);carried.Remove(scan);}
        }
    }

    internal sealed class RouteReading
    {
        internal bool cockpit, flying, ceiling;
        internal int reason,stroke;
        internal float height,outward,upAlignment,angle;
        internal string message;
    }

    private static RouteReading ReadRoute(bool requestWarning)
    {
        uint owner;GetWindowThreadProcessId(window,out owner);
        using(var map=MemoryMappedFile.OpenExisting("Local\\CodexOuterWildsRoute"))
        using(var box=map.CreateViewAccessor())
        {
            if(box.ReadInt32(0)!=0x52544501 || box.ReadInt32(4)!=owner)
                throw new InvalidOperationException("当前游戏的航线读数未就绪。");
            int previous=box.ReadInt32(56);
            var timer=Stopwatch.StartNew();
            while(timer.ElapsedMilliseconds<850)
            {
                CheckFocus();CheckStep();
                int frame=box.ReadInt32(8);
                if(frame!=previous && frame==box.ReadInt32(56)){
                    var r=new RouteReading { reason=box.ReadInt32(12),height=box.ReadSingle(16),angle=box.ReadSingle(20),
                        flying=box.ReadInt32(32)!=0,ceiling=box.ReadInt32(36)!=0,
                        cockpit=box.ReadInt32(52)!=0,stroke=box.ReadInt32(60),
                        outward=box.ReadSingle(288),upAlignment=box.ReadSingle(292) };
                    int size=box.ReadInt32(72);
                    if(size>0 && size<=500){
                        byte[] bytes=new byte[size];box.ReadArray(76,bytes,0,size);
                        if(frame==box.ReadInt32(8)){
                            r.message=System.Text.Encoding.UTF8.GetString(bytes);
                            if(requestWarning && r.cockpit && !r.flying && r.reason!=0)box.Write(64,DateTime.UtcNow.Ticks);
                            return r;
                        }
                    }
                }
                Thread.Sleep(5);
            }
            throw new InvalidOperationException("驾驶舱航线读数没有刷新，先看画面再试。");
        }
    }

    private static void StartCruise()
    {
        if(!cockpitOnly)throw new InvalidOperationException("先在驾驶座锁定目标。");
        var timer=Stopwatch.StartNew();
        DriveCruise(delegate {return ReadRoute(false);},delegate {RunMove("X",150,0,0);},
            RequestAlignment,delegate {return timer.ElapsedMilliseconds;});
    }

    private static void RequestAlignment()
    {
        using(var map=MemoryMappedFile.OpenExisting("Local\\CodexOuterWildsRoute"))
        using(var box=map.CreateViewAccessor())
            box.Write(296,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+250L);
    }

    internal static void DriveCruise(Func<RouteReading> read,Action engage,Action align,Func<long> clock)
    {
        long pressedAt=-1, lastTurn=0;
        float bestAngle=181f;
        while(clock()<30000)
        {
            var r=read();
            if(!r.cockpit)throw new InvalidOperationException("请回驾驶座。");
            if(r.flying){Console.WriteLine("原生自动驾驶已接手。");return;}
            if(r.reason!=0 && r.reason!=5 && r.reason!=9)throw new InvalidOperationException(r.message);
            long now=clock();
            if(pressedAt>=0)
            {
                if(now-pressedAt>=1200)
                    throw new InvalidOperationException("已按巡航键，飞船还没接手，请看驾驶舱提示。");
                continue;
            }
            if(r.reason==0)
            {
                engage();
                pressedAt=clock();
                continue;
            }
            if(r.reason==5)
            {
                if(r.angle<bestAngle-1f) {bestAngle=r.angle;lastTurn=now;}
                if(now-lastTurn>=2200)
                    throw new InvalidOperationException("船头没有继续转向，距离标记还有 "+r.angle.ToString("F0")+" 度。");
            }
            else {bestAngle=181f;lastTurn=now;}
            align();
        }
        throw new InvalidOperationException("原生自动驾驶尚未接管，请核对目标和仪表。");
    }

    private static void LiftOff()
    {
        if(!cockpitOnly)throw new InvalidOperationException("请先坐回驾驶座。");
        try { LiftStrokes(); }
        finally { ReleaseLift(); }
    }

    private static void ReleaseLift()
    {
        ushort scan=Scan("SHIFT");
        if(carried.Remove(scan)) Send(new[]{Key(scan,true)},false);
    }

    private static void LiftStrokes()
    {
        var elapsed=Stopwatch.StartNew();
        while(elapsed.Elapsed.TotalSeconds<26){
            var r=ReadRoute(false);
            if(!r.cockpit || r.flying || r.reason==8)throw new InvalidOperationException("请回到手动驾驶，确认飞船仪表有读数。");
            if(r.stroke==2){Console.WriteLine("已离开近地层，净高约 "+r.height.ToString("F0")+" 米，向外速度 "+r.outward.ToString("F1")+" 米/秒。回驾驶舱看清航线。");return;}
            if(r.upAlignment<.55f)throw new InvalidOperationException("船身已倾斜，请先扶正再拉升。");
            if(r.ceiling && r.stroke>0)throw new InvalidOperationException("上方有障碍，先手动挪到开阔处再拉升。");
            string key=r.stroke>0?"SHIFT":r.stroke<0?"CTRL":"-";
            if(key!="SHIFT")ReleaseLift();
            RunMove(key,200,0,0,false,key);
        }
        throw new InvalidOperationException("本次拉升尚未取得足够离地余量，请核对船身方向与推力。");
    }

    private static void Aim(string keys, int millis, int x, int y)
    {
        if(millis<70 || millis>10000 || Math.Abs(x)>5000 || Math.Abs(y)>5000) throw new ArgumentOutOfRangeException("camera input duration or distance");
        CheckStep();
        CheckFocus();
        using(var mailbox=MemoryMappedFile.OpenExisting("Local\\CodexOuterWildsCamera"))
        using(var view=mailbox.CreateViewAccessor())
        {
            long id=(DateTime.UtcNow.Ticks/2)*2;
            view.Write(0,id-1);
            view.Write(8,(float)millis);
            view.Write(12,(float)x);
            view.Write(16,(float)y);
            view.Write(0,id);
            RunMove(keys,millis,0,0);
            var timeout=Stopwatch.StartNew();
            while(view.ReadInt64(32)!=id && timeout.ElapsedMilliseconds<300)
            {
                CheckStep();
                CheckFocus();
                Thread.Sleep(5);
            }
            if(view.ReadInt64(32)!=id) throw new InvalidOperationException("Camera motion was not completed; accepted="+(view.ReadInt64(24)==id));
        }
    }

    internal sealed class JumpStroke
    {
        private readonly double range;
        private double active;
        private int stage, releaseFrame;
        private bool airborne;
        internal JumpStroke(double range) { this.range=range; }

        internal string Step(double dt, bool frozen, bool grounded, bool hasOrigin, int frame,
                             double travelled, Action<string,bool> key)
        {
            if (frozen) return null;
            active+=Math.Min(dt,0.1);
            if (stage==0 && hasOrigin)
            {
                if (!grounded) return "起跳时未站稳。";
                key("SP",true); active=0; stage=1;
            }
            if (stage==1 && active>=0.32)
            {
                key("SP",false); key("W",true); releaseFrame=frame; stage=2;
            }
            if (stage>=2 && !grounded) airborne=true;
            if (airborne && grounded) return "landed";
            if (stage==2 && airborne && frame-releaseFrame>=2)
            {
                key("SHIFT",true); key("SP",true); stage=3;
            }
            if (stage==3 && travelled>=Math.Max(0.2,range-0.35))
            {
                key("SP",false); key("SHIFT",false); key("W",false); stage=4;
            }
            return (!airborne && active>1.1) || active>=5 ? "inspect" : null;
        }
    }

    private static void JumpKeys(int pid, double range)
    {
        uint owner;
        GetWindowThreadProcessId(window,out owner);
        if (captureState==null || groundState==null || owner!=pid || captureState.ReadInt32(56)!=pid ||
            range<=0 || range>30 || Double.IsNaN(range)) throw new InvalidOperationException("跳跃读数无效。");
        var stop=new ManualResetEvent(false);
        var cancel=new Thread(delegate() { try { Console.ReadLine(); } finally { stop.Set(); } });
        cancel.IsBackground=true;
        cancel.Start();
        var held=new HashSet<ushort>();
        Action<string,bool> key=delegate(string name,bool down) {
            ushort scan=Scan(name);
            if (held.Contains(scan)==down) return;
            if (down) held.Add(scan);
            Send(new[]{ Key(scan,!down) },down);
            if (!down) held.Remove(scan);
        };
        var clock=Stopwatch.StartNew();
        double last=0;
        var stroke=new JumpStroke(range);
        using(var trail=MemoryMappedFile.OpenExisting("Local\\CodexOuterWildsTrail"))
        using(var pose=trail.CreateViewAccessor())
        try
        {
            long request=(DateTime.UtcNow.Ticks/2)*2;
            bool sent=false, originSet=false;
            float[] origin=new float[3], heading=new float[3];
            while (!stop.WaitOne(4))
            {
                CheckFocus();
                int action=captureState.ReadInt32(8);
                if (captureState.ReadInt32(56)!=pid || captureState.ReadInt32(60)!=0 || action==1 || action==3)
                    throw new StepEnded("跳跃已中止，请核对当前接点。");
                double now=clock.Elapsed.TotalSeconds, dt=now-last;
                last=now;
                if (now>90) throw new StepEnded("跳跃已交回。");
                bool grounded=groundState.ReadInt32(16)!=0;
                int frame=groundState.ReadInt32(8);
                if (captureState.ReadInt32(52)!=0 || groundState.ReadInt32(12)==0)
                {
                    stroke.Step(dt,true,grounded,false,frame,0,key);
                    continue;
                }
                if (!sent)
                {
                    if (!grounded) throw new StepEnded("起跳时未站稳。");
                    pose.Write(0,request-1); pose.Write(8,1); pose.Write(12,0); pose.Write(0,request);
                    sent=true;
                }
                if (!originSet && pose.ReadInt64(16)==request && pose.ReadInt32(36)!=0)
                {
                    int seq=pose.ReadInt32(32);
                    pose.ReadArray(40,origin,0,3);
                    pose.ReadArray(52,heading,0,3);
                    originSet=pose.ReadInt32(76)==seq+1 && pose.ReadInt32(32)==seq;
                }
                double progress=0;
                if (originSet && pose.ReadInt32(36)!=0)
                    for(int j=0;j<3;j++) progress+=(pose.ReadSingle(40+j*4)-origin[j])*heading[j];
                string outcome=stroke.Step(dt,false,grounded,originSet,frame,progress,key);
                if (outcome!=null) { Console.WriteLine(outcome); return; }
            }
        }
        finally
        {
            foreach(ushort scan in held) Send(new[]{ Key(scan,true) },false);
        }
    }

    private static void OpenGame()
    {
        if (window != IntPtr.Zero) return;
        Process[] games=Process.GetProcessesByName("OuterWilds");
        foreach (var game in games)
            if (game.MainWindowHandle!=IntPtr.Zero) { window=game.MainWindowHandle; break; }
        if(window==IntPtr.Zero) throw new InvalidOperationException("Game window unavailable.");
        captureState = ReadChannel("CapturePause");
        groundState = ReadChannel("Feedback");
        flightState = ReadChannel("Flight");
        try
        {
            cameraMap=MemoryMappedFile.OpenExisting("Local\\CodexOuterWildsCamera");
            cameraView=cameraMap.CreateViewAccessor();
        }
        catch (System.IO.FileNotFoundException) { /* Native input also works without the mod. */ }
    }

    private static void HoldButton(string name, int millis)
    {
        if (name != "left" && name != "right" && name != "middle")
            throw new ArgumentException("Expected left, right or middle.", "name");
        if (millis < 50 || millis > 5000)
            throw new ArgumentOutOfRangeException("millis", "Expected 50 to 5000 ms.");

        uint down = name == "left" ? 2u : name == "right" ? 8u : 32u;
        OpenGame();
        if (captureState != null && captureState.ReadInt32(52) != 0)
            throw new InvalidOperationException("画面已冻结，本次鼠标键没有按下。");
        CheckStep();
        Send(new []{MouseInput(0, 0, down)});
        try
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < millis)
            {
                CheckFocus();
                CheckStep();
                Thread.Sleep((int)Math.Min(8, Math.Max(1, millis - clock.ElapsedMilliseconds)));
            }
        }
        finally { Send(new []{MouseInput(0, 0, down * 2u)}, false); }
    }

    private static void Button(string name)
    {
        HoldButton(name, 95);
    }
    private static void Click(double x, double y)
    {
        if(x<0 || x>=1 || y<0 || y>=1) throw new ArgumentOutOfRangeException("click coordinates");
        CheckFocus();
        Rect rect;
        if(!GetClientRect(window,out rect)) throw new InvalidOperationException("Missing client bounds.");
        var point=new Point { X=(int)((rect.Right-rect.Left)*x), Y=(int)((rect.Bottom-rect.Top)*y) };
        ClientToScreen(window,ref point);
        if(!SetCursorPos(point.X,point.Y)) throw new InvalidOperationException("Cursor could not move.");
        Thread.Sleep(65);
        Send(new []{MouseInput(0,0,2)});
        try { Thread.Sleep(70); }
        finally { Send(new []{MouseInput(0,0,4)},false); }
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        SetProcessDPIAware();
        timeBeginPeriod(1);
        try
        {
            if (args.Length == 0) throw new ArgumentException("Expected an input command.");
            int first = 0;
            int previousTerrainStops = -1;
            if (args[0] == "--await-resume")
            {
                int pid = int.Parse(args[1]);
                OpenGame();
                uint owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner != pid || captureState == null || captureState.ReadInt32(56) != pid)
                    throw new InvalidOperationException("鼠标输入准备时游戏进程已改变。");
                CheckFocus();
                recordedInput = captureState.ReadInt32(12) >= 4;
                var cursor = new CursorInfo { Size=Marshal.SizeOf(typeof(CursorInfo)) };
                bool visiblePointer = GetCursorInfo(ref cursor) && (cursor.Flags & 1) != 0;
                heldCamera = recordedInput && captureState.ReadInt32(52) != 0 && cameraView != null
                    && (cameraView.ReadInt32(40) == GuardedMove || !visiblePointer);
                Console.WriteLine("READY");
                Console.Out.Flush();
                if (Console.ReadLine() != "GO") return 1;
                first = 2;
                if (groundState != null && captureState.ReadInt32(12) < 12)
                    previousTerrainStops = groundState.ReadInt32(24);
            }
            for (int i=first;i<args.Length;)
            {
                string mode=args[i++];
                if (mode == "button" || (mode == "click" && i < args.Length &&
                    (args[i] == "left" || args[i] == "right" || args[i] == "middle")))
                {
                    Button(args[i++]);
                    continue;
                }
                if (mode == "hold-button")
                {
                    if (i + 1 >= args.Length) throw new ArgumentException("Expected hold-button <name> <millis>.");
                    HoldButton(args[i++], int.Parse(args[i++]));
                    continue;
                }
                OpenGame();
                if (mode=="jump-keys")
                {
                    JumpKeys(int.Parse(args[i++]), double.Parse(args[i++],CultureInfo.InvariantCulture));
                    continue;
                }
                CheckStep();
                if (mode=="eva")
                {
                    int expected=int.Parse(args[i++]);
                    uint owner;
                    GetWindowThreadProcessId(window,out owner);
                    if (groundState==null || captureState==null || captureState.ReadInt32(56)!=expected || owner!=expected)
                        throw new InvalidOperationException("空中操控读数不可用。");
                    var ready=Stopwatch.StartNew();
                    while (groundState.ReadInt32(12)==0 && ready.ElapsedMilliseconds<120)
                    {
                        CheckStep();
                        CheckFocus();
                        Thread.Sleep(4);
                    }
                    evaOnly=true;
                    CheckStep();
                }
                else if (mode=="cockpit")
                {
                    if (captureState==null || flightState==null)
                        throw new InvalidOperationException("当前飞船控制没有应答。");
                    var ready=Stopwatch.StartNew();
                    while (flightState.ReadInt32(16)==0 && ready.ElapsedMilliseconds<150)
                    {
                        CheckStep();
                        CheckFocus();
                        Thread.Sleep(5);
                    }
                    if (flightState.ReadInt32(16)==0)
                        throw new InvalidOperationException("未确认在驾驶座，本步没有发出驾驶按键。");
                    cockpitOnly=true;
                }
                else if (mode=="liftoff") LiftOff();
                else if (mode=="cruise") StartCruise();
                else if (mode=="glance")
                {
                    string side=args[i++];
                    if (!cockpitOnly || (side!="left" && side!="right"))
                        throw new ArgumentException("Expected cockpit glance left or right.");
                    RunMove("ALT",420,side=="left" ? -210 : 210,0,true);
                }
                else if (mode=="wait")
                {
                    int millis=int.Parse(args[i++]);
                    if(millis<0 || millis>5000) throw new ArgumentOutOfRangeException("wait");
                    var wait = Stopwatch.StartNew();
                    while (wait.ElapsedMilliseconds < millis)
                    {
                        CheckStep();
                        Thread.Sleep((int)Math.Min(12, Math.Max(1, millis - wait.ElapsedMilliseconds)));
                    }
                }
                else if (mode=="click")
                {
                    double x, y;
                    if (i+1 >= args.Length || !double.TryParse(args[i++],NumberStyles.Float,CultureInfo.InvariantCulture,out x)
                        || !double.TryParse(args[i++],NumberStyles.Float,CultureInfo.InvariantCulture,out y))
                        throw new ArgumentException("click 需要两个窗口坐标；按鼠标键请用 button left 或 button right。");
                    Click(x,y);
                }
                else if (mode=="aim") { Aim(args[i++],int.Parse(args[i++]),int.Parse(args[i++]),int.Parse(args[i++])); }
                else if (mode=="move")
                {
                    string following=i+5<args.Length && args[i+4]=="move" ? args[i+5] : null;
                    RunMove(args[i++],int.Parse(args[i++]),int.Parse(args[i++]),int.Parse(args[i++]),false,following);
                }
                else { throw new ArgumentException("Expected wait, click, or move."); }
            }
            if (previousTerrainStops >= 0 && groundState.ReadInt32(24) != previousTerrainStops)
                Console.WriteLine("legacy_walk_limited");
            return 0;
        }
        catch(StepEnded stop) { Console.WriteLine(stop.Message); return 0; }
        catch(Exception err) { Console.Error.WriteLine(err.Message); return 1; }
        finally
        {
            foreach(ushort scan in carried) Send(new[]{Key(scan,true)},false);
            if (cameraView!=null) cameraView.Dispose();
            if (cameraMap!=null) cameraMap.Dispose();
            if (captureState!=null) captureState.Dispose();
            if (groundState!=null) groundState.Dispose();
            if (flightState!=null) flightState.Dispose();
            timeEndPeriod(1);
        }
    }
}



