using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LanSpeaker.Core;

/// <summary>
/// Stable PC identity for discovery/hello: "pc-" + 16 lowercase hex characters,
/// persisted under %LOCALAPPDATA%\LAN-Speaker\device-id so it survives restarts.
/// If persistence is unavailable the generated identity is still valid for the
/// lifetime of the process.
/// </summary>
public static class DeviceIdentity
{
    private static readonly Regex StoredIdPattern = new("^pc-[0-9a-f]{16}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly object FallbackGate = new();
    private const string FileName = "device-id";
    private static string? _fallbackId;

    public static bool IsValidStoredId(string? id) => id is not null && StoredIdPattern.IsMatch(id);

    public static (string DeviceId, string DeviceName) LoadOrCreate(string? storageDirectory = null)
    {
        string directory = storageDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LAN-Speaker");
        string deviceId = TryReadPersisted(directory) ?? CreateAndPersist(directory);
        string deviceName = NormalizeDeviceName(Environment.MachineName);
        return (deviceId, deviceName);
    }

    public static string GenerateDeviceId()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(8);
        return "pc-" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string NormalizeDeviceName(string? machineName)
    {
        string name = (machineName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            name = "Windows PC";
        }

        if (name.Length > 80)
        {
            name = name.Substring(0, 80);
        }

        return name;
    }

    private static string? TryReadPersisted(string directory)
    {
        try
        {
            string path = Path.Combine(directory, FileName);
            if (!File.Exists(path))
            {
                return null;
            }

            string content = File.ReadAllText(path).Trim();
            return IsValidStoredId(content) ? content : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string CreateAndPersist(string directory)
    {
        string id = GenerateDeviceId();
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, FileName), id);
            return id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Persisting the device id is best effort; keep a stable in-process fallback
            // so repeated LoadOrCreate calls still report the same identity.
            lock (FallbackGate)
            {
                return _fallbackId ??= id;
            }
        }
    }
}
