// 无损音频压缩的验证探针：编解码逐字节往返 + 压缩比 + 真实 TCP 链路协商。
// 只在开发时用，不参与产品运行。
//
// 编译（用 .NET Framework 自带的 csc，与 AudioStream 同一份源码）：
//   csc /nologo /out:tools\compress_probe.exe tools\compress_probe.cs ^
//       AudioStream\AudioServer\AudioCompression.cs AudioStream\AudioServer\AudioFraming.cs ^
//       /r:AudioStream\bin\Debug\CSCore.dll
//
// 用法：
//   tools\compress_probe.exe                          只跑合成信号往返与压缩比
//   tools\compress_probe.exe live <host> <port> <deviceId>
//                                                     连真实服务端验协商（旧式原样 / 新式压缩）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using AudioStream.AudioServer;
using CSCore;

internal static class CompressProbe
{
    private static int failures;
    private static int checks;

    private static void Check(string name, bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "[通过] " : "[失败] ") + name + (string.IsNullOrEmpty(detail) ? "" : "  | " + detail));
    }

    private static int Main(string[] args)
    {
        if (args.Length >= 4 && args[0] == "live")
        {
            RunLive(args[1], int.Parse(args[2]), args[3]);
        }
        else
        {
            RunSynthetic();
        }
        Console.WriteLine();
        Console.WriteLine("合计 " + checks + " 项，失败 " + failures + " 项");
        return failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------
    // 合成信号：逐字节往返 + 压缩比
    // ------------------------------------------------------------------

    private sealed class SignalCase
    {
        public string Name;
        public WaveFormat Format;
        public int BytesPerSample;
        public int Channels;
        public bool Float;
        public int SampleRate;
        public int Bits;
        public Func<int, int, float> Generator; // (frameIndex, channel) -> 浮点样本 [-1,1)
        public int TotalFrames = 48000;
        public int ChunkFrames = 480;
        public int ExtraTailBytes = 0;
        public int SpecialPattern = 0; // 1 = 写入特殊位模式的 float
    }

    private static void RunSynthetic()
    {
        var cases = new List<SignalCase>();

        Add(cases, "float32 立体声 48k / 440Hz 正弦（全精度 float）", 48000, 32, 2, true,
            delegate(int f, int ch) { return (float)(Math.Sin(2 * Math.PI * 440.0 * f / 48000.0 + ch * 0.3) * 0.5); });
        Add(cases, "float32 立体声 48k / 1kHz 正弦（全精度 float）", 48000, 32, 2, true,
            delegate(int f, int ch) { return (float)(Math.Sin(2 * Math.PI * 1000.0 * f / 48000.0) * 0.8); });
        Add(cases, "float32 立体声 48k / 由 16bit 整数换算的 1kHz", 48000, 32, 2, true,
            delegate(int f, int ch) { short s = (short)Math.Round(Math.Sin(2 * Math.PI * 1000.0 * f / 48000.0) * 32767 * 0.8); return s / 32768f; });
        Add(cases, "float32 立体声 48k / 多音叠加近似音乐", 48000, 32, 2, true,
            delegate(int f, int ch)
            {
                double t = f / 48000.0;
                double env = 0.6 + 0.35 * Math.Sin(2 * Math.PI * 2.5 * t);
                double v = 0.32 * Math.Sin(2 * Math.PI * 220 * t) + 0.22 * Math.Sin(2 * Math.PI * 660 * t + 0.4)
                    + 0.14 * Math.Sin(2 * Math.PI * 1760 * t + 1.1) + 0.05 * Math.Sin(2 * Math.PI * 5200 * t);
                return (float)(v * env + 0.0004 * Math.Sin(2 * Math.PI * 7919 * t));
            });
        Add(cases, "float32 立体声 48k / 静音（全 0）", 48000, 32, 2, true,
            delegate(int f, int ch) { return 0f; });
        Add(cases, "float32 立体声 48k / 白噪声（不可压）", 48000, 32, 2, true,
            delegate(int f, int ch) { return (float)((NextRandom() - 0.5) * 0.9); });
        Add(cases, "float32 单声道 44.1k / 300Hz 正弦", 44100, 32, 1, true,
            delegate(int f, int ch) { return (float)(Math.Sin(2 * Math.PI * 300.0 * f / 44100.0) * 0.25); });

        Add(cases, "int16 立体声 48k / 1kHz 正弦", 48000, 16, 2, false,
            delegate(int f, int ch) { return (float)Math.Sin(2 * Math.PI * 1000.0 * f / 48000.0); });
        Add(cases, "int16 立体声 48k / 静音", 48000, 16, 2, false, delegate(int f, int ch) { return 0f; });
        Add(cases, "int16 单声道 16k / 300Hz 正弦", 16000, 16, 1, false,
            delegate(int f, int ch) { return (float)(Math.Sin(2 * Math.PI * 300.0 * f / 16000.0) * 0.6); });
        Add(cases, "int16 立体声 48k / 白噪声", 48000, 16, 2, false,
            delegate(int f, int ch) { return (float)((NextRandom() - 0.5) * 1.2); });

        Add(cases, "int24 立体声 48k / 1kHz 正弦", 48000, 24, 2, false,
            delegate(int f, int ch) { return (float)Math.Sin(2 * Math.PI * 1000.0 * f / 48000.0); });
        Add(cases, "int24 立体声 48k / 静音", 48000, 24, 2, false, delegate(int f, int ch) { return 0f; });

        Add(cases, "int32 立体声 48k / 1kHz 正弦", 48000, 32, 2, false,
            delegate(int f, int ch) { return (float)Math.Sin(2 * Math.PI * 1000.0 * f / 48000.0); });
        Add(cases, "int32 立体声 48k / 由 16bit 放大的信号", 48000, 32, 2, false,
            delegate(int f, int ch) { short s = (short)Math.Round(Math.Sin(2 * Math.PI * 440.0 * f / 48000.0) * 20000); return s / 32768f; });

        var tail = Add(cases, "float32 立体声 / 块尾带 3 字节不完整帧", 48000, 32, 2, true,
            delegate(int f, int ch) { return (float)(Math.Sin(2 * Math.PI * 500.0 * f / 48000.0) * 0.3); });
        tail.ExtraTailBytes = 3;

        var edge = Add(cases, "float32 单声道 / 特殊位模式（±0、次正规数、±∞、NaN）", 48000, 32, 1, true,
            delegate(int f, int ch) { return 0f; });
        edge.SpecialPattern = 1;
        edge.TotalFrames = 480 * 3;
        edge.ChunkFrames = 480;

        foreach (var c in cases) RunCase(c);
    }

    private static SignalCase Add(List<SignalCase> list, string name, int sampleRate, int bits, int channels, bool isFloat, Func<int, int, float> gen)
    {
        WaveFormat format;
        if (isFloat) format = new WaveFormatExtensible(sampleRate, bits, channels, AudioSubTypes.IeeeFloat);
        else format = new WaveFormat(sampleRate, bits, channels);
        var c = new SignalCase
        {
            Name = name,
            Format = format,
            BytesPerSample = bits / 8,
            Channels = channels,
            Float = isFloat,
            SampleRate = sampleRate,
            Bits = bits,
            Generator = gen
        };
        list.Add(c);
        return c;
    }

    private static uint noiseState = 0x12345678u;
    private static double NextRandom()
    {
        noiseState = noiseState * 1664525u + 1013904223u;
        return (noiseState >> 8) / 16777216.0;
    }

    private static void RunCase(SignalCase c)
    {
        var encoder = PcmEncoder.TryCreate(c.Format);
        Check(c.Name + " · 编码器可建立", encoder != null, "");
        if (encoder == null) return;

        var decoder = new PcmDecoder();
        var blockAlign = c.BytesPerSample * c.Channels;
        long rawTotal = 0;
        long compressedTotal = 0;
        long wireTotal = 0;
        var roundtripOk = true;
        var firstBad = "";
        var framesLeft = c.TotalFrames;
        var frameBase = 0;

        while (framesLeft > 0)
        {
            var frames = Math.Min(c.ChunkFrames, framesLeft);
            var tailBytes = (framesLeft - frames == 0) ? c.ExtraTailBytes : 0;
            var pcm = new byte[frames * blockAlign + tailBytes];
            FillPcm(c, pcm, frames, frameBase);

            byte[] compressed;
            try
            {
                compressed = encoder.Encode(pcm, 0, pcm.Length);
            }
            catch (Exception ex)
            {
                roundtripOk = false;
                firstBad = "编码抛异常：" + ex.Message;
                break;
            }
            if (compressed == null)
            {
                roundtripOk = false;
                firstBad = "编码返回 null";
                break;
            }
            rawTotal += pcm.Length;
            compressedTotal += compressed.Length;
            wireTotal += Math.Min(pcm.Length, compressed.Length);

            int decodedLength;
            byte[] decoded;
            try
            {
                decoded = decoder.Decode(compressed, 0, compressed.Length, out decodedLength);
            }
            catch (Exception ex)
            {
                roundtripOk = false;
                firstBad = "解码抛异常：" + ex.Message;
                break;
            }
            if (decodedLength != pcm.Length)
            {
                roundtripOk = false;
                firstBad = "解码长度 " + decodedLength + " != 原始 " + pcm.Length;
                break;
            }
            for (var i = 0; i < pcm.Length; i++)
            {
                if (decoded[i] != pcm[i])
                {
                    roundtripOk = false;
                    firstBad = "第 " + i + " 字节不一致：原始 " + pcm[i] + " 解码 " + decoded[i];
                    break;
                }
            }
            if (!roundtripOk) break;

            frameBase += frames;
            framesLeft -= frames;
        }

        // 另一种边界：随机把一块本身里塞进不齐的长度，直接验剩余字节
        var emptyLike = encoder.Encode(new byte[1], 0, 1);
        if (emptyLike != null)
        {
            roundtripOk = false;
            firstBad = "小于一帧的输入不应该产生压缩帧";
        }

        var ratio = rawTotal > 0 ? 100.0 * wireTotal / rawTotal : 0;
        var rawPayloadRatio = rawTotal > 0 ? 100.0 * compressedTotal / rawTotal : 0;
        Console.WriteLine(string.Format("{0} | 原始 {1:N0} B -> 压缩负载 {2:N0} B（{3:F2}%），实际线上取较小者 {4:N0} B（{5:F2}%），往返{6}",
            c.Name.PadRight(40), rawTotal, compressedTotal, rawPayloadRatio, wireTotal, ratio,
            roundtripOk ? "逐字节一致" : "不一致：" + firstBad));
        if (!roundtripOk) failures++;
        checks++;
    }

    private static void FillPcm(SignalCase c, byte[] pcm, int frames, int frameBase)
    {
        var blockAlign = c.BytesPerSample * c.Channels;
        for (var f = 0; f < frames; f++)
        {
            var frameIndex = frameBase + f;
            for (var ch = 0; ch < c.Channels; ch++)
            {
                var pos = f * blockAlign + ch * c.BytesPerSample;
                if (c.SpecialPattern == 1)
                {
                    WriteSpecialFloat(pcm, pos, frameIndex * c.Channels + ch);
                    continue;
                }
                if (c.Float)
                {
                    var v = c.Generator(frameIndex, ch);
                    var bits = BitConverter.ToUInt32(BitConverter.GetBytes(v), 0);
                    WriteUInt(pcm, pos, bits, 4);
                }
                else
                {
                    var v = c.Generator(frameIndex, ch);
                    var max = (1L << (c.Bits - 1)) - 1;
                    var value = (long)Math.Round(v * max);
                    if (value > max) value = max;
                    if (value < -max - 1) value = -max - 1;
                    WriteUInt(pcm, pos, (ulong)value, c.BytesPerSample);
                }
            }
        }
    }

    private static void WriteUInt(byte[] buffer, int pos, ulong value, int bytes)
    {
        for (var b = 0; b < bytes; b++) buffer[pos + b] = (byte)(value >> (8 * b));
    }

    private static void WriteSpecialFloat(byte[] pcm, int pos, int index)
    {
        var patterns = new uint[]
        {
            0x00000000, // +0
            0x80000000, // -0
            0x00000001, // 最小正次正规数
            0x80000001, // 最大负次正规数（-最小值）
            0x007FFFFF, // 最大次正规正数
            0x7F7FFFFF, // float.MaxValue
            0xFF7FFFFF, // float.MinValue
            0x3F800000, // +1
            0xBF800000, // -1
            0x7F800000, // +Inf
            0xFF800000, // -Inf
            0x7FC00000, // 静默 NaN
            0xFFC00001, // 负 NaN 带负载
            0x7F800001  // 信号 NaN
        };
        var bits = patterns[index % patterns.Length];
        WriteUInt(pcm, pos, bits, 4);
    }

    // ------------------------------------------------------------------
    // 真实链路：TCP 端到端
    // ------------------------------------------------------------------

    private const byte KindAudio = 1;
    private const byte KindText = 2;
    private const byte KindWaveFormat = 3;
    private const byte KindAudioCompressed = 4;

    private static void RunLive(string host, int port, string deviceId)
    {
        Console.WriteLine("== 真实服务端协商验证：连接 " + host + ":" + port + " 设备 " + deviceId + " ==");
        var rawResult = RunClient(host, port, deviceId, false);
        Console.WriteLine("旧式客户端（不发 /Codec/1）：音频帧 " + rawResult.RawFrames + "，压缩帧 " + rawResult.CompressedFrames
            + "，原始字节 " + rawResult.RawBytes + "，耗时 " + rawResult.ElapsedMs + "ms");
        Check("旧式客户端只收到原始 Audio 帧", rawResult.CompressedFrames == 0 && rawResult.RawFrames > 0,
            "raw=" + rawResult.RawFrames + " compressed=" + rawResult.CompressedFrames);
        Check("旧式客户端的原始帧长度都是整帧", rawResult.Misaligned == 0, "不齐 " + rawResult.Misaligned);

        var newResult = RunClient(host, port, deviceId, true);
        Console.WriteLine("新客户端（发 /Codec/1）：音频帧 " + newResult.RawFrames + "，压缩帧 " + newResult.CompressedFrames
            + "，线上负载 " + newResult.CompressedBytes + " B 解出 PCM " + newResult.DecodedBytes + " B"
            + "，压缩后/原始 = " + (newResult.DecodedBytes > 0 ? (100.0 * newResult.CompressedBytes / newResult.DecodedBytes).ToString("F2") : "-") + "%"
            + "，耗时 " + newResult.ElapsedMs + "ms");
        Check("新客户端收到无损压缩帧", newResult.CompressedFrames > 0, "compressed=" + newResult.CompressedFrames);
        Check("新客户端解出的每一帧都是整帧", newResult.Misaligned == 0 && newResult.DecodeErrors == 0,
            "不齐 " + newResult.Misaligned + "，解码错误 " + newResult.DecodeErrors);
        var rawFramesEst = newResult.DecodedBytes; // 实际 PCM 字节数
        var expectedDurationMs = newResult.DecodedBytes / (double)(rawResult.BytesPerSecond > 0 ? rawResult.BytesPerSecond : 1) * 1000.0;
        Console.WriteLine("新客户端解出的 PCM 时长 " + expectedDurationMs.ToString("F0") + "ms（实际连接 " + newResult.ElapsedMs + "ms）");
        Check("解出的 PCM 时长与连接时间同量级（0.5~1.5 倍）",
            expectedDurationMs > newResult.ElapsedMs * 0.5 && expectedDurationMs < newResult.ElapsedMs * 1.5 + 100,
            expectedDurationMs.ToString("F0") + "ms vs " + newResult.ElapsedMs + "ms");
        Check("新客户端确实省了流量", newResult.DecodedBytes > 0 && newResult.CompressedBytes < newResult.DecodedBytes,
            newResult.CompressedBytes + " < " + newResult.DecodedBytes);
    }

    private sealed class ClientResult
    {
        public long RawFrames;
        public long CompressedFrames;
        public long RawBytes;
        public long CompressedBytes;
        public long DecodedBytes;
        public int Misaligned;
        public int DecodeErrors;
        public int BytesPerSecond;
        public long ElapsedMs;
    }

    private static void SendText(NetworkStream stream, string text)
    {
        SendFrame(stream, KindText, Encoding.UTF8.GetBytes(text));
    }

    private static void SendFrame(NetworkStream stream, byte kind, byte[] payload)
    {
        var header = new byte[5];
        var total = payload.Length + 1;
        header[0] = (byte)total;
        header[1] = (byte)(total >> 8);
        header[2] = (byte)(total >> 16);
        header[3] = (byte)(total >> 24);
        header[4] = kind;
        stream.Write(header, 0, 5);
        if (payload.Length > 0) stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int count)
    {
        var done = 0;
        while (done < count)
        {
            int read;
            try { read = stream.Read(buffer, done + 0, count - done); }
            catch { return false; }
            if (read <= 0) return false;
            done += read;
        }
        return true;
    }

    private sealed class Frame
    {
        public byte Kind;
        public byte[] Payload;
    }

    private static Frame ReadFrame(Stream stream)
    {
        var header = new byte[5];
        if (!ReadExact(stream, header, 5)) return null;
        var total = header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24);
        if (total < 1 || total > 1024 * 1024) return null;
        var payload = new byte[total - 1];
        if (payload.Length > 0 && !ReadExact(stream, payload, payload.Length)) return null;
        return new Frame { Kind = header[4], Payload = payload };
    }

    private static ClientResult RunClient(string host, int port, string deviceId, bool useCodec)
    {
        var result = new ClientResult();
        using (var client = new TcpClient())
        {
            client.NoDelay = true;
            client.Connect(host, port);
            client.ReceiveTimeout = 3000;
            client.SendTimeout = 5000;
            var stream = client.GetStream();

            SendText(stream, "/Hello/ccccccccccccccccccccccccccccccc3/" + Uri.EscapeDataString("无损压缩验证探针"));
            var hello = ReadFrame(stream);
            if (hello == null || hello.Kind != KindText) throw new InvalidOperationException("握手没有回文本帧");
            var helloText = Encoding.UTF8.GetString(hello.Payload);
            if (!helloText.StartsWith("/Hello/")) throw new InvalidOperationException("握手被回绝：" + helloText);

            if (useCodec) SendText(stream, "/Codec/1");
            SendText(stream, "/WaveFormat/" + deviceId + "/0");
            var fmt = ReadFrame(stream);
            if (fmt == null) throw new InvalidOperationException("点单没有回应");
            if (fmt.Kind == KindText) throw new InvalidOperationException("点单被回绝：" + Encoding.UTF8.GetString(fmt.Payload));
            if (fmt.Kind != KindWaveFormat || fmt.Payload.Length < 16) throw new InvalidOperationException("点单回的不是格式帧");
            var sampleRate = BitConverter.ToInt32(fmt.Payload, 0);
            var bits = BitConverter.ToInt32(fmt.Payload, 4);
            var channels = BitConverter.ToInt32(fmt.Payload, 8);
            var encoding = BitConverter.ToInt32(fmt.Payload, 12);
            Console.WriteLine("点单格式：" + sampleRate + "Hz/" + bits + "bit/" + channels + "声道/编码 " + encoding);
            var blockAlign = channels * (bits / 8);
            result.BytesPerSecond = sampleRate * blockAlign;

            SendText(stream, "/Start");
            var decoder = new PcmDecoder();
            var sw = Stopwatch.StartNew();
            long lastPing = 0;
            while (sw.ElapsedMilliseconds < 3000)
            {
                if (sw.ElapsedMilliseconds - lastPing >= 1000)
                {
                    SendText(stream, "/Ping");
                    lastPing = sw.ElapsedMilliseconds;
                }
                Frame frame;
                try { frame = ReadFrame(stream); }
                catch (Exception) { break; }
                if (frame == null) break;
                if (frame.Kind == KindAudio)
                {
                    result.RawFrames++;
                    result.RawBytes += frame.Payload.Length;
                    if (blockAlign <= 0 || frame.Payload.Length % blockAlign != 0) result.Misaligned++;
                }
                else if (frame.Kind == KindAudioCompressed)
                {
                    result.CompressedFrames++;
                    result.CompressedBytes += frame.Payload.Length;
                    try
                    {
                        int decodedLength;
                        decoder.Decode(frame.Payload, 0, frame.Payload.Length, out decodedLength);
                        result.DecodedBytes += decodedLength;
                        if (blockAlign <= 0 || decodedLength % blockAlign != 0) result.Misaligned++;
                    }
                    catch (Exception)
                    {
                        result.DecodeErrors++;
                    }
                }
            }
            result.ElapsedMs = sw.ElapsedMilliseconds;
            try { SendText(stream, "/Pause"); } catch (Exception) { }
        }
        return result;
    }
}
