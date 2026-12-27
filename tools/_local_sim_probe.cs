// 本机流转缓冲算法的确定性模拟探针（开发用）：不碰真实声卡，
// 直接驱动产品里的 PlaybackGroup.BroadcastReaderSource，按来源/播放两端各自的时钟
// 灌入 10ms 块并调用 Read，看目标水位、欠载、重采样跟随值。用法：
//   _local_sim_probe.exe <目标ms> <秒数> <来源时钟偏差ppm> [播放端每次Read的ms]
using CSCore;
using CSCore.CoreAudioAPI;
using System;
using System.Reflection;

internal static class LocalSimProbe
{
    private static int Main(string[] args)
    {
        int targetMs = args.Length > 0 ? int.Parse(args[0]) : 10;
        int seconds = args.Length > 1 ? int.Parse(args[1]) : 30;
        double ppm = args.Length > 2 ? double.Parse(args[2]) : 0;
        double readMs = args.Length > 3 ? double.Parse(args[3]) : 10;
        var asm = Assembly.LoadFrom(@"C:\project\AudioStream\AudioStream\bin\Debug\AudioStream.exe");
        WaveFormat format = new WaveFormatExtensible(44100, 32, 2, AudioSubTypes.IeeeFloat);
        Type bufferType = asm.GetType("AudioStream.AudioServer.Model.AudioBroadcastBuffer", true);
        Type tuningType = asm.GetType("AudioStream.AudioServer.PlaybackTuning", true);
        Type groupType = asm.GetType("AudioStream.AudioServer.PlaybackGroup", true);
        Type statsType = asm.GetType("AudioStream.AudioServer.PlaybackQualityStats", true);
        Type sourceType = groupType.GetNestedType("BroadcastReaderSource", BindingFlags.NonPublic | BindingFlags.Public);
        int capacityMs = Math.Max(120, targetMs * 2);
        int capacity = Math.Max(format.BlockAlign * 8, (int)(format.BytesPerSecond * capacityMs / 1000.0));
        object buffer = Activator.CreateInstance(bufferType, new object[] { capacity });
        object reader = bufferType.GetMethod("CreateReader").Invoke(buffer, null);
        object tuning = tuningType.GetMethod("CreateForLocal", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { targetMs });
        object stats = Activator.CreateInstance(statsType);
        ConstructorInfo ctor = sourceType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)[0];
        object source = ctor.Invoke(new object[] { reader, format, tuning, stats });
        MethodInfo read = sourceType.GetMethod("Read", BindingFlags.Public | BindingFlags.Instance);

        int writeChunk = (int)(format.BytesPerSecond * 0.010); writeChunk = writeChunk / format.BlockAlign * format.BlockAlign;
        int readCount = (int)(format.BytesPerSecond * readMs / 1000.0); readCount = readCount / format.BlockAlign * format.BlockAlign;
        byte[] writeData = new byte[writeChunk];
        byte[] readData = new byte[readCount];
        double srcInterval = 10.0 / (1.0 + ppm / 1e6);
        double endMs = seconds * 1000.0;
        double nextSrc = 0, nextRead = 0;
        double sampleFrom = endMs / 2;
        double sumLevel = 0, maxLevel = 0, minLevel = double.MaxValue, sumPpm = 0;
        int samples = 0, reads = 0, writes = 0;
        while (true)
        {
            bool srcDue = nextSrc <= nextRead && nextSrc < endMs;
            bool readDue = !srcDue && nextRead < endMs;
            if (!srcDue && !readDue) break;
            if (srcDue)
            {
                bufferType.GetMethod("Write").Invoke(buffer, new object[] { writeData, 0, writeChunk });
                writes++;
                nextSrc += srcInterval;
            }
            else
            {
                read.Invoke(source, new object[] { readData, 0, readCount });
                reads++;
                int levelMs = (int)Read(stats, "LevelMs");
                int ppmNow = (int)Read(stats, "ResamplePpm");
                if (nextRead >= sampleFrom)
                {
                    samples++;
                    sumLevel += levelMs;
                    if (levelMs > maxLevel) maxLevel = levelMs;
                    if (levelMs < minLevel) minLevel = levelMs;
                    sumPpm += ppmNow;
                }
                nextRead += readMs;
            }
        }
        Console.WriteLine("target=" + targetMs.ToString().PadLeft(3) + "ms capacity=" + capacityMs + "ms ppm=" + ppm.ToString().PadLeft(7)
            + " read=" + readMs + "ms | avgLevel=" + (sumLevel / Math.Max(1, samples)).ToString("F1").PadLeft(6)
            + " min=" + minLevel.ToString("F0").PadLeft(3) + " max=" + maxLevel.ToString("F0").PadLeft(3)
            + " | avgPpm=" + (sumPpm / Math.Max(1, samples)).ToString("F0").PadLeft(7)
            + " | underruns=" + Read(stats, "Underruns") + " silenceMs=" + ((long)Read(stats, "SilenceBytes") / format.BytesPerSecond * 1000)
            + " driftRepeatMs=" + ((long)Read(stats, "DriftRepeatBytes") / format.BytesPerSecond * 1000)
            + " driftDropMs=" + ((long)Read(stats, "DriftDropBytes") / format.BytesPerSecond * 1000)
            + " droppedBytes=" + bufferType.GetMethod("get_DroppedBytes", BindingFlags.Public | BindingFlags.Instance).Invoke(buffer, null)
            + " writes=" + writes + " reads=" + reads);
        return 0;
    }

    private static object Read(object obj, string name)
    {
        var f = obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance);
        if (f != null) return f.GetValue(obj);
        var p = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        return p == null ? null : p.GetValue(obj, null);
    }
}
