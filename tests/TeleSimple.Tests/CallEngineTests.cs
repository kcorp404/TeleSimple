using System.Text.Json;
using TeleSimple.Core.Calls;

namespace TeleSimple.Tests;

/// <summary>Native smoke tests for the call engine: load, protocol, instance lifetime, device ids. No network.</summary>
public sealed class CallEngineTests
{
    private static bool Present => File.Exists(Path.Combine(AppContext.BaseDirectory, "ntgcalls.dll"));

    [Fact]
    public void Engine_loads_and_reports_a_tgcalls_protocol()
    {
        if (!Present) return; // not fetched in this checkout
        Assert.True(CallEngine.IsAvailable(out var error), error);
        var p = CallEngine.Protocol();
        Assert.True(p.UdpReflector);
        Assert.True(p.MinLayer > 0 && p.MaxLayer >= p.MinLayer);
        Assert.NotEmpty(p.LibraryVersions);
        Assert.All(p.LibraryVersions, v => Assert.Matches(@"^\d+\.\d+\.\d+$", v));
    }

    [Fact]
    public void Instance_starts_and_stops()
    {
        if (!Present) return;
        using var engine = new CallEngine();
        engine.Stop(12345); // stopping an unknown call is harmless
    }

    [Fact]
    public void Device_metadata_matches_ntgcalls_format()
    {
        var mic = JsonDocument.Parse(CallEngine.DefaultAudioDevice(true)).RootElement;
        Assert.True(mic.GetProperty("is_microphone").GetBoolean());
        Assert.Equal(0, mic.GetProperty("index").GetInt32());
        Assert.Equal("default", mic.GetProperty("uid").GetString());
        var comms = JsonDocument.Parse(CallEngine.DefaultAudioDevice(false, true)).RootElement;
        Assert.Equal(1, comms.GetProperty("index").GetInt32());
        Assert.False(comms.GetProperty("is_microphone").GetBoolean());
        const string path = @"\\?\usb#vid_1&pid_2#x#{65e8773d-8f56-11d0-a3b9-00a0c9191e8d}\global";
        var cam = JsonDocument.Parse(CallEngine.CameraDevice(path)).RootElement;
        Assert.Equal(path, cam.GetProperty("id").GetString());
    }
}
