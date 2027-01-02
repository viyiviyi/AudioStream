using Common;
using System;
using System.Runtime.InteropServices;

namespace AudioStream.AudioServer
{
    /// <summary>
    /// 让音频进程不因锁屏而被 Windows 降档。
    ///
    /// 锁屏后本程序不再是前台进程。Windows 11 会对后台进程启用 EcoQoS（执行速度节流，降低频率/放到小核），
    /// 还会在进程退出前台时改变它的定时器分辨率；这两件事不会停掉播放，却会让声卡供数线程和采集线程
    /// 偶尔迟到，听感就是锁屏后才出现的断续、噼啪。这里通过 SetProcessInformation(ProcessPowerThrottling)
    /// 明确退出这两项进程级节流；它不阻止屏幕熄灭、不阻止系统睡眠，只表示「这个进程还在放音频，别降它的速」。
    /// 另外登记一条 ExecutionRequired 电源请求：锁屏后若机器进入 S0 低功耗待机，Windows 会挂起普通桌面进程，
    /// 这条请求让本进程继续运行（不阻止屏幕熄灭，也不改变用户设置的睡眠计划）。
    /// </summary>
    internal static class ProcessPowerTuning
    {
        private const int ProcessPowerThrottling = 4;
        private const uint CurrentVersion = 1;
        private const uint ExecutionSpeed = 0x1;
        // Windows 11 起支持：进程不在前台时也不受定时器分辨率收紧的影响。
        private const uint IgnoreTimerResolution = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        internal struct State
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref State info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessInformation(IntPtr process, int infoClass, ref State info, int size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        private const int PowerRequestExecutionRequired = 3;

        // 原生 REASON_CONTEXT：Version、Flags，后面是 Detailed 与 SimpleReasonString 的联合体。
        // SimpleReasonString 位于联合体开头（偏移 8）；补足到 32 字节与 x64 原生大小一致，x86 多出的尾部无影响。
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct ReasonContext
        {
            [FieldOffset(0)]
            public uint Version;
            [FieldOffset(4)]
            public uint Flags;
            [FieldOffset(8)]
            public IntPtr SimpleReasonString;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PowerSetRequest(IntPtr handle, int requestType);

        private static IntPtr executionRequest = IntPtr.Zero;

        /// <summary>执行速度节流（EcoQoS）是否已对本进程关闭。</summary>
        public static bool ExecutionSpeedOptedOut { get; private set; }

        /// <summary>是否已成功退出「非前台进程定时器分辨率变化」。</summary>
        public static bool TimerResolutionProtected { get; private set; }

        /// <summary>是否持有 ExecutionRequired 电源请求（进程退出时系统自动回收）。</summary>
        public static bool ExecutionRequestHeld { get { return executionRequest != IntPtr.Zero && executionRequest != new IntPtr(-1); } }

        /// <summary>启动时调用一次。失败只记日志，不影响放音；旧系统没有定时器豁免位时退回只关执行速度节流。</summary>
        public static void Apply()
        {
            int bothError;
            if (TrySet(ExecutionSpeed | IgnoreTimerResolution, out bothError))
            {
                ExecutionSpeedOptedOut = true;
                TimerResolutionProtected = true;
            }
            else
            {
                int speedError;
                if (TrySet(ExecutionSpeed, out speedError))
                {
                    ExecutionSpeedOptedOut = true;
                    Logger.Info("进程执行速度节流已关闭；当前系统不支持定时器分辨率豁免（错误 " + bothError + "）");
                }
                else
                {
                    Logger.Info("关闭进程节流未成功（执行速度 " + speedError + "，定时器 " + bothError + "），继续以普通进程运行");
                }
            }
            if (ExecutionSpeedOptedOut || TimerResolutionProtected)
            {
                Logger.Info("音频进程防节流已生效：执行速度节流=" + (ExecutionSpeedOptedOut ? "关闭" : "未变")
                + "，非前台定时器分辨率=" + (TimerResolutionProtected ? "豁免" : "未豁免"));
            }
            AcquireExecutionRequest();
        }

        /// <summary>向系统声明本进程正在执行用户可感知的任务（放音），不要在锁屏/息屏的现代待机里把它挂起。</summary>
        private static void AcquireExecutionRequest()
        {
            try
            {
                IntPtr reason = Marshal.StringToHGlobalUni("AudioStream 正在播放音频");
                IntPtr handle;
                int createError;
                try
                {
                    var context = new ReasonContext
                    {
                        Version = 0,  // POWER_REQUEST_CONTEXT_VERSION
                        Flags = 0x1,  // POWER_REQUEST_CONTEXT_SIMPLE_STRING
                        SimpleReasonString = reason
                    };
                    handle = PowerCreateRequest(ref context);
                    createError = Marshal.GetLastWin32Error();
                }
                finally
                {
                    // PowerCreateRequest 只在调用期间读取原因字符串，返回后即可释放。
                    Marshal.FreeHGlobal(reason);
                }
                if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                {
                    Logger.Info("创建电源请求句柄失败，错误 " + createError + "；不持有 ExecutionRequired 请求");
                    return;
                }
                if (!PowerSetRequest(handle, PowerRequestExecutionRequired))
                {
                    Logger.Info("登记 ExecutionRequired 电源请求失败，错误 " + Marshal.GetLastWin32Error());
                    return;
                }
                executionRequest = handle;
                Logger.Info("已持有 ExecutionRequired 电源请求：锁屏后保持本进程运行");
            }
            catch (Exception e)
            {
                Logger.Info("登记电源请求异常，忽略：" + e.Message);
            }
        }

        private static bool TrySet(uint controlMask, out int error)
        {
            var state = new State { Version = CurrentVersion, ControlMask = controlMask, StateMask = 0 };
            try
            {
                if (SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf(typeof(State))))
                {
                    error = 0;
                    return true;
                }
                error = Marshal.GetLastWin32Error();
            }
            catch (Exception e)
            {
                // 很老的 Windows 或非桌面环境可能没有这个入口，降级为不设置，不能因此让程序起不来。
                error = e.HResult;
            }
            return false;
        }

        /// <summary>读回系统当前对本进程的节流状态，供诊断探针核对设置是否真的生效。</summary>
        internal static bool TryQuery(out uint controlMask, out uint stateMask, out int error)
        {
            // 这个结构既是入参也是出参：Version 必须先填当前版本，否则系统按无效参数拒绝（错误 87）。
            var state = new State { Version = CurrentVersion };
            try
            {
                if (GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf(typeof(State))))
                {
                    controlMask = state.ControlMask;
                    stateMask = state.StateMask;
                    error = 0;
                    return true;
                }
                error = Marshal.GetLastWin32Error();
            }
            catch (Exception e)
            {
                error = e.HResult;
            }
            controlMask = 0;
            stateMask = 0;
            return false;
        }
    }
}
