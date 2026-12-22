using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;

namespace GamingApp.Audio;

public class AudioDeviceInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
    public bool IsCapture { get; set; }
    public override string ToString() => Name + (IsDefault ? "  (standaard)" : "");
}

public static class DeviceList
{
    public static List<AudioDeviceInfo> GetCaptureDevices()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var en = new MMDeviceEnumerator();
            var def = en.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                ? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).ID : null;
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                list.Add(new AudioDeviceInfo { Id = d.ID, Name = d.FriendlyName, IsDefault = d.ID == def, IsCapture = true });
                d.Dispose();
            }
        }
        catch { }
        return list;
    }

    public static List<AudioDeviceInfo> GetRenderDevices()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var en = new MMDeviceEnumerator();
            var def = en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID : null;
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                list.Add(new AudioDeviceInfo { Id = d.ID, Name = d.FriendlyName, IsDefault = d.ID == def, IsCapture = false });
                d.Dispose();
            }
        }
        catch { }
        return list;
    }

    public static MMDevice GetDevice(string id, DataFlow fallbackFlow)
    {
        using var en = new MMDeviceEnumerator();
        if (!string.IsNullOrEmpty(id))
        {
            try { return en.GetDevice(id); } catch { }
        }
        try
        {
            var role = fallbackFlow == DataFlow.Capture ? Role.Communications : Role.Multimedia;
            if (en.HasDefaultAudioEndpoint(fallbackFlow, role))
                return en.GetDefaultAudioEndpoint(fallbackFlow, role);
            if (en.HasDefaultAudioEndpoint(fallbackFlow, Role.Console))
                return en.GetDefaultAudioEndpoint(fallbackFlow, Role.Console);
        }
        catch { }
        return null;
    }

    public static string DefaultRenderId()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            if (en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
        }
        catch { }
        return "";
    }
}
