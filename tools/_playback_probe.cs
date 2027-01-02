// 真实声卡输出的合成源探针（开发用）：不依赖麦克风、不需要第二块声卡。
// 用产品里的 AudioBroadcastBuffer + PlaybackGroup + PlaybackTuning，按 10ms 实时灌入 48kHz/float32/双声道静音 PCM，
// 让真实的 WASAPI 输出设备去取数，读取产品自己的音质计数，对比：
//   旧轮询调参（EventDrivenOutput=false, UnderrunWait=15ms） / 新网络调参（事件驱动, 不等待） / 本机调参。
// 音量设 0，不发出声音。
// 用法：_playback_probe.exe <AudioStream.exe> [秒数=8]
using CSCore;
using CSCore.CoreAudioAPI;
using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

internal static class PlaybackProbe
{
    private static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception e)
        {
            Console.WriteLine("PROBE_EXCEPTION " + e.GetType().FullName + ": " + e.Message);
            Console.WriteLine(e.StackTrace);
            if (e.InnerException != null) Console.WriteLine("inner: " + e.InnerException.GetType().FullName + ": " + e.InnerException.Message);
            return 3;
        }
    }

    private static int Run(string[] args)
    {
        string exe = args.Length > 0 ? args[0] : @"C:\project\AudioStream\AudioStream\bin\Debug\AudioStream.exe";
        int seconds = args.Length > 1 ? int.Parse(args[1]) : 8;
        var asm = Assembly.LoadFrom(exe);

        MMDevice device;
        try
        {
            device = MMDeviceEnumerator.DefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (device == null) { Console.WriteLine("NO_OUTPUT_DEVICE"); return 2; }
            Console.WriteLine("output device: " + device.FriendlyName + " (" + device.DeviceID + ")");
        }
        catch (Exception e) { Console.WriteLine("NO_OUTPUT_DEVICE: " + e.Message); return 2; }

        Type bufferType = asm.GetType("AudioStream.AudioServer.Model.AudioBroadcastBuffer", true);
        Type tuningType = asm.GetType("AudioStream.AudioServer.PlaybackTuning", true);
        Type groupType = asm.GetType("AudioStream.AudioServer.PlaybackGroup", true);
        Type specType = asm.GetType("AudioStream.AudioServer.PlaybackTargetSpec", true);
        WaveFormat format = new WaveFormatExtensible(48000, 32, 2, AudioSubTypes.IeeeFloat);

        int failed = 0;
        // 探针自己用 CPU 自旋精确到 10ms，刻意不调用 timeBeginPeriod：
        // 这样进程的定时器仍是系统默认的粗粒度（类似锁屏后后台进程失去高分辨率定时器），
        // 被测的 WASAPI 播放线程只能靠自己的方式取数，轮询与事件驱动的差别才会显出来。
        foreach (string mode in new[] { "poll-old", "network", "local" })
        {
            object tuning;
            if (mode == "network") tuning = tuningType.GetMethod("CreateForNetwork", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { 35 });
            else if (mode == "local") tuning = tuningType.GetMethod("CreateForLocal", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { 15 });
            else
            {
                tuning = Activator.CreateInstance(tuningType);
                SetField(tuning, "TargetBufferMs", 35);
                SetField(tuning, "EventDrivenOutput", false);
                SetField(tuning, "UnderrunWaitMs", 15);
                SetField(tuning, "StartImmediately", false);
            }
            bool eventDriven = (bool)GetField(tuning, "EventDrivenOutput");
            int wait = (int)GetField(tuning, "UnderrunWaitMs");
            int target = (int)GetField(tuning, "TargetBufferMs");
            int capacityMs = 240;
            int capacity = Math.Max(format.BlockAlign * 8, (int)(format.BytesPerSecond / 1000.0 * capacityMs));
            object buffer = Activator.CreateInstance(bufferType, new object[] { capacity });

            object spec = Activator.CreateInstance(specType);
            specType.GetProperty("DeviceId").SetValue(spec, device.DeviceID, null);
            specType.GetProperty("DeviceName").SetValue(spec, device.FriendlyName, null);
            specType.GetProperty("FollowsDefault").SetValue(spec, false, null);
            specType.GetProperty("Device").SetValue(spec, device, null);
            var listType = typeof(System.Collections.Generic.List<>).MakeGenericType(specType);
            var targets = (IList)Activator.CreateInstance(listType);
            targets.Add(spec);

            object group = null;
            try
            {
                ConstructorInfo ctor = null;
                foreach (var c in groupType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                {
                    var ps = c.GetParameters();
                    if (ps.Length == 5 && ps[4].ParameterType == tuningType) { ctor = c; break; }
                }
                group = ctor.Invoke(new object[] { buffer, format, targets, 0f, tuning });
            }
            catch (Exception e)
            {
                Console.WriteLine(mode + ": OPEN_FAILED " + (e.InnerException ?? e).Message);
                failed++;
                continue;
            }

            MethodInfo write = bufferType.GetMethod("Write");
            MethodInfo pump = groupType.GetMethod("Pump");
            int framesPerChunk = format.SampleRate / 100;
            int bytesPerChunk = framesPerChunk * format.BlockAlign;
            byte[] silence = new byte[bytesPerChunk];
            var sw = Stopwatch.StartNew();
            // 从 t=0 起每 10ms 写一块，与对端采集和网络到达的节奏一致；起播门槛由产品自己判断。
            double endMs = seconds * 1000.0;
            double next = 0;
            int writes = 0;
            while (next < endMs)
            {
                while (true)
                {
                    double now = sw.Elapsed.TotalMilliseconds;
                    if (now >= next) break;
                    Thread.SpinWait(50);
                }
                write.Invoke(buffer, new object[] { silence, 0, bytesPerChunk });
                pump.Invoke(group, null);
                writes++;
                next += 10.0;
                // 在仍在持续供数的稳态末尾取样，避免把停喂后的排空误算成欠载或时钟跑偏。
                if (next >= endMs - 150) break;
            }
            object quality = groupType.GetProperty("Quality").GetValue(group, null);
            long underruns = (long)GetProp(quality, "Underruns");
            long silenceMs = (long)GetProp(quality, "SilenceMs");
            long repeatMs = (long)GetProp(quality, "DriftRepeatMs");
            long dropMs = (long)GetProp(quality, "DriftDropMs");
            long served = (long)GetProp(quality, "ServedBytes");
            int level = (int)GetProp(quality, "LevelMs");
            int ppm = (int)GetProp(quality, "ResamplePpm");
            long dropped = (long)GetProp(quality, "DroppedMs");
            bool active = (bool)groupType.GetProperty("IsActive").GetValue(group, null);
            // 每次 Read 拿多少帧：通过反射调内部计数 ReadCalls
            object stats = groupType.GetMethod("AggregateStats", BindingFlags.Public | BindingFlags.Instance).Invoke(group, null);
            long reads = (long)GetField(stats, "ReadCalls");
            double secondsServed = served / (double)format.BytesPerSecond;
            double readsPerSec = reads / Math.Max(0.001, secondsServed);
            Console.WriteLine(string.Format(
                "{0,-9} eventDriven={1,-5} wait={2,2}ms target={3}ms | wrote={15} serving={4:F1}s reads={5} ({6:F1}/s) level={7}ms ppm={8} | underruns={9} silenceMs={10} driftRepeatMs={11} driftDropMs={12} droppedMs={13} active={14}",
                mode, eventDriven, wait, target, secondsServed, reads, readsPerSec, level, ppm, underruns, silenceMs, repeatMs, dropMs, dropped, active, writes));
            if (mode != "poll-old" && (underruns > 0 || dropped > 0 || !active)) failed++;
            try { ((IDisposable)group).Dispose(); } catch { }
            try { ((IDisposable)buffer).Dispose(); } catch { }
            Thread.Sleep(300);
        }
        Console.WriteLine(failed == 0 ? "PLAYBACK_PROBE_OK" : "PLAYBACK_PROBE_PROBLEMS(" + failed + ")");
        return failed == 0 ? 0 : 1;
    }

    private static void SetField(object obj, string name, object value)
    {
        obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance).SetValue(obj, value);
    }

    private static object GetField(object obj, string name)
    {
        return obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance).GetValue(obj);
    }

    private static object GetProp(object obj, string name)
    {
        return obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance).GetValue(obj, null);
    }
}
