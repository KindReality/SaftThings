using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace Experience;

internal static class CaptureSources
{
    // Enumeration only: never activate a camera or briefly open the default webcam.
    internal static string ResolveVideoName(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        MediaFactory.MFStartup().CheckError();
        try
        {
            using var attributes = MediaFactory.MFCreateAttributes(1);
            attributes.Set(CaptureDeviceAttributeKeys.SourceType, CaptureDeviceAttributeKeys.SourceTypeVidcap).CheckError();
            Marshal.ThrowExceptionForHR(EnumDeviceSources(attributes.NativePointer, out var array, out var count));
            var devices = new List<(string Name, string Link)>();
            var sources = Enumerable.Range(0, checked((int)count)).Select(i => new IMFActivate(Marshal.ReadIntPtr(array, i * nint.Size))).ToArray();
            try
            {
                foreach (var source in sources)
                    devices.Add((source.GetAllocatedString(CaptureDeviceAttributeKeys.FriendlyName) ?? "", source.GetAllocatedString(CaptureDeviceAttributeKeys.SourceTypeVidcapSymbolicLink) ?? ""));
            }
            finally { foreach (var source in sources) source.Dispose(); Marshal.FreeCoTaskMem(array); }
            var usb = devices.Where(d => d.Link.Contains("usb#", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (usb.Length == 1) return usb[0].Name;
            return devices.Count == 1 ? devices[0].Name : "";
        }
        finally { MediaFactory.MFShutdown().CheckError(); }
    }
    [DllImport("mf.dll", EntryPoint = "MFEnumDeviceSources")] private static extern int EnumDeviceSources(nint attributes, out nint devices, out uint count);
}
