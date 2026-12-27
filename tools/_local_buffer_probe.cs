// 本机流转播放侧缓冲探针（开发用，不参与产品运行）。
// 直接用产品程序集里的 PlaybackGroup + AudioBroadcastBuffer，向本机一块输出设备
// 输出按 10ms 一批、带可选时钟漂移的合成 PCM，统计水位/欠载/重采样跟随值。
// 用法：_local_buffer_probe.exe <目标缓冲ms> <秒数> [来源时钟偏差ppm]
using CSCore;
using CSCore.CoreAudioAPI;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;

internal static class LocalBufferProbe
{
    private static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                Console.Error.WriteLine("ERR " + e.GetType().FullName + ": " + e.Message);
                Console.Error.WriteLine(e.StackTrace);
            }
            return 2;
        }
    }

    private static int Run(string[] args)
    {
        int targetMs = args.Length > 0 ? int.Parse(args[0]) : 10;
        int seconds = args.Length > 1 ? int.Parse(args[1]) : 20;
        double ppm = args.Length > 2 ? double.Parse(args[2]) : 0;
        var asm = Assembly.LoadFrom(@"C:\project\AudioStream\AudioStream\bin\Debug\AudioStream.exe");

        using (var enumerator = new MMDeviceEnumerator())
        using (var devices = enumerator.EnumAudioEndpoints(DataFlow.Render, DeviceState.Active))
        {
            MMDevice device = null;
            for (int i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                if (d.FriendlyName.IndexOf("远程音频", StringComparison.OrdinalIgnoreCase) >= 0 || device == null) device = d;
                Console.WriteLine("render[" + i + "]: " + d.FriendlyName + " mix=" + DescribeFormat(d.DeviceFormat));
            }
            if (device == null) { Console.WriteLine("没有输出设备"); return 1; }

            // 共享模式混音格式是 32 位浮点；用同一格式喂 PlaybackGroup（与真实采集格式一致）
            WaveFormat format = new WaveFormatExtensible(device.DeviceFormat.SampleRate, 32, 2, AudioSubTypes.IeeeFloat);
            Type bufferType = asm.GetType("AudioStream.AudioServer.Model.AudioBroadcastBuffer", true);
            Type specType = asm.GetType("AudioStream.AudioServer.PlaybackTargetSpec", true);
            Type tuningType = asm.GetType("AudioStream.AudioServer.PlaybackTuning", true);
            Type groupType = asm.GetType("AudioStream.AudioServer.PlaybackGroup", true);

            int capacityMs = Math.Max(120, targetMs * 2);
            int capacity = Math.Max(format.BlockAlign * 8, (int)(format.BytesPerSecond * capacityMs / 1000.0));
            object buffer = Activator.CreateInstance(bufferType, new object[] { capacity });

            object spec = Activator.CreateInstance(specType);
            specType.GetProperty("DeviceId").SetValue(spec, device.DeviceID, null);
            specType.GetProperty("DeviceName").SetValue(spec, device.FriendlyName, null);
            specType.GetProperty("Device").SetValue(spec, device, null);
            Type listType = typeof(List<>).MakeGenericType(specType);
            IList specs = (IList)Activator.CreateInstance(listType);
            specs.Add(spec);

            object tuning = tuningType.GetMethod("CreateForLocal", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, new object[] { targetMs });
            ConstructorInfo ctor = groupType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .First(c => c.GetParameters().Length == 5);
            object group = ctor.Invoke(new object[] { buffer, format, specs, 0f, tuning });
            MethodInfo pump = groupType.GetMethod("Pump", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo qualityProp = groupType.GetProperty("Quality", BindingFlags.Public | BindingFlags.Instance);

            int chunk = Math.Max(format.BlockAlign, (int)Math.Round(format.BytesPerSecond * 0.010));
            chunk = chunk / format.BlockAlign * format.BlockAlign;
            byte[] data = new byte[chunk];
            if (format.BitsPerSample == 32)
            {
                // 32-bit float 或 PCM：给一个很低的 440Hz 正弦，避免全零让某些设备进入节能路径
                for (int i = 0; i + format.BlockAlign <= chunk; i += format.BlockAlign)
                {
                    for (int c = 0; c < format.Channels; c++)
                    {
                        float v = 0.02f * (float)Math.Sin(2 * Math.PI * 440.0 * ((i / format.BlockAlign) / (double)format.SampleRate));
                        int at = i + c * 4;
                        if (at + 4 > chunk) break;
                        Buffer.BlockCopy(BitConverter.GetBytes(v), 0, data, at, 4);
                    }
                }
            }
            Console.WriteLine("format=" + DescribeFormat(format) + " target=" + targetMs + "ms capacity=" + capacityMs
                + "ms chunk=" + chunk + "B driftPpm=" + ppm + " seconds=" + seconds);

            var sw = Stopwatch.StartNew();
            double intervalMs = 10.0 / (1.0 + ppm / 1e6);
            int total = (int)(seconds * 1000 / 10);
            int nextReport = 0;
            for (int i = 0; i < total; i++)
            {
                double due = i * intervalMs;
                while (sw.Elapsed.TotalMilliseconds < due) Thread.Sleep(0);
                bufferType.GetMethod("Write").Invoke(buffer, new object[] { data, 0, chunk });
                pump.Invoke(group, null);
                if (i >= nextReport)
                {
                    var q = qualityProp.GetValue(group, null);
                    Console.WriteLine("t=" + (i * 0.01).ToString("F0") + "s  " + Read(q, "Summary"));
                    nextReport = i + 50;
                }
            }
            var last = qualityProp.GetValue(group, null);
            Console.WriteLine("FINAL level=" + Read(last, "LevelMs") + " target=" + Read(last, "TargetLevelMs")
                + " capacity=" + Read(last, "CapacityMs") + " underruns=" + Read(last, "Underruns")
                + " silenceMs=" + Read(last, "SilenceMs") + " driftRepeatMs=" + Read(last, "DriftRepeatMs")
                + " driftDropMs=" + Read(last, "DriftDropMs") + " driftCorrections=" + Read(last, "DriftCorrections")
                + " resamplePpm=" + Read(last, "ResamplePpm") + " droppedMs=" + Read(last, "DroppedMs")
                + " servedBytes=" + Read(last, "ServedBytes"));
            try { groupType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance).Invoke(group, null); } catch { }
            try { bufferType.GetMethod("Dispose").Invoke(buffer, null); } catch { }
            device.Dispose();
        }
        return 0;
    }

    private static object Read(object obj, string name)
    {
        if (obj == null) return null;
        var p = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        return p == null ? null : p.GetValue(obj, null);
    }

    private static string DescribeFormat(WaveFormat f)
    {
        if (f == null) return "null";
        return f.SampleRate + "Hz/" + f.BitsPerSample + "bit/" + f.Channels + "ch/tag=" + f.WaveFormatTag;
    }
}
