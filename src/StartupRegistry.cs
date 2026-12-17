using System.IO;
using System.Media;
using Microsoft.Win32;

namespace RavenHud;

internal static class StartupRegistry
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RavenHUD";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, out string error)
    {
        error = "";
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                error = "Не удалось открыть ветку автозагрузки реестра.";
                return false;
            }

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe) || !exe.EndsWith("RavenHud.exe", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Автозапуск доступен только для собранного RavenHud.exe.";
                    return false;
                }
                key.SetValue(ValueName, $"\"{exe}\" --minimized");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

internal static class SoftChime
{
    private static readonly byte[] WavBytes = BuildSoftChimeWav();

    public static void Play()
    {
        try
        {
            using MemoryStream ms = new(WavBytes, writable: false);
            using SoundPlayer player = new(ms);
            player.Play();
        }
        catch
        {
        }
    }

    private static byte[] BuildSoftChimeWav()
    {
        const int sampleRate = 22050;
        const double durationSec = 0.14;
        int samples = (int)(sampleRate * durationSec);
        int dataBytes = samples * 2;

        using MemoryStream ms = new(44 + dataBytes);
        using BinaryWriter bw = new(ms);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int i = 0; i < samples; i++)
        {
            double t = (double)i / sampleRate;
            double env = Math.Sin(Math.PI * i / samples);
            env *= env;
            double freq = t < 0.065 ? 660.0 : 880.0;
            double sample = Math.Sin(2.0 * Math.PI * freq * t) * env * 0.22;
            bw.Write((short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue));
        }

        return ms.ToArray();
    }
}
