using CSCore;
using NAudio.MediaFoundation;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AudioStream.AudioServer
{
    /// <summary>
    /// 网络音频链路用的 AAC 有损编码（2.3.0 起替换掉 2.2.0 的无损压缩）。
    ///
    /// 实际编解码由 Windows 自带的 Media Foundation MFT 完成：
    ///   Microsoft AAC Audio Encoder MFT / Microsoft AAC Audio Decoder MFT。
    /// 本文件只做 PCM 格式转换、下采样、按 1024 采样帧喂给编码器，以及帧头与协商所需的参数选择。
    /// Media Foundation 的 COM 互操作类型来自随包分发的 NAudio 2.2.1（MIT，只有互操作定义，没有自己的编码器）。
    ///
    /// 编码参数：
    ///   - 采样率动态取编码器支持集合里 ≤ min(来源采样率, 播放端最高可接受采样率, 96000) 的最高档；
    ///   - 输出恒为双声道 AAC-LC raw access unit（payload type 0，不带 ADTS 头），码率取该档位
    ///     编码器提供的最高 avgBps（常见档位为 320 kbps，低采样率档为 16/32 kbps）；
    ///   - 编码输入为 PCM16 双声道；解码输出为 IEEE float32 双声道。
    /// </summary>
    internal static class AacCodec
    {
        /// <summary>编码器支持的最高采样率（也是动态选择的上限）。</summary>
        public const int MaxSampleRate = 96000;

        /// <summary>Media Foundation AAC 编码器立体声实际提供的采样率档位（从高到低，实测枚举所得）。</summary>
        public static readonly int[] SupportedSampleRates = { 96000, 48000, 44100, 32000, 24000, 22050, 16000, 11025 };

        /// <summary>AAC 一帧固定 1024 个采样。</summary>
        public const int SamplesPerFrame = 1024;

        /// <summary>
        /// 解码端要在开头额外丢弃的 priming 采样帧数，恒为 0。
        /// 实测 Media Foundation AAC 编码器有约 448 采样的启动/前瞻段（解码出来是低电平的淡入，
        /// 之后从同一索引起与输入对齐；用非周期噪声做互相关，44100/48000/96000 最佳对齐都是本索引），
        /// 再剪 448 反而会把真正的音频切掉一段造成错位；这段启动延迟由编码器/解码器自己吸收，
        /// 表现为首包要等喂满 3 个 1024 采样输入帧才出来。字段保留在帧头里以备将来编码器变化。
        /// </summary>
        public const int PrimingSamples = 0;

        /// <summary>
        /// 动态采样率选择：不超过来源端（高了无意义）、不超过播放端最高可接受值（高了放不出来）、
        /// 不超过编码器上限，在这个范围内取编码器支持的最高档。没有可用档位返回 0。
        /// </summary>
        public static int ChooseSampleRate(int sourceSampleRate, int playbackMaxSampleRate)
        {
            if (sourceSampleRate <= 0 || playbackMaxSampleRate <= 0) return 0;
            var cap = Math.Min(sourceSampleRate, Math.Min(playbackMaxSampleRate, MaxSampleRate));
            foreach (var rate in SupportedSampleRates)
            {
                if (rate <= cap) return rate;
            }
            return 0;
        }

        public static bool IsSupportedSampleRate(int rate)
        {
            return Array.IndexOf(SupportedSampleRates, rate) >= 0;
        }
    }

    /// <summary>AAC 音频帧的协商载荷与线上帧头。帧头固定 20 字节，小端。</summary>
    internal static class AacFraming
    {
        public const byte Version = 1;
        public const int HeaderSize = 20;

        /// <summary>
        /// 把一包 raw AAC 组装成 AudioAac 的负载：
        ///   [0]     版本=1
        ///   [1]     声道数（固定 2）
        ///   [2]     audioProfileLevelIndication（编码器输出类型上的值，如 0x29 / 0x2B）
        ///   [3]     保留=0
        ///   [4..7]  采样率（Hz，int32）
        ///   [8..11] 目标码率（bps，int32；编码器 avgBps*8）
        ///   [12..15] 编码器 priming 采样帧数（解码端开头丢弃）
        ///   [16..19] 本帧折算回来源端原始 PCM 的字节数（用于丢弃统计）
        ///   [20..]  一包完整 raw AAC access unit
        /// </summary>
        public static byte[] Build(int sampleRate, int bitrate, byte profileLevel, int primingSamples,
            int rawPcmEquivalentBytes, byte[] aac, int aacOffset, int aacCount)
        {
            var payload = new byte[HeaderSize + aacCount];
            payload[0] = Version;
            payload[1] = 2;
            payload[2] = profileLevel;
            payload[3] = 0;
            WriteInt32(payload, 4, sampleRate);
            WriteInt32(payload, 8, bitrate);
            WriteInt32(payload, 12, primingSamples);
            WriteInt32(payload, 16, rawPcmEquivalentBytes);
            if (aacCount > 0 && aac != null) Buffer.BlockCopy(aac, aacOffset, payload, HeaderSize, aacCount);
            return payload;
        }

        public static bool TryParse(byte[] data, int offset, int count, out AacStreamConfig config, out int payloadOffset, out int payloadCount)
        {
            config = null;
            payloadOffset = 0;
            payloadCount = 0;
            if (data == null || count < HeaderSize || offset < 0 || offset + count > data.Length) return false;
            if (data[offset] != Version) return false;
            var channels = data[offset + 1];
            if (channels != 2) return false;
            var sampleRate = ReadInt32(data, offset + 4);
            if (!AacCodec.IsSupportedSampleRate(sampleRate)) return false;
            config = new AacStreamConfig
            {
                SampleRate = sampleRate,
                Channels = channels,
                ProfileLevel = data[offset + 2],
                Bitrate = ReadInt32(data, offset + 8),
                PrimingSamples = ReadInt32(data, offset + 12),
                RawBytesEquivalent = ReadInt32(data, offset + 16)
            };
            payloadOffset = offset + HeaderSize;
            payloadCount = count - HeaderSize;
            return true;
        }

        private static void WriteInt32(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private static int ReadInt32(byte[] buffer, int offset)
        {
            return buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);
        }
    }

    internal sealed class AacStreamConfig
    {
        public int SampleRate;
        public int Channels;
        public int Bitrate;
        public byte ProfileLevel;
        public int PrimingSamples;
        /// <summary>本帧 AAC 折算回来源端原始 PCM 的字节数（服务端用于丢弃统计，这里只读出来核对）。</summary>
        public int RawBytesEquivalent;
    }

    /// <summary>对 Media Foundation 的最小封装：常量、MFT 枚举激活、全局初始化。</summary>
    internal static class AacMediaFoundation
    {
        public static readonly Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00aa00389b71");
        public static readonly Guid MFAudioFormat_AAC = new Guid("00001610-0000-0010-8000-00aa00389b71");
        public static readonly Guid MFAudioFormat_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");
        public static readonly Guid MFAudioFormat_Float = new Guid("00000003-0000-0010-8000-00aa00389b71");

        public static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        public static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        public static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        public static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new Guid("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        public static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new Guid("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
        public static readonly Guid MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION = new Guid("7632f0e6-9538-4d61-acda-ea29c8c14456");
        public static readonly Guid MF_MT_USER_DATA = new Guid("b6bc765f-4c3b-40a4-bd51-2535b66fe09d");
        public static readonly Guid MFT_FRIENDLY_NAME_Attribute = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");

        public static readonly Guid MFT_CATEGORY_AUDIO_ENCODER = new Guid("91c64bd0-f91e-4d8c-9276-db248279d975");
        public static readonly Guid MFT_CATEGORY_AUDIO_DECODER = new Guid("9ea73fb4-ef7a-4559-8d5d-719d8f0426c7");

        public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);

        private static readonly object startSync = new object();
        private static bool started;

        public static void EnsureStarted()
        {
            lock (startSync)
            {
                if (started) return;
                MediaFoundationApi.Startup();
                started = true;
            }
        }

        public static IMFTransform ActivateTransform(Guid category, string friendlyNamePart)
        {
            EnsureStarted();
            foreach (var activate in MediaFoundationApi.EnumerateTransforms(category))
            {
                string name = null;
                try
                {
                    int length;
                    activate.GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, out name, out length);
                }
                catch (Exception)
                {
                    continue;
                }
                if (string.IsNullOrEmpty(name) || name.IndexOf(friendlyNamePart, StringComparison.OrdinalIgnoreCase) < 0) continue;
                object obj;
                activate.ActivateObject(typeof(IMFTransform).GUID, out obj);
                return (IMFTransform)obj;
            }
            throw new InvalidOperationException("找不到 Windows 自带的 " + friendlyNamePart + "（Media Foundation 变换不可用）");
        }

        public static int GetUInt32(IMFMediaType type, Guid key)
        {
            int value;
            type.GetUINT32(key, out value);
            return value;
        }

        public static Guid GetGuid(IMFMediaType type, Guid key)
        {
            Guid value;
            type.GetGUID(key, out value);
            return value;
        }

        public static void Release(object comObject)
        {
            if (comObject == null) return;
            try
            {
                if (Marshal.IsComObject(comObject)) Marshal.FinalReleaseComObject(comObject);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>把任意 PCM 采集块转成 float32 双声道帧并做下采样（Lanczos 窗 sinc 插值）。</summary>
    internal sealed class StereoPcmResampler
    {
        private const int HalfTaps = 16;
        private readonly double step;
        private readonly double cutoff;
        private readonly List<float> left = new List<float>();
        private readonly List<float> right = new List<float>();
        private long baseFrame;
        private long receivedFrames;
        private double nextOutPos;

        public StereoPcmResampler(int sourceRate, int targetRate)
        {
            if (sourceRate <= 0 || targetRate <= 0) throw new ArgumentOutOfRangeException();
            step = (double)sourceRate / targetRate;
            cutoff = Math.Min(1.0, (double)targetRate / sourceRate);
        }

        public void Append(float[] srcLeft, float[] srcRight, int count, Action<float, float> emit)
        {
            if (count <= 0) return;
            for (var i = 0; i < count; i++)
            {
                left.Add(srcLeft[i]);
                right.Add(srcRight[i]);
            }
            receivedFrames += count;

            while (nextOutPos + HalfTaps < receivedFrames)
            {
                var i0 = (long)Math.Floor(nextOutPos);
                var frac = nextOutPos - i0;
                double sumL = 0, sumR = 0, weightSum = 0;
                for (var k = -HalfTaps; k <= HalfTaps; k++)
                {
                    var x = k - frac;
                    if (Math.Abs(x) >= HalfTaps) continue;
                    var sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * cutoff * x) / (Math.PI * cutoff * x);
                    var window = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x / HalfTaps) / (Math.PI * x / HalfTaps);
                    var weight = cutoff * sinc * window;
                    long idx = i0 + k;
                    if (idx < 0) idx = 0;
                    else if (idx >= receivedFrames) idx = receivedFrames - 1;
                    var listIndex = (int)(idx - baseFrame);
                    sumL += left[listIndex] * weight;
                    sumR += right[listIndex] * weight;
                    weightSum += weight;
                }
                if (Math.Abs(weightSum) < 1e-12)
                {
                    var center = (int)(Math.Max(0, Math.Min(receivedFrames - 1, i0)) - baseFrame);
                    emit(left[center], right[center]);
                }
                else
                {
                    emit((float)(sumL / weightSum), (float)(sumR / weightSum));
                }
                nextOutPos += step;
            }

            // 丢掉不再会被任何未来输出点用到的历史帧
            var keepFrom = (long)Math.Floor(nextOutPos) - HalfTaps - 2;
            var drop = (int)(keepFrom - baseFrame);
            if (drop > 0)
            {
                if (drop > left.Count) drop = left.Count;
                left.RemoveRange(0, drop);
                right.RemoveRange(0, drop);
                baseFrame += drop;
            }
        }
    }

    /// <summary>
    /// 一条连接一个的 AAC 编码器。非线程安全：只在它所属会话的采集回调线程上使用。
    /// </summary>
    internal sealed class AacEncoder : IDisposable
    {
        private readonly IMFTransform transform;
        private readonly IMFMediaType inputType;
        private readonly IMFMediaType outputType;
        private readonly int sourceRate;
        private readonly int sourceChannels;
        private readonly int sourceBytesPerSample;
        private readonly bool sourceIsFloat;
        private readonly int sourceBlockAlign;
        private readonly MFT_OUTPUT_STREAM_INFO outputInfo;
        private readonly byte[] frameBytes = new byte[AacCodec.SamplesPerFrame * 2 * 2];
        private int frameFill;
        private readonly StereoPcmResampler resampler;
        private long submittedFrames;
        private bool disposed;

        public int SampleRate { get; private set; }
        public int Bitrate { get; private set; }
        public byte ProfileLevel { get; private set; }
        public int Channels { get { return 2; } }
        public int RawBytesPerEncodedFrame { get; private set; }

        private AacEncoder(IMFTransform transform, IMFMediaType inputType, IMFMediaType outputType,
            int sourceRate, int sourceChannels, int sourceBytesPerSample, bool sourceIsFloat, int sourceBlockAlign,
            int chosenRate, int bitrate, byte profileLevel, MFT_OUTPUT_STREAM_INFO outputInfo)
        {
            this.transform = transform;
            this.inputType = inputType;
            this.outputType = outputType;
            this.sourceRate = sourceRate;
            this.sourceChannels = sourceChannels;
            this.sourceBytesPerSample = sourceBytesPerSample;
            this.sourceIsFloat = sourceIsFloat;
            this.sourceBlockAlign = sourceBlockAlign;
            SampleRate = chosenRate;
            Bitrate = bitrate;
            ProfileLevel = profileLevel;
            this.outputInfo = outputInfo;
            if (chosenRate != sourceRate) resampler = new StereoPcmResampler(sourceRate, chosenRate);
            RawBytesPerEncodedFrame = (int)Math.Round((double)AacCodec.SamplesPerFrame * SourceBytesPerSecond / chosenRate);
        }

        private int SourceBytesPerSecond { get { return sourceRate * sourceBlockAlign; } }

        /// <summary>
        /// 按来源采集格式与播放端最高可接受采样率建编码器。格式不支持或没有任何可用采样率时返回 null 并说明原因。
        /// </summary>
        public static AacEncoder TryCreate(WaveFormat sourceFormat, int playbackMaxSampleRate, out string error)
        {
            error = null;
            if (sourceFormat == null) { error = "没有来源格式"; return null; }
            var rate = sourceFormat.SampleRate;
            var channels = sourceFormat.Channels;
            if (rate <= 0 || channels < 1 || channels > 2)
            {
                error = "来源声道数或采样率不在 AAC 支持范围（" + channels + " 声道 " + rate + " Hz）";
                return null;
            }
            var blockAlign = sourceFormat.BlockAlign;
            if (blockAlign <= 0 || blockAlign % channels != 0)
            {
                error = "来源 PCM 块对齐不合法";
                return null;
            }
            var bytesPerSample = blockAlign / channels;
            bool isFloat;
            try
            {
                var extensible = sourceFormat as WaveFormatExtensible;
                if (extensible != null)
                {
                    if (extensible.SubFormat == AudioSubTypes.IeeeFloat) isFloat = true;
                    else if (extensible.SubFormat == AudioSubTypes.Pcm) isFloat = false;
                    else { error = "来源编码不是 PCM/IEEE float"; return null; }
                }
                else
                {
                    if (sourceFormat.WaveFormatTag == AudioEncoding.IeeeFloat) isFloat = true;
                    else if (sourceFormat.WaveFormatTag == AudioEncoding.Pcm) isFloat = false;
                    else { error = "来源编码不是 PCM/IEEE float"; return null; }
                }
            }
            catch (Exception e)
            {
                error = "读取来源编码失败：" + e.Message;
                return null;
            }
            if (isFloat && bytesPerSample != 4) { error = "只支持 32 位 float 来源"; return null; }
            if (!isFloat && (bytesPerSample < 2 || bytesPerSample > 4)) { error = "只支持 16/24/32 位整数 PCM 来源"; return null; }

            var chosenRate = AacCodec.ChooseSampleRate(rate, playbackMaxSampleRate);
            if (chosenRate == 0)
            {
                error = "没有同时不超过来源端(" + rate + " Hz)与播放端(" + playbackMaxSampleRate + " Hz)的 AAC 采样率";
                return null;
            }

            IMFTransform mft = null;
            IMFMediaType outType = null;
            IMFMediaType inType = null;
            try
            {
                mft = AacMediaFoundation.ActivateTransform(AacMediaFoundation.MFT_CATEGORY_AUDIO_ENCODER, "AAC");
                int bestBps = -1;
                byte profile = 0;
                for (var i = 0; i < 1000; i++)
                {
                    IMFMediaType mt;
                    try { mft.GetOutputAvailableType(0, i, out mt); }
                    catch (Exception) { break; }
                    if (AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AUDIO_SAMPLES_PER_SECOND) != chosenRate) continue;
                    if (AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AUDIO_NUM_CHANNELS) != 2) continue;
                    if (AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AAC_PAYLOAD_TYPE) != 0) continue;
                    var bps = AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AUDIO_AVG_BYTES_PER_SECOND);
                    if (bps > bestBps)
                    {
                        bestBps = bps;
                        profile = (byte)AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION);
                        if (outType != null) AacMediaFoundation.Release(outType);
                        outType = mt;
                    }
                }
                if (outType == null) { error = "编码器没有 " + chosenRate + " Hz 双声道 raw AAC 输出类型"; return null; }
                mft.SetOutputType(0, outType, 0);

                for (var i = 0; i < 1000; i++)
                {
                    IMFMediaType mt;
                    try { mft.GetInputAvailableType(0, i, out mt); }
                    catch (Exception) { break; }
                    if (AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AUDIO_SAMPLES_PER_SECOND) != chosenRate) continue;
                    if (AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AUDIO_NUM_CHANNELS) != 2) continue;
                    if (AacMediaFoundation.GetGuid(mt, AacMediaFoundation.MF_MT_SUBTYPE) != AacMediaFoundation.MFAudioFormat_PCM) continue;
                    inType = mt;
                    break;
                }
                if (inType == null) { error = "编码器没有 " + chosenRate + " Hz 双声道 PCM 输入类型"; return null; }
                mft.SetInputType(0, inType, 0);

                MFT_OUTPUT_STREAM_INFO outInfo;
                mft.GetOutputStreamInfo(0, out outInfo);
                mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
                mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);

                var encoder = new AacEncoder(mft, inType, outType, rate, channels, bytesPerSample, isFloat, blockAlign,
                    chosenRate, bestBps * 8, profile, outInfo);
                return encoder;
            }
            catch (Exception e)
            {
                error = "创建 AAC 编码器失败：" + e.Message;
                AacMediaFoundation.Release(outType);
                AacMediaFoundation.Release(inType);
                AacMediaFoundation.Release(mft);
                return null;
            }
        }

        /// <summary>
        /// 编入一块来源 PCM。返回这一步产出的 raw AAC 包（可能为空：编码器要先攒满 1024 采样，且开头有 ~2 帧延迟）。
        /// 抛异常表示编码器已不可用，调用方应停用本条连接的 AAC 并回退。
        /// </summary>
        public List<byte[]> Encode(byte[] pcm, int offset, int count)
        {
            if (disposed) throw new ObjectDisposedException("AacEncoder");
            var packets = new List<byte[]>();
            if (pcm == null || count <= 0) return packets;
            var frames = count / sourceBlockAlign;
            if (frames <= 0) return packets;
            var left = new float[frames];
            var right = new float[frames];
            for (var i = 0; i < frames; i++)
            {
                var pos = offset + i * sourceBlockAlign;
                float l, r;
                if (sourceChannels == 1)
                {
                    l = r = ReadSample(pcm, pos);
                }
                else
                {
                    l = ReadSample(pcm, pos);
                    r = ReadSample(pcm, pos + sourceBytesPerSample);
                }
                left[i] = l;
                right[i] = r;
            }
            if (resampler == null)
            {
                for (var i = 0; i < frames; i++) AppendStereoFrame(left[i], right[i], packets);
            }
            else
            {
                resampler.Append(left, right, frames, delegate(float l, float r) { AppendStereoFrame(l, r, packets); });
            }
            return packets;
        }

        private float ReadSample(byte[] data, int pos)
        {
            if (sourceIsFloat)
            {
                return BitConverter.ToSingle(data, pos);
            }
            if (sourceBytesPerSample == 2)
            {
                return BitConverter.ToInt16(data, pos) / 32768f;
            }
            if (sourceBytesPerSample == 3)
            {
                var value = data[pos] | (data[pos + 1] << 8) | ((sbyte)data[pos + 2] << 16);
                return value / 8388608f;
            }
            return BitConverter.ToInt32(data, pos) / 2147483648f;
        }

        private void AppendStereoFrame(float l, float r, List<byte[]> packets)
        {
            if (float.IsNaN(l)) l = 0; else if (l > 1f) l = 1f; else if (l < -1f) l = -1f;
            if (float.IsNaN(r)) r = 0; else if (r > 1f) r = 1f; else if (r < -1f) r = -1f;
            var i16L = (short)Math.Max(-32768, Math.Min(32767, (int)(l * 32767f)));
            var i16R = (short)Math.Max(-32768, Math.Min(32767, (int)(r * 32767f)));
            var p = frameFill;
            frameBytes[p] = (byte)i16L; frameBytes[p + 1] = (byte)(i16L >> 8);
            frameBytes[p + 2] = (byte)i16R; frameBytes[p + 3] = (byte)(i16R >> 8);
            frameFill += 4;
            if (frameFill >= frameBytes.Length)
            {
                frameFill = 0;
                SubmitFrame(packets);
            }
        }

        private void SubmitFrame(List<byte[]> packets)
        {
            var sample = MediaFoundationApi.CreateSample();
            var memory = MediaFoundationApi.CreateMemoryBuffer(frameBytes.Length);
            try
            {
                IntPtr ptr; int maxLen, curLen;
                memory.Lock(out ptr, out maxLen, out curLen);
                Marshal.Copy(frameBytes, 0, ptr, frameBytes.Length);
                memory.Unlock();
                memory.SetCurrentLength(frameBytes.Length);
                sample.AddBuffer(memory);
                var duration = (long)AacCodec.SamplesPerFrame * 10000000L / SampleRate;
                sample.SetSampleTime(submittedFrames * duration);
                sample.SetSampleDuration(duration);
                submittedFrames++;
                transform.ProcessInput(0, sample, 0);
            }
            finally
            {
                AacMediaFoundation.Release(memory);
                AacMediaFoundation.Release(sample);
            }
            DrainOutputs(packets);
        }

        private void DrainOutputs(List<byte[]> packets)
        {
            while (true)
            {
                var outSample = MediaFoundationApi.CreateSample();
                var outMemory = MediaFoundationApi.CreateMemoryBuffer(Math.Max(outputInfo.cbSize, 8192));
                outSample.AddBuffer(outMemory);
                try
                {
                    var buffers = new MFT_OUTPUT_DATA_BUFFER[1];
                    buffers[0].dwStreamID = 0;
                    buffers[0].pSample = outSample;
                    _MFT_PROCESS_OUTPUT_STATUS status;
                    var hr = transform.ProcessOutput(_MFT_PROCESS_OUTPUT_FLAGS.None, 1, buffers, out status);
                    if (hr == AacMediaFoundation.MF_E_TRANSFORM_NEED_MORE_INPUT) break;
                    if (hr != 0) throw new COMException("AAC 编码器 ProcessOutput 失败", hr);
                    if (buffers[0].pSample == null) break;
                    IMFMediaBuffer contiguous;
                    buffers[0].pSample.ConvertToContiguousBuffer(out contiguous);
                    try
                    {
                        int len; contiguous.GetCurrentLength(out len);
                        if (len > 0)
                        {
                            IntPtr ptr; int maxLen, curLen;
                            contiguous.Lock(out ptr, out maxLen, out curLen);
                            var bytes = new byte[len];
                            Marshal.Copy(ptr, bytes, 0, len);
                            contiguous.Unlock();
                            packets.Add(bytes);
                        }
                    }
                    finally
                    {
                        AacMediaFoundation.Release(contiguous);
                    }
                }
                finally
                {
                    AacMediaFoundation.Release(outMemory);
                    AacMediaFoundation.Release(outSample);
                }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch (Exception) { }
            try { transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, IntPtr.Zero); } catch (Exception) { }
            AacMediaFoundation.Release(inputType);
            AacMediaFoundation.Release(outputType);
            AacMediaFoundation.Release(transform);
        }
    }

    /// <summary>
    /// 一条接收连接一个的 AAC 解码器。输出恒为 float32 双声道，采样率由调用方按帧头传入。
    /// 非线程安全：只在接收读循环线程上使用。
    /// </summary>
    internal sealed class AacDecoder : IDisposable
    {
        private readonly IMFTransform transform;
        private readonly IMFMediaType inputType;
        private readonly IMFMediaType outputType;
        private readonly MFT_OUTPUT_STREAM_INFO outputInfo;
        private readonly int sampleRate;
        private readonly int channels;
        private int primingRemaining;
        private long packetIndex;
        private bool disposed;

        public int SampleRate { get { return sampleRate; } }
        public int Channels { get { return channels; } }

        public AacDecoder(int sampleRate, int channels, int bitrate, byte profileLevel, int primingSamples)
        {
            if (!AacCodec.IsSupportedSampleRate(sampleRate)) throw new ArgumentOutOfRangeException("sampleRate");
            if (channels != 2) throw new ArgumentOutOfRangeException("channels");
            this.sampleRate = sampleRate;
            this.channels = channels;
            primingRemaining = Math.Max(0, primingSamples);

            int[] freqTable = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };
            var freqIdx = Array.IndexOf(freqTable, sampleRate);
            if (freqIdx < 0) throw new ArgumentOutOfRangeException("sampleRate");
            var asc = (2 << 11) | (freqIdx << 7) | (channels << 3);
            var userData = new byte[]
            {
                0, 0, profileLevel, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                (byte)(asc >> 8), (byte)(asc & 0xFF)
            };

            IMFTransform mft = null;
            IMFMediaType inType = null;
            IMFMediaType outType = null;
            try
            {
                mft = AacMediaFoundation.ActivateTransform(AacMediaFoundation.MFT_CATEGORY_AUDIO_DECODER, "AAC");
                inType = MediaFoundationApi.CreateMediaType();
                inType.SetGUID(AacMediaFoundation.MF_MT_MAJOR_TYPE, AacMediaFoundation.MFMediaType_Audio);
                inType.SetGUID(AacMediaFoundation.MF_MT_SUBTYPE, AacMediaFoundation.MFAudioFormat_AAC);
                inType.SetUINT32(AacMediaFoundation.MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
                inType.SetUINT32(AacMediaFoundation.MF_MT_AUDIO_NUM_CHANNELS, channels);
                inType.SetUINT32(AacMediaFoundation.MF_MT_AUDIO_BITS_PER_SAMPLE, 32);
                inType.SetUINT32(AacMediaFoundation.MF_MT_AAC_PAYLOAD_TYPE, 0);
                inType.SetUINT32(AacMediaFoundation.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, profileLevel);
                inType.SetBlob(AacMediaFoundation.MF_MT_USER_DATA, userData, userData.Length);
                try { mft.SetInputType(0, inType, 0); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("AAC 解码器拒绝输入类型：rate=" + sampleRate + " ch=" + channels
                        + " profile=0x" + profileLevel.ToString("X2") + " asc=0x" + asc.ToString("X4")
                        + " userData=" + BitConverter.ToString(userData) + "：", ex);
                }

                for (var i = 0; i < 1000; i++)
                {
                    IMFMediaType mt;
                    try { mft.GetOutputAvailableType(0, i, out mt); }
                    catch (Exception) { break; }
                    if (AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AUDIO_SAMPLES_PER_SECOND) != sampleRate) continue;
                    if (AacMediaFoundation.GetUInt32(mt, AacMediaFoundation.MF_MT_AUDIO_NUM_CHANNELS) != channels) continue;
                    if (AacMediaFoundation.GetGuid(mt, AacMediaFoundation.MF_MT_SUBTYPE) != AacMediaFoundation.MFAudioFormat_Float) continue;
                    outType = mt;
                    break;
                }
                if (outType == null) throw new InvalidOperationException("AAC 解码器没有 " + sampleRate + " Hz float32 输出类型");
                mft.SetOutputType(0, outType, 0);
                MFT_OUTPUT_STREAM_INFO outInfo;
                mft.GetOutputStreamInfo(0, out outInfo);

                transform = mft;
                this.inputType = inType;
                this.outputType = outType;
                outputInfo = outInfo;
                transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
                transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
            }
            catch (Exception)
            {
                AacMediaFoundation.Release(outType);
                AacMediaFoundation.Release(inType);
                AacMediaFoundation.Release(mft);
                throw;
            }
        }

        /// <summary>
        /// 解一包 raw AAC。返回 float32 双声道 PCM（可能为空：解码器内部有启动延迟）。开头的 priming 采样会在这里丢掉。
        /// </summary>
        public byte[] Decode(byte[] data, int offset, int count)
        {
            if (disposed) throw new ObjectDisposedException("AacDecoder");
            if (data == null || count <= 0) return null;
            var inputSample = MediaFoundationApi.CreateSample();
            var inputMemory = MediaFoundationApi.CreateMemoryBuffer(count);
            try
            {
                IntPtr ptr; int maxLen, curLen;
                inputMemory.Lock(out ptr, out maxLen, out curLen);
                Marshal.Copy(data, offset, ptr, count);
                inputMemory.Unlock();
                inputMemory.SetCurrentLength(count);
                inputSample.AddBuffer(inputMemory);
                var duration = (long)AacCodec.SamplesPerFrame * 10000000L / sampleRate;
                inputSample.SetSampleTime(packetIndex * duration);
                inputSample.SetSampleDuration(duration);
                packetIndex++;
                transform.ProcessInput(0, inputSample, 0);
            }
            finally
            {
                AacMediaFoundation.Release(inputMemory);
                AacMediaFoundation.Release(inputSample);
            }

            var decoded = new MemoryStream();
            while (true)
            {
                var outSample = MediaFoundationApi.CreateSample();
                var outMemory = MediaFoundationApi.CreateMemoryBuffer(Math.Max(outputInfo.cbSize, 65536));
                outSample.AddBuffer(outMemory);
                try
                {
                    var buffers = new MFT_OUTPUT_DATA_BUFFER[1];
                    buffers[0].dwStreamID = 0;
                    buffers[0].pSample = outSample;
                    _MFT_PROCESS_OUTPUT_STATUS status;
                    var hr = transform.ProcessOutput(_MFT_PROCESS_OUTPUT_FLAGS.None, 1, buffers, out status);
                    if (hr == AacMediaFoundation.MF_E_TRANSFORM_NEED_MORE_INPUT) break;
                    if (hr != 0) throw new COMException("AAC 解码器 ProcessOutput 失败", hr);
                    if (buffers[0].pSample == null) break;
                    IMFMediaBuffer contiguous;
                    buffers[0].pSample.ConvertToContiguousBuffer(out contiguous);
                    try
                    {
                        int len; contiguous.GetCurrentLength(out len);
                        if (len > 0)
                        {
                            IntPtr ptr; int maxLen, curLen;
                            contiguous.Lock(out ptr, out maxLen, out curLen);
                            var bytes = new byte[len];
                            Marshal.Copy(ptr, bytes, 0, len);
                            contiguous.Unlock();
                            decoded.Write(bytes, 0, len);
                        }
                    }
                    finally
                    {
                        AacMediaFoundation.Release(contiguous);
                    }
                }
                finally
                {
                    AacMediaFoundation.Release(outMemory);
                    AacMediaFoundation.Release(outSample);
                }
            }

            if (decoded.Length == 0) return null;
            var pcm = decoded.ToArray();
            var blockAlign = channels * 4;
            var frames = pcm.Length / blockAlign;
            var skipFrames = Math.Min(primingRemaining, frames);
            primingRemaining -= skipFrames;
            var skipBytes = skipFrames * blockAlign;
            if (skipBytes == 0) return pcm;
            if (skipBytes >= pcm.Length) return null;
            var trimmed = new byte[pcm.Length - skipBytes];
            Buffer.BlockCopy(pcm, skipBytes, trimmed, 0, trimmed.Length);
            return trimmed;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch (Exception) { }
            try { transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, IntPtr.Zero); } catch (Exception) { }
            AacMediaFoundation.Release(inputType);
            AacMediaFoundation.Release(outputType);
            AacMediaFoundation.Release(transform);
        }
    }
}
