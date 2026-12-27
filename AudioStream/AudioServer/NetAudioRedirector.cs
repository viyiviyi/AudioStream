using AudioStream.AudioServer.Model;
using Common;
using CSCore;
using CSCore.CoreAudioAPI;
using CSCore.SoundOut;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
namespace AudioStream.AudioServer
{
    internal class NetAudioRedirector : IPlayerRedirector
    {
        /// <summary>单个端口的连接超时。同一个网段里通就是几毫秒，不通就是不通，没必要按系统默认的二十来秒干等。</summary>
        private const int ConnectTimeoutMs = 400;

        /// <summary>对端监听的端口区间，与 TcpServer 的顺延规则一致。</summary>
        private const int PortStart = 12670;
        private const int PortEnd = 12690;

        private string _address;
        private PlaybackGroup group;
        private Socket clientSocket;
        /// <summary>这一路连接的读取流。握手、格式协商、音频都从它按帧读。</summary>
        private NetworkStream readStream;
        /// <summary>按帧读的读取器，与 readStream 同一个生命周期。</summary>
        private FrameReader frameReader;
        private AudioBroadcastBuffer audioBuffer;
        private WaveFormat waveFormat;
        private int maxDelaySize = 0;
        /// <summary>当前接收流的 AAC 解码器（只有对端发 AAC 帧时才有）。</summary>
        private AacDecoder aacDecoder;

        /// <summary>
        /// 环形缓冲容量（毫秒）。它是能容纳多少抖动的上限，不是目标水位——
        /// 目标水位是 <see cref="TargetBufferMs"/>，两者不是一回事。
        /// </summary>
        private const int BufferCapacityMs = 120;

        /// <summary>
        /// 抖动缓冲的目标水位（毫秒）。端到端延迟主要由它决定：
        /// 采集 10 + 水位 20 + 声卡 10，约 40ms 量级，内网足够稳，听感上也不明显。
        /// 比原来那 20ms 容量 / 1ms 声卡的组合更保守，但原来那套的代价是周期性欠载爆音。
        /// 实测（本机流转 60 秒）稳定在零欠载、零溢出。
        /// </summary>
        private const int TargetBufferMs = 35;
        private Timer timer;
        private float _Volume = 1;
        private bool isRun = false;
        private string _remoteMachineId;
        private string _remotePcName;
        /// <summary>这一路是不是真的建起来了。对端连不上、握手被拒、播放器起不来时都保持 false。</summary>
        private volatile bool isActive;

        /// <summary>对端身份，握手时拿到；界面靠它显示这条流来自哪台机器。</summary>
        public string RemoteMachineId { get { return _remoteMachineId; } }

        /// <summary>这一路确实是跨机拉的，来源就是握手拿到的对端机器号。</summary>
        public string SourceMachineId { get { return _remoteMachineId; } }

        /// <summary>对端计算机名，只用于显示。</summary>
        public string RemotePcName { get { return _remotePcName; } }

        /// <summary>
        /// 这一路是不是成功建起来了（连上、握手过了、播放设备也开出来了）。
        /// </summary>
        public bool IsActive { get { return isActive; } }

        /// <summary>
        /// 此刻是不是真的有声音在往外放。
        /// 被拉取侧靠它判断「本机到底有没有在播别人的声音」——刚连上还没收到数据时不算，
        /// 对方离线时更不算，否则用户会莫名其妙点不了单。
        /// </summary>
        public bool AudioFlowing { get { return isActive && group != null && group.IsActive; } }

        /// <summary>此刻真的在出声的设备名。一路喂多块声卡时可能有好几个。</summary>
        public List<string> ActiveDeviceNames
        {
            get { return group == null ? new List<string>() : group.ActiveDeviceNames; }
        }

        /// <summary>这一路的音质指标：缓冲水位、欠载次数、时钟校正量。</summary>
        public PlaybackQuality Quality
        {
            get { return group == null ? null : group.Quality; }
        }

        public float Volume
        {
            get { return _Volume; }
            set
            {
                _Volume = value;
                if (group != null) group.Volume = value;
            }
        }
        public NetAudioRedirector(IList<PlaybackTargetSpec> targets, string address, string sourceDeviceID = null, float Volume = 1, string sourceDeviceName = null)
        {
            _Volume = Volume;
            _address = address;
            isRun = true;
            // 来源和目标不能是同一块设备：那等于把刚放出去的声音再采回来，会一直自激啸叫。
            // 服务端那条采播冲突判据管不到「自连的第一路」——建连时它还没开始往这块设备播放。
            if (targets != null && !string.IsNullOrEmpty(sourceDeviceID))
            {
                foreach (var target in targets)
                {
                    if (target == null) continue;
                    var targetId = target.Device != null ? target.Device.DeviceID : target.DeviceId;
                    if (!string.IsNullOrEmpty(targetId) &&
                        string.Equals(targetId, sourceDeviceID, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "来源和目标不能是同一块设备：那样会把放出去的声音再采回来，形成啸叫。请换一块设备。");
                    }
                }
            }
            try
            {
                // 连接到远程设备
                Connect();
                // 从这里开始所有收发都按帧走
                readStream = new NetworkStream(clientSocket);
                frameReader = new FrameReader(readStream);
                // 报上本机身份并核对对端：这一步会把「自己拉自己」挡在门外
                Handshake();
                // AAC 协商：把本机目标播放设备在 WASAPI 共享模式下能接受的最高采样率报给对端。
                // 对端据此选不超过来源/播放端/编码器上限的最高 AAC 采样率；旧版对端不认识这条命令会忽略它、
                // 继续发原始 PCM，本端读循环按帧类型区分，两种都能收。探测不到就不声明，照旧走原始 PCM。
                var playbackMaxRate = ProbePlaybackMaxSampleRate(targets);
                if (playbackMaxRate > 0)
                {
                    SendText("/Codec/AAC/1/" + playbackMaxRate);
                }
                // 获取远程设备的音频编码
                waveFormat = GetWaveFormatExtensible(sourceDeviceID, sourceDeviceName);

                clientSocket.NoDelay = true; // 禁用Nagle算法，降低小包/控制包延迟
                clientSocket.ReceiveBufferSize = 1024 * 1024;
                clientSocket.SendBufferSize = 128 * 1024; // 发送缓冲足够，避免TCP背压
                SendText("/Start"); // 告诉对端可以开始送音频了
                timer = new Timer((t) =>
                {
                    var socket = clientSocket;
                    if (socket == null) return;
                    try
                    {
                        SendText("/Ping");
                    }
                    catch (Exception)
                    {
                        // 心跳发不出去说明连接已经没了。读循环马上也会发现并退出，
                        // 这里再刷一条错误日志只会把日志淹掉，什么都不用做。
                    }
                }, null, 1000, 10 * 1000);

                // 播放格式要等第一帧音频到了才能定：对端可能按协商结果发 AAC（采样率/码率由帧头带来），
                // 也可能是旧式/回退的原样 PCM（格式就是刚拿到的来源格式）。两种都从同一个读循环进入播放。
                Exception initError = null;
                var initOk = false;
                var initDone = new ManualResetEventSlim(false);
                var readerForInit = frameReader;
                var sourceFormat = waveFormat;
                Task.Run(() =>
                {
                    // 把这两个抓成局部变量：Cleanup 会把字段置空，循环里再去读字段就会撞上空引用
                    var reader = readerForInit;
                    AudioBroadcastBuffer buffer = null;
                    PlaybackGroup playback = null;
                    AacDecoder decoder = null;
                    try
                    {
                        while (isRun)
                        {
                            FrameKind kind;
                            int count;
                            if (!reader.ReadNext(out kind, out count)) break;

                            if (kind == FrameKind.Text)
                            {
                                // /Pong 之类的应答，收到就说明连接还活着，内容不必处理。
                                // 以前这里靠「这一包不超过 32 字节」来认它，猜错的代价是吃掉音频字节。
                                continue;
                            }
                            if (count <= 0) continue;
                            if (kind == FrameKind.AudioAac)
                            {
                                AacStreamConfig config;
                                int payloadOffset, payloadCount;
                                if (!AacFraming.TryParse(reader.Buffer, 0, count, out config, out payloadOffset, out payloadCount))
                                {
                                    continue;
                                }
                                if (playback == null)
                                {
                                    try
                                    {
                                        decoder = new AacDecoder(config.SampleRate, config.Channels, config.Bitrate, config.ProfileLevel, config.PrimingSamples);
                                        aacDecoder = decoder;
                                        var pcmFormat = new WaveFormatExtensible(config.SampleRate, 32, config.Channels, AudioSubTypes.IeeeFloat);
                                        maxDelaySize = ComputeBufferSize(pcmFormat);
                                        buffer = new AudioBroadcastBuffer(maxDelaySize);
                                        audioBuffer = buffer;
                                        playback = new PlaybackGroup(buffer, pcmFormat, targets, _Volume,
                                            PlaybackTuning.CreateForNetwork(TargetBufferMs));
                                        group = playback;
                                        initOk = true;
                                        isActive = true;
                                        initDone.Set();
                                    }
                                    catch (Exception e)
                                    {
                                        // 网络这一层是通的（连上了、握手过了、格式也拿到了），只是这块声卡开不出来。
                                        // 单独立个类型，好让主备策略换下一块设备再试，而不是把整条拉取判死。
                                        throw new PlaybackDeviceException(e.Message, e);
                                    }
                                    Console.WriteLine("AAC: " + config.SampleRate + " Hz / " + config.Bitrate / 1000 + " kbps");
                                }
                                var pcm = decoder.Decode(reader.Buffer, payloadOffset, payloadCount);
                                if (pcm != null && pcm.Length > 0)
                                {
                                    buffer.Write(pcm, 0, pcm.Length);
                                    playback.Pump();
                                }
                                continue;
                            }
                            if (kind == FrameKind.Audio)
                            {
                                // 已经按 AAC 配置了播放格式之后又收到原始 PCM，说明对端实现异常（正常发送端
                                // 一旦启用 AAC 就不会混发原始帧）；不能把来源格式的 PCM 写进 AAC 采样率的缓冲。
                                if (decoder != null) continue;
                                if (playback == null)
                                {
                                    // 旧版对端或回退：原始 PCM 直接按来源格式进缓冲
                                    maxDelaySize = ComputeBufferSize(sourceFormat);
                                    buffer = new AudioBroadcastBuffer(maxDelaySize);
                                    audioBuffer = buffer;
                                    try
                                    {
                                        playback = new PlaybackGroup(buffer, sourceFormat, targets, _Volume,
                                            PlaybackTuning.CreateForNetwork(TargetBufferMs));
                                    }
                                    catch (Exception e)
                                    {
                                        throw new PlaybackDeviceException(e.Message, e);
                                    }
                                    group = playback;
                                    initOk = true;
                                    isActive = true;
                                    initDone.Set();
                                }
                                buffer.Write(reader.Buffer, 0, count);
                                playback.Pump();
                                continue;
                            }
                            else
                            {
                                continue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // 还没建起播放就出的错留给构造函数抛给上层；建起之后断流只让这一路不再是「正在播」。
                        if (!initDone.IsSet) initError = ex;
                        else Logger.Error("网络音频读循环出错：" + ex.Message, ex);
                    }
                    finally
                    {
                        initDone.Set();
                    }
                    isActive = false;
                });
                // 等第一帧把播放建起来（或报错），把建声卡失败照旧同步抛给上层的主备切换/重试逻辑。
                initDone.Wait(3000);
                if (initError != null)
                {
                    if (initError is PlaybackDeviceException) throw initError;
                    throw new InvalidOperationException(initError.Message, initError);
                }
                isActive = initOk;
                Console.WriteLine("WaveFormat: " + waveFormat.ToString());
            }
            catch (Exception ex)
            {
                // 中途失败也要把已经建起来的资源收干净：这一路会被反复重连，
                // 每次漏一个 socket 或声卡句柄，跑一晚上就能攒出几千个。
                isRun = false;
                Cleanup();
                Logger.Error($"连接出错 {ex.Message}\n{ex.StackTrace}", ex);
                throw;
            }
        }

        public void SetDevice(MMDevice outputDevice)
        {
            if (group == null) return;
            group.SetDevice(outputDevice);
        }

        /// <summary>
        /// 连上对端的音频端口。端口区间逐个试，每个端口的等待有上限。
        /// 试完都连不上就抛错——上层会按「网络类失败」安排重连，界面也能说出到底连的是谁。
        /// </summary>
        private void Connect()
        {
            for (int port = PortStart; port < PortEnd; port++)
            {
                bool timedOut;
                var socket = TryConnect(_address, port, ConnectTimeoutMs, out timedOut);
                if (socket != null)
                {
                    clientSocket = socket;
                    return;
                }
                // 连一个「端口没开」的 RST 都没等到，说明对端主机整体不可达（关机、断网、被防火墙丢弃）。
                // 这种情况下把剩下十几个端口挨个等一遍，只是把一次重连拖成八秒，毫无意义。
                if (timedOut) break;
            }
            throw new InvalidOperationException(
                "连不上 " + _address + " 的 " + PortStart + "-" + (PortEnd - 1) + " 端口，对方可能没开机或没运行本程序。");
        }

        /// <summary>
        /// 一次带超时的连接尝试。超时或出错都返回 null，让调用方接着试下一个端口。
        /// 每次都用新 socket：失败过的 socket 状态不可靠，复用只会带来更难查的怪问题。
        /// <paramref name="timedOut"/> 用来区分「对端明确拒绝」和「对端连回音都没有」，
        /// 前者的下一句是换端口接着试，后者则应该立刻放弃这一轮。
        /// </summary>
        private static Socket TryConnect(string address, int port, int timeoutMs, out bool timedOut)
        {
            timedOut = false;
            Socket socket = null;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                var task = socket.ConnectAsync(address, port);
                if (!task.Wait(timeoutMs))
                {
                    // 超时后那个 task 迟早还会带着异常结束，先派人把异常收掉，免得变成未观察异常
                    task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    socket.Dispose();
                    timedOut = true;
                    return null;
                }
                return socket;
            }
            catch (Exception)
            {
                if (socket != null)
                {
                    try { socket.Dispose(); } catch (Exception) { }
                }
                return null;
            }
        }

        /// <summary>
        /// 握手：把自己的身份报给对端，并收下对端的身份。
        /// 对端若回绝（比如发现这是它自己），这里直接抛错，让上层把这条拉取记为失败，
        /// 而不是带着一条注定成环的连接继续往下走。
        /// </summary>
        private void Handshake()
        {
            clientSocket.ReceiveTimeout = 5000;
            clientSocket.SendTimeout = 5000;
            SendText("/Hello/" + MachineIdentity.Id + "/" + Uri.EscapeDataString(MachineIdentity.Name ?? ""));
            var reply = ReadTextFrame();
            if (reply.StartsWith("/Reject/"))
            {
                throw new InvalidOperationException(RejectText(reply));
            }
            if (reply.StartsWith("/Hello/"))
            {
                var parts = reply.Split(new[] { '/' }, 4);
                _remoteMachineId = parts.Length > 2 ? parts[2] : null;
                _remotePcName = parts.Length > 3 ? parts[3] : null;
                if (!string.IsNullOrEmpty(_remotePcName))
                {
                    try { _remotePcName = Uri.UnescapeDataString(_remotePcName); }
                    catch (Exception) { /* 名字只用于显示，解不出来就原样留着 */ }
                }
            }
            else if (!string.IsNullOrEmpty(reply))
            {
                Logger.Info("对端的握手应答无法识别，按继续处理：" + reply);
            }
        }

        /// <summary>
        /// 把对端的拒绝原因翻译成用户能照着处理的话。
        /// 拒绝是「此刻不行」而不是「永远不行」，所以要说清是什么占住了、怎么办。
        /// </summary>
        private static string RejectText(string reply)
        {
            if (reply.StartsWith("/Reject/self"))
            {
                return "对端把这条连接当成自连拒掉了。对端是旧版本才会这样，换成允许自连的版本即可。";
            }
            if (reply.StartsWith("/Reject/loop"))
            {
                return "对端拒绝：那个设备上此刻正播着从别处拉来的网络音频，再采一遍会绕成回路。等它播完或换个设备再试。";
            }
            if (reply.StartsWith("/Reject/nodevice"))
            {
                // 对端会把它那边的真实原因捎回来（第 4 段，转义过），带上它比一句笼统的拒绝有用得多。
                var reason = RejectReason(reply);
                if (!string.IsNullOrEmpty(reason))
                {
                    return "对端拒绝：" + reason + "。请让对方确认那个默认设备在，或者改选一个具体设备。";
                }
                return "对端拒绝：对端此刻没有可用的默认设备。请让对方确认那个默认设备在，或者改选一个具体设备。";
            }
            if (reply.StartsWith("/Reject/unavailable"))
            {
                // 设备找到了、也放行了，但这块设备此刻打不开。原因同样由对端捎回来。
                var reason = RejectReason(reply);
                if (!string.IsNullOrEmpty(reason))
                {
                    return "对端拒绝：" + reason + "。请让对方换一块设备，或者关掉占用它的程序。";
                }
                return "对端拒绝：那块设备此刻打不开，可能被别的程序独占，或者驱动不支持共享模式采集。";
            }
            if (reply.StartsWith("/Reject/denied"))
            {
                return "对端拒绝：本机没有被允许拉取那个设备。请让对方在它的配置页「拉取授权」里放行，或者换个设备。";
            }
            if (reply.StartsWith("/Reject/timeout"))
            {
                return "对端把这次拉取挂起来等人确认，但一直没人确认，等超时了。请让对方在它机器上点一下批准，然后再试。";
            }
            return "对端拒绝了这条拉取（" + reply + "）。";
        }

        /// <summary>从 /Reject/xxx/原因 这种应答里取回对端写的具体原因，没带就返回空串。</summary>
        private static string RejectReason(string reply)
        {
            var segments = reply.Split(new[] { '/' }, 4);
            if (segments.Length < 4) return string.Empty;
            try { return Uri.UnescapeDataString(segments[3]); }
            catch (Exception) { return segments[3]; }
        }

        /// <summary>发一条文本命令。连接已经建好，直接同步写一帧即可——这条连接上只有心跳和握手会写，没有并发。</summary>
        private void SendText(string text)
        {
            var frame = AudioFraming.EncodeText(text);
            clientSocket.Send(frame, 0, frame.Length, SocketFlags.None);
        }

        /// <summary>
        /// 读一条文本帧。读不到文本（对方断了、或者回的是别的类型）就返回空串，
        /// 由调用方按自己的语义处理。
        /// </summary>
        private string ReadTextFrame()
        {
            FrameKind kind;
            int count;
            if (!frameReader.ReadNext(out kind, out count)) return string.Empty;
            if (kind != FrameKind.Text) return string.Empty;
            return frameReader.ReadText(count);
        }

        /// <summary>环形缓冲容量（字节），按毫秒折算。写成 double 再取整，避免整除截断偏小。</summary>
        private static int ComputeBufferSize(WaveFormat format)
        {
            return Math.Max(format.BlockAlign * 8,
                (int)(format.BytesPerSecond / 1000.0 * BufferCapacityMs));
        }

        /// <summary>
        /// 探测这一路所有目标播放设备在 WASAPI 共享模式下能接受的最高采样率。
        /// 对每块设备按 AAC 支持档位从高到低用 float32 双声道问 IsFormatSupported，取各自最高可接受值；
        /// 多块设备要喂同一路流，取其中最小值。任何一块探测不到或都不接受就返回 0（不声明 AAC，回退原样 PCM）。
        /// </summary>
        private static int ProbePlaybackMaxSampleRate(IList<PlaybackTargetSpec> targets)
        {
            if (targets == null || targets.Count == 0) return 0;
            var lowestMax = int.MaxValue;
            var counted = 0;
            foreach (var target in targets)
            {
                if (target == null || target.Device == null) continue;
                var deviceMax = 0;
                try
                {
                    using (var client = AudioClient.FromMMDevice(target.Device))
                    {
                        foreach (var rate in AacCodec.SupportedSampleRates)
                        {
                            try
                            {
                                var candidate = new WaveFormatExtensible(rate, 32, 2, AudioSubTypes.IeeeFloat);
                                if (client.IsFormatSupported(AudioClientShareMode.Shared, candidate))
                                {
                                    deviceMax = rate;
                                    break;
                                }
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    deviceMax = 0;
                }
                if (deviceMax <= 0) return 0;
                if (deviceMax < lowestMax) lowestMax = deviceMax;
                counted++;
            }
            return counted > 0 ? lowestMax : 0;
        }

        private WaveFormat GetWaveFormatExtensible(string sourceDeviceID = null, string sourceDeviceName = null)
        {
            SendText("/WaveFormat/" + (sourceDeviceID ?? "0") + "/" + (sourceDeviceName ?? "0"));
            FrameKind kind;
            int count;
            if (!frameReader.ReadNext(out kind, out count))
            {
                throw new InvalidOperationException("对端还没给出音频格式就把连接断开了。");
            }
            // 点单可能被回绝：这时对端回的是文本而不是格式。不认出来就会把一串字符
            // 当成采样率去解析，最后拿着一个垃圾格式硬播，问题现场完全看不出原因。
            if (kind == FrameKind.Text)
            {
                var text = frameReader.ReadText(count).Trim();
                if (text.StartsWith("/Reject/")) throw new InvalidOperationException(RejectText(text));
                throw new InvalidOperationException("对端没有给出音频格式，回的是：" + text);
            }
            if (kind != FrameKind.WaveFormat || count <= 0)
            {
                throw new InvalidOperationException("对端回的帧类型不对：期望音频格式，收到 " + kind);
            }
            var waveFormatBytes = frameReader.Buffer;
            if (count > 36)
            {
                using (MemoryStream stream = new MemoryStream(waveFormatBytes, 0, count))
                using (BinaryReader reader = new BinaryReader(stream))
                {
                    // 对端写入顺序是 采样率、位深、声道数、编码，这里按同样的顺序读回来
                    WaveFormatExtensible waveFormat = new WaveFormatExtensible(
                        reader.ReadInt32(),          // 采样率
                        reader.ReadInt32(),          // 位深
                        reader.ReadInt32(),          // 声道数
                        Guid.Parse(Encoding.ASCII.GetString(reader.ReadBytes(36)))
                    );
                    return waveFormat;
                }
            }
            else if (count > 12)
            {
                using (MemoryStream stream = new MemoryStream(waveFormatBytes, 0, count))
                using (BinaryReader reader = new BinaryReader(stream))
                {
                    WaveFormat waveFormat = new WaveFormat(
                        reader.ReadInt32(),          // 采样率
                        reader.ReadInt32(),          // 位深
                        reader.ReadInt32(),          // 声道数
                        (AudioEncoding)reader.ReadInt32()
                    );
                    return waveFormat;
                }
            }
            return new WaveFormatExtensible(48000, 32, 2, Guid.Parse("00000003-0000-0010-8000-00aa00389b71"));
        }

        public void Dispose()
        {
            isRun = false;
            // 主动收工时告诉对端一声，让它那边早点把采集放掉；失败清理时则不必，连接本来就是坏的。
            try
            {
                var socket = clientSocket;
                if (socket != null) SendText("/Pause");
            }
            catch (Exception)
            {
            }
            Cleanup();
        }

        /// <summary>
        /// 释放这一路占着的运行时资源，可重复调用。
        /// 成功建起来的、建到一半失败的，都从这里走同一条收尾路径，免得两处逻辑慢慢长歪。
        /// </summary>
        private void Cleanup()
        {
            isActive = false;

            var t = timer;
            timer = null;
            if (t != null)
            {
                try { t.Dispose(); } catch (Exception) { }
            }

            var socket = clientSocket;
            clientSocket = null;
            if (socket != null)
            {
                try { socket.Dispose(); } catch (Exception) { }
            }

            // 读取流与读取器一起放掉：读线程此刻可能正卡在 ReadNext 上，
            // 关掉流会让它立刻以异常收场，不会一直吊着。
            var stream = readStream;
            readStream = null;
            frameReader = null;
            if (stream != null)
            {
                try { stream.Dispose(); } catch (Exception) { }
            }

            var playback = group;
            group = null;
            if (playback != null)
            {
                try { playback.Dispose(); } catch (Exception) { }
            }

            var decoder = aacDecoder;
            aacDecoder = null;
            if (decoder != null)
            {
                try { decoder.Dispose(); } catch (Exception) { }
            }

            var buffer = audioBuffer;
            audioBuffer = null;
            if (buffer != null)
            {
                try { buffer.Dispose(); } catch (Exception) { }
            }
        }
    }
}
