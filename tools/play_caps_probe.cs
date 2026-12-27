// 播放端采样率能力探针（开发用）：对每块活动输出设备，用 WASAPI 共享模式问
// IEEE float 32bit 双声道在候选采样率下是否被接受。
using System;
using CSCore;
using CSCore.CoreAudioAPI;

internal static class PlayCapsProbe
{
    private static int Main()
    {
        int[] rates = { 192000, 96000, 88200, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000 };
        using (var enumerator = new MMDeviceEnumerator())
        using (var devices = enumerator.EnumAudioEndpoints(DataFlow.Render, DeviceState.Active))
        {
            Console.WriteLine("render devices=" + devices.Count);
            for (int i = 0; i < devices.Count; i++)
            {
                using (var device = devices[i])
                {
                    Console.WriteLine("DEVICE: " + device.FriendlyName + " | " + device.DeviceID);
                    try
                    {
                        var mix = device.DeviceFormat;
                        Console.WriteLine("  mix: " + (mix == null ? "null" : mix.SampleRate + "Hz " + mix.BitsPerSample + "bit ch=" + mix.Channels + " enc=" + mix.WaveFormatTag));
                    }
                    catch (Exception e) { Console.WriteLine("  mix ERR " + e.Message); }
                    AudioClient client = null;
                    try { client = AudioClient.FromMMDevice(device); }
                    catch (Exception e) { Console.WriteLine("  AudioClient ERR " + e.Message); continue; }
                    using (client)
                    {
                        foreach (var rate in rates)
                        {
                            try
                            {
                                var wf = new WaveFormatExtensible(rate, 32, 2, AudioSubTypes.IeeeFloat);
                                WaveFormat closest;
                                var ok = client.IsFormatSupported(AudioClientShareMode.Shared, wf, out closest);
                                Console.WriteLine("  " + rate + "Hz float32/stereo shared: " + (ok ? "YES" : "no") + (ok ? "" : (closest != null ? " (closest " + closest.SampleRate + "/" + closest.BitsPerSample + "bit/" + closest.Channels + "ch)" : "")));
                            }
                            catch (Exception e) { Console.WriteLine("  " + rate + " ERR " + e.Message); }
                        }
                    }
                }
            }
        }
        return 0;
    }
}
