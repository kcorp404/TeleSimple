using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using TeleSimple.Core.Calls;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>
/// Microphones, speakers and cameras for calls, described in NTgCalls' device metadata format.
/// Audio endpoints come from Windows (Core Audio ids via Windows.Devices.Enumeration); cameras
/// come from DirectShow, whose device paths are what WebRTC's capturer opens.
/// </summary>
public static class CallDevices
{
    public static async Task<CallDeviceList> EnumerateAsync()
    {
        var mics = new List<CallDevice> { new("Windows default", CallEngine.DefaultAudioDevice(true)), new("Default communications device", CallEngine.DefaultAudioDevice(true, true)) };
        var speakers = new List<CallDevice> { new("Windows default", CallEngine.DefaultAudioDevice(false)), new("Default communications device", CallEngine.DefaultAudioDevice(false, true)) };
        try
        {
            var inputs = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Media.Devices.MediaDevice.GetAudioCaptureSelector());
            var i = 2;
            foreach (var d in inputs) if (EndpointId(d.Id) is { } id) mics.Add(new CallDevice(d.Name, CallEngine.AudioDevice(true, i++, id)));
            var outputs = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Media.Devices.MediaDevice.GetAudioRenderSelector());
            i = 2;
            foreach (var d in outputs) if (EndpointId(d.Id) is { } id) speakers.Add(new CallDevice(d.Name, CallEngine.AudioDevice(false, i++, id)));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            Log.Warn("calls", "Audio device enumeration failed", ex);
        }
        var cameras = await Task.Run(Cameras);
        return new CallDeviceList(mics, speakers, cameras);
    }

    /// <summary>"\\?\SWD#MMDEVAPI#{0.0.1.00000000}.{guid}#{iface}" → "{0.0.1.00000000}.{guid}".</summary>
    internal static string? EndpointId(string deviceInterfaceId)
    {
        const string marker = "MMDEVAPI#";
        var start = deviceInterfaceId.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += marker.Length;
        var end = deviceInterfaceId.IndexOf('#', start);
        return end > start ? deviceInterfaceId[start..end] : null;
    }

    // ---- DirectShow video input devices (CLSID_VideoInputDeviceCategory)

    private static readonly Guid SystemDeviceEnum = new("62BE5D10-60EB-11d0-BD3B-00A0C911CE86");
    private static readonly Guid VideoInputCategory = new("860BB310-5D01-11d0-BD3B-00A0C911CE86");

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator([In] ref Guid category, out IEnumMoniker? enumerator, int flags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name, out object? value, IntPtr errorLog);
        [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string name, ref object value);
    }

    private static List<CallDevice> Cameras()
    {
        var result = new List<CallDevice>();
        try
        {
            var type = Type.GetTypeFromCLSID(SystemDeviceEnum);
            if (type == null || Activator.CreateInstance(type) is not ICreateDevEnum devEnum) return result;
            var category = VideoInputCategory;
            if (devEnum.CreateClassEnumerator(ref category, out var monikers, 0) != 0 || monikers == null) return result;
            var one = new IMoniker[1];
            var bagId = typeof(IPropertyBag).GUID;
            while (monikers.Next(1, one, IntPtr.Zero) == 0)
            {
                try
                {
                    one[0].BindToStorage(null!, null, ref bagId, out var bagObj);
                    if (bagObj is not IPropertyBag bag) continue;
                    bag.Read("FriendlyName", out var name, IntPtr.Zero);
                    bag.Read("DevicePath", out var path, IntPtr.Zero);
                    if (path is string p && p.Length > 0)
                        result.Add(new CallDevice(name as string ?? "Camera", CallEngine.CameraDevice(p)));
                    Marshal.ReleaseComObject(bagObj);
                }
                catch (COMException) { }
                finally
                {
                    Marshal.ReleaseComObject(one[0]);
                }
            }
            Marshal.ReleaseComObject(monikers);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Log.Warn("calls", "Camera enumeration failed", ex);
        }
        return result;
    }
}
