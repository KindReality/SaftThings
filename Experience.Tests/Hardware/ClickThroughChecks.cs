using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Experience;
using Forms=System.Windows.Forms;

internal static class ClickThroughChecks
{
    internal static Task Run() => BackgroundChecks.OnDispatcher(async () =>
    {
        var root=Path.Combine(Path.GetTempPath(),"Experience-clickthrough-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var state=Path.Combine(root,"target.json"); var original=Forms.Cursor.Position;
        var start=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false};start.ArgumentList.Add("--clickthrough-target");start.ArgumentList.Add(state);
        using var target=Process.Start(start) ?? throw new Exception("Input target did not start.");
        MainWindow? window=null; PointCalibration? calibration=null;
        try
        {
            await Until(()=>File.Exists(state));
            var display=Forms.Screen.PrimaryScreen!.DeviceName;
            var shape=new PointOptions {Enabled=true,TopLeft=new(.4,.35),TopRight=new(.65,.35),BottomRight=new(.65,.6),BottomLeft=new(.4,.6)};
            var video=new ScreenOptions {Id="canvas",Name="Canvas",Points=shape};
            var options=new ExperienceOptions {ConfigurationMode=true,DisplayBackgrounds=new(){[display]=new(){IsTransparent=true}},DisplayScreens=new(){[display]=[video]}};
            window=new(display,options);window.Start();
            var settings=Path.Combine(root,"settings.json");
            File.WriteAllText(settings,JsonSerializer.Serialize(options));
            calibration=new(()=>options,()=>window.Surfaces,new(settings),async ()=>
            {
                options=ExperienceOptions.Parse(await File.ReadAllTextAsync(settings));
                window.UpdateOptions(options);calibration!.ConfigurationChanged(options);
            });
            window.AttachCalibration(calibration);
            await Until(()=>window.State==RendererState.Idle && window.Region is not null);
            Point At(double x,double y)=>window.PointToScreen(new((int)(x*(window.ClientSize.Width-1)),(int)(y*(window.ClientSize.Height-1))));
            int Owner(Point at){GetWindowThreadProcessId(WindowFromPoint(at),out var pid);return (int)pid;}
            int Clicks(){try{return JsonDocument.Parse(File.ReadAllText(state)).RootElement.GetProperty("Clicks").GetInt32();}catch(IOException){return -1;}catch(JsonException){return -1;}}
            bool GestureFinished(int count,Point end)
            {
                try
                {
                    using var json=JsonDocument.Parse(File.ReadAllText(state));var data=json.RootElement;
                    return data.GetProperty("Clicks").GetInt32()==count && data.GetProperty("Moves").GetInt32()>0 &&
                        data.GetProperty("Events").GetString() is { } events && events.StartsWith('D') && events.EndsWith('U') &&
                        !data.GetProperty("Captured").GetBoolean() && data.GetProperty("EndX").GetInt32()==end.X && data.GetProperty("EndY").GetInt32()==end.Y;
                }
                catch(IOException){return false;}catch(JsonException){return false;}
            }
            var empty=At(.1,.2);
            Check(Owner(empty)==target.Id,"Transparent background hit-testing reaches a different process.");
            Forms.Cursor.Position=empty;Click();await Until(()=>Clicks()==1);
            Check(true,"A real mouse click passes through the GPU window to the background application.");
            var body=At(.45,.4);
            window.UpdateOptions(options with {ConfigurationMode=false});
            await Until(()=>window.State==RendererState.Idle && Owner(body)==target.Id);
            Check(!window.Visible,"An idle transparent presentation removes its window from desktop composition.");
            window.UpdateOptions(options);
            Forms.Cursor.Position=empty;Button(true);await Until(()=>Clicks()==2);
            Forms.Cursor.Position=At(.25,.3);await Task.Delay(60);
            Forms.Cursor.Position=body;await Task.Delay(60);Button(false);
            await Until(()=>GestureFinished(2,body));
            Check(!window.Capture && calibration.SelectedScreen is null,"A background press keeps move and release in the background process, even across an Experience screen.");
            await Until(()=>Owner(body)==Environment.ProcessId);
            Check(Owner(body)==Environment.ProcessId,"Editable video body retains mouse input.");
            Forms.Cursor.Position=body;Button(true);await Until(()=>window.Capture);
            var end=At(.18,.22);Forms.Cursor.Position=end;await Task.Delay(80);
            Check(window.Capture && Clicks()==2,"An Experience press keeps editing capture while moving over transparent background.");
            Button(false);await Until(()=>!window.Capture && !calibration.Busy && !calibration.Editing);
            Check(Clicks()==2 && options.ScreensFor(display).Single().Points!=shape,"Experience receives release and saves the movement without leaking the gesture to the background.");
            options=options with {DisplayScreens=new(){[display]=[video]}};
            window.UpdateOptions(options);calibration.ConfigurationChanged(options);await Task.Delay(500);
            Forms.Cursor.Position=empty;Click();await Until(()=>Clicks()==3);
            Check(!window.Capture,"Background input works again after editing releases capture.");
            window.UpdateOptions(options with {DisplayBackgrounds=new(){[display]=new(){IsTransparent=false}}});
            Check(window.Region is null && Owner(empty)==Environment.ProcessId,"An opaque background keeps the full window interactive.");
            var mask=new ScreenOptions {Id="mask",Name="background",Type="background",Points=new(){Enabled=true,TopLeft=new(.25,.25),TopRight=new(.75,.25),BottomRight=new(.75,.75),BottomLeft=new(.25,.75)}};
            options=options with {DisplayScreens=new(){[display]=[mask,video]}};window.UpdateOptions(options);
            Check(Owner(At(.3,.5))==target.Id && Owner(empty)==Environment.ProcessId,"Global mask aperture passes clicks while its opaque exterior remains intact.");
            var moved=new PointOptions {Enabled=true,TopLeft=new(.1,.1),TopRight=new(.2,.1),BottomRight=new(.2,.2),BottomLeft=new(.1,.2)};
            window.Surface("canvas").PreviewPoints(moved);
            Check(Owner(At(.15,.15))==Environment.ProcessId && Owner(At(.5,.5))==target.Id,"Input geometry follows a previewed screen movement before saving.");
            window.Surface("canvas").PreviewPoints(null);
            await window.FadeBackgroundAsync(true,0);
            Check(window.Region is null && Owner(At(.3,.5))==Environment.ProcessId,"Background fade-to-black remains fully visible and blocks click-through.");
            await window.FadeBackgroundAsync(false,0);
            Check(Owner(At(.3,.5))==target.Id,"Fading back to transparent restores background click-through.");
            options=options with {DisplayScreens=new(){[display]=[mask with {Points=new()}]}};
            window.UpdateOptions(options);
            Check(Owner(At(.99,.02))==target.Id && Owner(At(.5,.5))==target.Id,"Hidden guides on a full-display background mask do not block browser controls.");
            window.UpdateOptions(options with {ConfigurationMode=false});
            Check(Owner(At(.5,.5))==target.Id,"A disabled background mask allows desktop input outside configuration mode.");
            Check(!window.Visible,"A disabled background mask leaves the presentation window hidden.");
            window.UpdateOptions(options with {ConfigurationMode=false,DisplayScreens=new(){[display]=[mask]}});
            Check(window.Visible && window.Region is null,"An enabled background mask remains rendered outside configuration mode.");
        }
        finally
        {
            Button(false);
            if(calibration is not null)await calibration.DisposeAsync();
            if(window is not null){await window.ShutdownWindowAsync();window.Dispose();}
            if(!target.HasExited){target.CloseMainWindow();if(!target.WaitForExit(2000))target.Kill(true);}
            Forms.Cursor.Position=original;
            Directory.Delete(root,true);
        }
    });
    internal static void RunTarget(string path)
    {
        var thread=new Thread(()=>
        {
            using var form=new Forms.Form {Text="Experience cross-process input test",FormBorderStyle=Forms.FormBorderStyle.None,StartPosition=Forms.FormStartPosition.Manual,Bounds=Forms.Screen.PrimaryScreen!.Bounds,BackColor=Color.DarkSlateBlue,ShowInTaskbar=false};
            var clicks=0;var moves=0;var events="";var end=Point.Empty;
            void Save()=>File.WriteAllText(path,JsonSerializer.Serialize(new {Clicks=clicks,Moves=moves,Events=events,Captured=form.Capture,EndX=end.X,EndY=end.Y}));
            form.Shown+=(_,_)=>Save();
            form.MouseDown+=(_,e)=>{if(e.Button!=Forms.MouseButtons.Left)return;clicks++;moves=0;events="D";form.Capture=true;Save();};
            form.MouseMove+=(_,_)=>{if(!form.Capture)return;moves++;events+="M";Save();};
            form.MouseUp+=(_,e)=>{if(e.Button!=Forms.MouseButtons.Left)return;end=form.PointToScreen(e.Location);events+="U";form.Capture=false;Save();};
            Forms.Application.Run(form);
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();thread.Join();
    }
    private static async Task Until(Func<bool> ready){using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));while(!ready())await Task.Delay(20,timeout.Token);}
    private static void Check(bool ok,string text){if(!ok)throw new Exception(text);Console.WriteLine("PASS "+text);}
    private static void Click()
    {
        var inputs=new[]{new Input{Type=0,Data=new(){Mouse=new(){Flags=2}}},new Input{Type=0,Data=new(){Mouse=new(){Flags=4}}}};
        if(SendInput(2,inputs,Marshal.SizeOf<Input>())!=2)throw new Exception("Native click injection failed.");
    }
    private static void Button(bool down)
    {
        var input=new Input{Type=0,Data=new(){Mouse=new(){Flags=down?2u:4u}}};
        if(SendInput(1,[input],Marshal.SizeOf<Input>())!=1)throw new Exception("Native mouse button injection failed.");
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input {public uint Type;public Data Data;}
    [StructLayout(LayoutKind.Explicit)] private struct Data {[FieldOffset(0)]public Mouse Mouse;}
    [StructLayout(LayoutKind.Sequential)] private struct Mouse {public int X,Y;public uint Data,Flags,Time;public nuint Extra;}
    [DllImport("user32.dll")]private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")]private static extern uint GetWindowThreadProcessId(nint hwnd,out uint process);
    [DllImport("user32.dll",SetLastError=true)]private static extern uint SendInput(uint count,Input[] inputs,int size);
}
