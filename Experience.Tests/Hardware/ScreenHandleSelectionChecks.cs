using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using Experience;
using Forms = System.Windows.Forms;

internal static class ScreenHandleSelectionChecks
{
    internal static async Task Run()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                var folder = Path.Combine(Path.GetTempPath(), "Experience-handle-selection-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                try
                {
                    var path = Path.Combine(folder, "settings.json");
                    var original = new PointOptions();
                    var options = new ExperienceOptions { ConfigurationMode = true, DisplayScreens = new() { ["display"] =
                        [new() { Id="video", Name="video" }, new() { Id="video2", Name="video2", Type="video" }, new() { Id="video3", Name="video3", Type="video" }] } };
                    File.WriteAllText(path, JsonSerializer.Serialize(options));
                    using var window = new MainWindow("display", options) { ClientSize = new(800, 600) };
                    PointCalibration? calibration = null;
                    async Task Reload()
                    {
                        options = ExperienceOptions.Parse(await File.ReadAllTextAsync(path));
                        window.UpdateOptions(options); calibration!.ConfigurationChanged(options);
                    }
                    calibration = new(() => options, () => window.Surfaces, new(path), Reload);
                    await using (calibration)
                    {
                        window.AttachCalibration(calibration); _ = window.Handle;
                        ScreenOptions Screen(string id) => options.ScreensFor("display").Single(s => s.Id == id);
                        void Mouse(uint message, double x, double y, int buttons=0) => SendMessage(window.Handle, message, buttons,
                            (nint)(((int)Math.Round(y*(window.ClientSize.Height-1))<<16)|(int)Math.Round(x*(window.ClientSize.Width-1))));
                        async Task Idle()
                        {
                            var deadline=Environment.TickCount64+5000;
                            while (calibration.Busy || calibration.Editing) { if(Environment.TickCount64>deadline)throw new TimeoutException("video screen edit did not finish.");await Task.Delay(15); }
                        }
                        async Task ClickCorner(string expected)
                        {
                            Mouse(0x201,.005,.005,1);
                            Check(calibration.SelectedScreen?.ScreenId==expected,"Overlapping corner selects "+expected);
                            Mouse(0x202,.005,.005);await Idle();
                        }
                        calibration.SelectScreen(window.Surface("video3"));
                        await ClickCorner("video3");
                        await ClickCorner("video");await ClickCorner("video2");await ClickCorner("video3");
                        await Task.Delay(1050);
                        Mouse(0x201,.005,.005,1);
                        Check(calibration.SelectedScreen?.ScreenId=="video3","A paused corner press keeps the selected video screen");
                        Mouse(0x200,.12,.10,1);Mouse(0x202,.12,.10);await Idle();
                        Check(Screen("video3").Points.TopLeft.X>.05 && Screen("video2").Points==original && Screen("video").Points==original,
                            "Point dragging changes only the selected video screen");
                        Mouse(0x201,.75,.70,1);Mouse(0x202,.75,.70);await Idle();
                        Check(calibration.SelectedScreen?.ScreenId=="video3","A body press keeps the video screen selected for deletion");
                        SendMessage(window.Handle,0x100,(int)Forms.Keys.Delete,0);await Idle();
                        Check(options.ScreensFor("display").All(s=>s.Id!="video3") && options.ScreensFor("display").Count==2,
                            "Delete removes the selected video screen and preserves other screens");
                        calibration.SelectScreen(window.Surface("video2"));
                        var doubleClick=typeof(MainWindow).GetMethod("OnMouseDoubleClick",BindingFlags.Instance|BindingFlags.NonPublic)!;
                        doubleClick.Invoke(window,[new Forms.MouseEventArgs(Forms.MouseButtons.Left,2,400,0,0)]);await Idle();
                        Check(Screen("video2").Points.Vertices.Count==5 && Screen("video").Points==original,
                            "Double-clicking an overlapping edge inserts into the selected video screen");
                        Mouse(0x201,.25,.003,1);
                        Check(calibration.SelectedScreen?.ScreenId=="video2","An overlapping edge belongs to the selected video screen");
                        Mouse(0x200,.25,.09,1);Mouse(0x202,.25,.09);await Idle();
                        var vertices=Screen("video2").Points.Vertices;
                        Check(vertices[0].Y>.04 && Math.Abs(vertices[0].Y-vertices[1].Y)<.005 && Screen("video").Points==original,
                            "video screen edge dragging translates its endpoints without editing the underlying video");
                    }
                    done.TrySetResult();
                }
                catch(Exception ex){done.TrySetException(ex);}
                finally {Directory.Delete(folder,true);dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);}
            });
            Dispatcher.Run();
        }) {IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
    private static void Check(bool value,string message){if(!value)throw new Exception(message);Console.WriteLine("PASS "+message);}
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd,uint message,nint w,nint l);
}
