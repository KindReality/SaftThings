using System.Diagnostics;
using System.Runtime.InteropServices;
using Experience;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using Forms = System.Windows.Forms;

internal static class BackgroundGpuChecks
{
    internal static Task Run() => BackgroundChecks.OnDispatcher(async () =>
    {
        MediaFactory.MFStartup().CheckError();
        try
        {
            using var window = new Forms.Form { ShowInTaskbar = false };
            using var graphics = new GraphicsResources(window.Handle, 32, 32, "BACKGROUND-TEST"); graphics.Initialize();
            using var mask = new MaskLayer(graphics); long now = 0;
            using var fade = new BackgroundFadeLayer(graphics, () => now);
            using var staging = graphics.Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, 32, 32, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            var points = new PointOptions { Enabled = true, TopLeft = new(.25, .25), TopRight = new(.75, .25), BottomRight = new(.75, .75), BottomLeft = new(.25, .75) };
            byte[] Pixels()
            {
                using var buffer = graphics.SwapChain.GetBuffer<ID3D11Texture2D>(0); graphics.Context.CopyResource(staging, buffer);
                var map = graphics.Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try { var pixels = new byte[32 * 32 * 4]; for (var y = 0; y < 32; y++) Marshal.Copy(map.DataPointer + y * (int)map.RowPitch, pixels, y * 128, 128); return pixels; }
                finally { graphics.Context.Unmap(staging, 0); }
            }
            byte Alpha(byte[] pixels, int x, int y) => pixels[(y * 32 + x) * 4 + 3];
            void Draw() { graphics.BeginFrame(new(0, 0, 0, 0)); mask.Draw(points, inverse: true); fade.Draw(); }
            var complete = fade.Start(true, 2); now = Stopwatch.Frequency; Draw(); var half = Pixels();
            BackgroundChecks.Check(Math.Abs(Alpha(half, 16, 16) - 128) <= 1 && Alpha(half, 1, 1) == 255, "GPU: half fade blends black over the transparent aperture while the global mask remains opaque.");
            now = 2 * Stopwatch.Frequency; Draw();
            BackgroundChecks.Check(!complete.IsCompleted && Alpha(Pixels(), 16, 16) == 255, "GPU: fade-out reaches black before its presentation completion is signalled.");
            graphics.SwapChain.Present(0, PresentFlags.None).CheckError(); fade.Presented();
            BackgroundChecks.Check(complete.IsCompletedSuccessfully, "GPU: fade completion follows a successfully presented black frame.");
            _ = fade.Start(false, 0); Draw();
            BackgroundChecks.Check(Alpha(Pixels(), 16, 16) == 0 && Alpha(Pixels(), 1, 1) == 255, "GPU: fade-in reveals the background and leaves the global mask intact.");
            _ = fade.Start(true, 0); Draw();
            using var red = graphics.Device.CreateTexture2D<byte>(new byte[] { 0, 0, 255, 255 }, Format.B8G8R8A8_UNorm, 1, 1, 1, 1, BindFlags.ShaderResource);
            using var view = graphics.Device.CreateShaderResourceView(red);
            graphics.BeginScreenLayers();
            graphics.DrawLayer(view, 1, new(), VideoTransform.Inverse(new()), new() { Enabled = false });
            mask.Draw(points, cutout: true); graphics.FinishScreenLayers(); var foreground = Pixels();
            BackgroundChecks.Check(foreground[(1 * 32 + 1) * 4 + 2] == 255 && foreground[(16 * 32 + 16) * 4 + 2] == 0 && Alpha(foreground, 16, 16) == 255,
                "GPU: foreground video stays red above a black background fade; a mat cutout reveals the fade beneath it.");
        }
        finally { MediaFactory.MFShutdown().CheckError(); }
        await CheckPresentationCurtainAsync();
    });

    private static async Task CheckPresentationCurtainAsync()
    {
        using var browser = new Forms.Form { ShowInTaskbar = false };
        var screen = Forms.Screen.FromHandle(browser.Handle).Bounds;
        var bounds = new System.Drawing.Rectangle(screen.X + 16, screen.Y + 16, 128, 96);
        browser.Bounds = bounds;
        var foreground = GetForegroundWindow();
        using var curtain = new PresentationCurtain();
        curtain.Update(bounds, true);
        await curtain.FadeAsync(true, .05, CancellationToken.None);
        BackgroundChecks.Check(curtain.Visible && curtain.Opacity == 1 && curtain.Bounds == bounds &&
            GetForegroundWindow() == foreground, "The presentation curtain reaches full black without activating or changing displays.");
        BackgroundChecks.Check(TopmostGuard.RaiseAfter(browser.Handle) == curtain.Handle,
            "An interactive browser is placed below the active curtain.");
        curtain.Update(bounds, false);
        BackgroundChecks.Check(TopmostGuard.RaiseAfter(browser.Handle) == new nint(-1),
            "A hidden curtain releases the interactive player to the topmost band.");
        await curtain.FadeAsync(false, 0, CancellationToken.None);
        BackgroundChecks.Check(curtain.Opacity == 0, "The presentation curtain returns to fully transparent.");
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
