using Common;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Text;

namespace AudioStream.AudioServer
{
    /// <summary>落盘的播放缓冲设置。只放可以热改的播放调参，不混进 players.json。</summary>
    internal sealed class PlaybackSettingsData
    {
        public int LocalBufferMs { get; set; }
        public int NetworkBufferMs { get; set; }
    }

    /// <summary>
    /// 播放缓冲时间设置。
    ///
    /// 本机流转没有网络抖动，TargetBufferMs 只是采集回调交给播放线程的最小交接水位，靠重采样时钟对齐把它稳住；
    /// 网络拉取另有抖动缓冲目标水位。两者都允许用户按自己的设备与网络调，默认值偏保守的稳定性。
    /// 改完由 <see cref="PlayerControl.RestartRunning"/> 让正在播放的接收任务重新创建播放链路来生效。
    /// </summary>
    internal static class PlaybackSettings
    {
        public const int MinBufferMs = 0;
        public const int MaxBufferMs = 500;
        public const int DefaultLocalBufferMs = 15;
        public const int DefaultNetworkBufferMs = 35;

        private static readonly object sync = new object();
        private static readonly string ConfigDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "yiyiooo", "AudioStream");
        private static readonly string ConfigFilePath = Path.Combine(ConfigDir, "settings.json");

        private static int localBufferMs = DefaultLocalBufferMs;
        private static int networkBufferMs = DefaultNetworkBufferMs;

        static PlaybackSettings()
        {
            Load();
        }

        public static string FilePath { get { return ConfigFilePath; } }
        public static int LocalBufferMs { get { lock (sync) { return localBufferMs; } } }
        public static int NetworkBufferMs { get { lock (sync) { return networkBufferMs; } } }

        public static bool Validate(int local, int network, out string error)
        {
            if (local < MinBufferMs || local > MaxBufferMs)
            {
                error = "本机流转缓冲时间必须在 " + MinBufferMs + " 到 " + MaxBufferMs + " 毫秒之间";
                return false;
            }
            if (network < MinBufferMs || network > MaxBufferMs)
            {
                error = "网络接收缓冲时间必须在 " + MinBufferMs + " 到 " + MaxBufferMs + " 毫秒之间";
                return false;
            }
            error = null;
            return true;
        }

        /// <summary>校验某条接收任务独立设置的网络缓冲；null 表示跟随全局默认，永远合法。</summary>
        public static bool ValidateTaskBuffer(int? networkBufferMs, out string error)
        {
            if (networkBufferMs.HasValue && (networkBufferMs.Value < MinBufferMs || networkBufferMs.Value > MaxBufferMs))
            {
                error = "网络接收缓冲时间必须在 " + MinBufferMs + " 到 " + MaxBufferMs + " 毫秒之间";
                return false;
            }
            error = null;
            return true;
        }

        /// <summary>某条任务最终生效的网络缓冲：自己的设置优先，留空用全局默认。</summary>
        public static int ResolveNetworkBuffer(int? taskNetworkBufferMs)
        {
            return taskNetworkBufferMs ?? NetworkBufferMs;
        }

        public static bool TryUpdate(int local, int network, out string error)
        {
            if (!Validate(local, network, out error)) return false;
            lock (sync)
            {
                localBufferMs = local;
                networkBufferMs = network;
                SaveLocked();
            }
            Logger.Info("播放缓冲设置已更新：本机流转 " + local + "ms，网络接收 " + network + "ms");
            return true;
        }

        private static void Load()
        {
            try
            {
                if (!File.Exists(ConfigFilePath)) return;
                var data = JsonConvert.DeserializeObject<PlaybackSettingsData>(File.ReadAllText(ConfigFilePath, Encoding.UTF8));
                if (data == null) return;
                string error;
                if (Validate(data.LocalBufferMs, data.NetworkBufferMs, out error))
                {
                    localBufferMs = data.LocalBufferMs;
                    networkBufferMs = data.NetworkBufferMs;
                }
                else
                {
                    Logger.Info("settings.json 中的缓冲设置无效，改用默认值：" + error);
                }
            }
            catch (Exception e)
            {
                Logger.Error("读取播放缓冲设置失败，改用默认值", e);
            }
        }

        private static void SaveLocked()
        {
            try
            {
                if (!Directory.Exists(ConfigDir)) Directory.CreateDirectory(ConfigDir);
                var data = new PlaybackSettingsData { LocalBufferMs = localBufferMs, NetworkBufferMs = networkBufferMs };
                File.WriteAllText(ConfigFilePath, JsonConvert.SerializeObject(data, Formatting.Indented),
                    new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Logger.Error("保存播放缓冲设置失败", e);
            }
        }
    }
}
