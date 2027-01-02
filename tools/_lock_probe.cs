// 锁屏杂音修复的无硬件探针（开发用）：反射加载产品程序集，核对
//   1) 进程退出执行速度节流与定时器分辨率收紧是否真的写入系统并读回；
//   2) 采集线程登记 MMCSS 是否成功；
//   3) 网络/本机两套播放调参是否都走事件驱动、回调不等待，起播预攒口径是否一致。
// 用法：_lock_probe.exe [AudioStream.exe 的绝对路径]
using System;
using System.Reflection;
using System.Threading;

internal static class LockProbe
{
    private static int Main(string[] args)
    {
        string exe = args.Length > 0 ? args[0] : @"C:\project\AudioStream\AudioStream\bin\Debug\AudioStream.exe";
        var asm = Assembly.LoadFrom(exe);
        int failed = 0;

        // 1) 进程节流
        Type power = asm.GetType("AudioStream.AudioServer.ProcessPowerTuning", true);
        MethodInfo query = power.GetMethod("TryQuery", BindingFlags.NonPublic | BindingFlags.Static);
        object[] q0 = new object[] { 0u, 0u, 0 };
        bool queriedBefore = (bool)query.Invoke(null, q0);
        Console.WriteLine("before: queried=" + queriedBefore + " control=0x" + ((uint)q0[0]).ToString("X") + " state=0x" + ((uint)q0[1]).ToString("X") + " err=" + q0[2]);
        power.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
        bool speed = (bool)power.GetProperty("ExecutionSpeedOptedOut", BindingFlags.Public | BindingFlags.Static).GetValue(null, null);
        bool timer = (bool)power.GetProperty("TimerResolutionProtected", BindingFlags.Public | BindingFlags.Static).GetValue(null, null);
        object[] q1 = new object[] { 0u, 0u, 0 };
        bool queriedAfter = (bool)query.Invoke(null, q1);
        uint controlAfter = (uint)q1[0], stateAfter = (uint)q1[1];
        Console.WriteLine("after : queried=" + queriedAfter + " control=0x" + controlAfter.ToString("X") + " state=0x" + stateAfter.ToString("X") + " err=" + q1[2]
            + " speedOptedOut=" + speed + " timerProtected=" + timer);
        bool execution = (bool)power.GetProperty("ExecutionRequestHeld", BindingFlags.Public | BindingFlags.Static).GetValue(null, null);
        Console.WriteLine("ExecutionRequired power request held=" + execution);
        // 期望：执行速度位(0x1)与定时器位(0x4)都在控制掩码里、且都不在生效状态掩码里。
        if (!(speed && timer && queriedAfter && (controlAfter & 0x5) == 0x5 && (stateAfter & 0x5) == 0)) failed++;
        if (!execution) failed++;
        if (!speed) Console.WriteLine("  note: 执行速度节流未关闭");

        // 2) MMCSS：在独立线程里登记，不能影响主线程判断
        Type captureTuning = asm.GetType("AudioStream.WasapiCaptureTuning", true);
        MethodInfo enter = captureTuning.GetMethod("EnterRealtimeCapture", BindingFlags.Public | BindingFlags.Static);
        PropertyInfo registered = captureTuning.GetProperty("IsCurrentThreadRegistered", BindingFlags.Public | BindingFlags.Static);
        object[] threadResult = new object[] { null, null, null };
        var t = new Thread(() =>
        {
            try
            {
                threadResult[0] = Thread.CurrentThread.Priority.ToString();
                enter.Invoke(null, null);
                threadResult[1] = registered.GetValue(null, null);
                threadResult[2] = Thread.CurrentThread.Priority.ToString();
            }
            catch (Exception e) { threadResult[0] = e.ToString(); }
        });
        t.Start();
        t.Join();
        bool mmcss = threadResult[1] is bool && (bool)threadResult[1];
        Console.WriteLine("capture thread MMCSS registered=" + mmcss + " priority " + threadResult[0] + " -> " + threadResult[2]);
        if (!mmcss) failed++;

        // 3) 播放调参
        Type tuningType = asm.GetType("AudioStream.AudioServer.PlaybackTuning", true);
        MethodInfo netFactory = tuningType.GetMethod("CreateForNetwork", BindingFlags.Public | BindingFlags.Static);
        MethodInfo localFactory = tuningType.GetMethod("CreateForLocal", BindingFlags.Public | BindingFlags.Static);
        foreach (var pair in new[] { new object[] { "network(35)", netFactory, 35 }, new object[] { "network(0)", netFactory, 0 }, new object[] { "local(15)", localFactory, 15 }, new object[] { "local(0)", localFactory, 0 } })
        {
            object tuning = ((MethodInfo)pair[1]).Invoke(null, new object[] { (int)pair[2] });
            bool eventDriven = (bool)GetField(tuning, "EventDrivenOutput");
            int wait = (int)GetField(tuning, "UnderrunWaitMs");
            int target = (int)GetField(tuning, "TargetBufferMs");
            bool startNow = (bool)GetField(tuning, "StartImmediately");
            Console.WriteLine(pair[0] + ": target=" + target + "ms eventDriven=" + eventDriven + " underrunWait=" + wait + "ms startImmediately=" + startNow);
            if (!eventDriven || wait != 0 || target != (int)pair[2]) failed++;
        }

        Console.WriteLine(failed == 0 ? "LOCK_PROBE_PASS" : "LOCK_PROBE_FAIL(" + failed + ")");
        return failed == 0 ? 0 : 1;
    }

    private static object GetField(object obj, string name)
    {
        return obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance).GetValue(obj);
    }
}
