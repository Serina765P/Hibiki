using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace LanSpeaker.Audio;

public sealed record CaptureDeviceInfo(string Id, string FriendlyName, bool IsDefault);

public sealed record CaptureDeviceSnapshot(IReadOnlyList<CaptureDeviceInfo> Devices, string? DefaultDeviceId, string? Error)
{
    public static CaptureDeviceSnapshot Empty(string error) => new(Array.Empty<CaptureDeviceInfo>(), null, error);
}

/// <summary>
/// Enumerates active WASAPI render endpoints and identifies the system default
/// playback device (Role.Multimedia). Never throws; failures are returned as a
/// user-readable message so the UI can show "no audio device" gracefully.
/// </summary>
public static class CaptureDeviceEnumerator
{
    private const string FallbackName = "Audio output device";

    public static CaptureDeviceSnapshot Query()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            string? defaultId = null;
            try
            {
                if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                {
                    using MMDevice defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    defaultId = defaultDevice.ID;
                }
            }
            catch (COMException)
            {
                defaultId = null;
            }
            catch (InvalidOperationException)
            {
                defaultId = null;
            }

            var devices = new List<CaptureDeviceInfo>();
            MMDeviceCollection collection = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (MMDevice device in collection)
            {
                string id;
                string name;
                try
                {
                    id = device.ID;
                    name = SafeFriendlyName(device);
                }
                catch (COMException)
                {
                    // Device disappeared between enumeration and inspection.
                    continue;
                }
                finally
                {
                    device.Dispose();
                }

                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                devices.Add(new CaptureDeviceInfo(id, name, string.Equals(id, defaultId, StringComparison.Ordinal)));
            }

            if (defaultId is null)
            {
                // No explicit default endpoint: prefer the first active device so the
                // selector still has a sensible selection, and report no error.
                if (devices.Count > 0)
                {
                    CaptureDeviceInfo first = devices[0];
                    devices[0] = first with { IsDefault = true };
                    defaultId = first.Id;
                }
            }

            if (devices.Count == 0)
            {
                return CaptureDeviceSnapshot.Empty("No active audio output device was found. Connect speakers or headphones, then refresh.");
            }

            return new CaptureDeviceSnapshot(devices, defaultId, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return CaptureDeviceSnapshot.Empty($"Could not enumerate audio output devices: {ex.Message}");
        }
    }

    private static string SafeFriendlyName(MMDevice device)
    {
        try
        {
            string? name = device.FriendlyName;
            return string.IsNullOrWhiteSpace(name) ? FallbackName : name.Trim();
        }
        catch (COMException)
        {
            return FallbackName;
        }
    }
}
