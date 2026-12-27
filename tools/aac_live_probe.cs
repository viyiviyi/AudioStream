// 真实 TcpServer 链路的 AAC 协商验证（开发用）：
//   aac_live_probe.exe aac <最大播放采样率> <秒数>   —— 新客户端，声明 /Codec/AAC/1/<rate>，统计 AudioAac 帧并解码
//   aac_live_probe.exe legacy202 <秒数>              —— 2.2.0 旧客户端（发 /Codec/1），应只收到原始 Audio 帧
//   aac_live_probe.exe raw <秒数>                    —— 旧式客户端不发协商，应只收到原始 Audio 帧
//
// 编译：
//   csc /nologo /out:tools\aac_live_probe.exe tools\aac_live_probe.cs ^
//       AudioStream\AudioServer\AudioCompression.cs AudioStream\AudioServer\AudioFraming.cs ^
//       /r:AudioStream\bin\Debug\CSCore.dll /r:tools\NAudio.Core.dll /r:tools\NAudio.Wasapi.dll ^
//       /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\netstandard.dll
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using AudioStream.AudioServer;

internal static class AacLiveProbe
{
    private static void SendText(NetworkStream stream, string text)
    {
        var frame = AudioFraming.EncodeText(text);
        stream.Write(frame, 0, frame.Length);
    }

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("用法：aac_live_probe.exe aac <maxRate> <seconds> | legacy202 <seconds> | raw <seconds>");
            return 2;
        }
        var mode = args[0];
        int maxRate = mode == "aac" ? int.Parse(args[1]) : 0;
        int seconds = int.Parse(mode == "aac" ? args[2] : args[1]);
        var client = new TcpClient();
        client.Connect("127.0.0.1", 12670);
        client.NoDelay = true;
        var stream = client.GetStream();
        stream.ReadTimeout = 2000;
        var reader = new FrameReader(stream, 256 * 1024);
        SendText(stream, "/Hello/probe-machine/probe");
        FrameKind kind; int count;
        if (!reader.ReadNext(out kind, out count) || kind != FrameKind.Text) { Console.WriteLine("握手失败"); return 1; }
        var hello = reader.ReadText(count);
        Console.WriteLine("握手：" + hello);
        if (mode == "aac") SendText(stream, "/Codec/AAC/1/" + maxRate);
        else if (mode == "legacy202") SendText(stream, "/Codec/1");
        SendText(stream, "/WaveFormat/default/0");
        AacStreamConfig config = null;
        int audioFrames = 0, aacFrames = 0, compressedFrames = 0, textFrames = 0;
        long audioBytes = 0, aacWireBytes = 0, rawEquivalentBytes = 0;
        long decodedBytes = 0;
        var decoder = new AacDecoderSink();
        var sw = Stopwatch.StartNew();
        bool started = false;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            try
            {
                if (!reader.ReadNext(out kind, out count)) break;
            }
            catch (System.IO.IOException)
            {
                continue;
            }
            if (kind == FrameKind.WaveFormat)
            {
                if (!started) { SendText(stream, "/Start"); started = true; }
                continue;
            }
            if (kind == FrameKind.Text) { textFrames++; continue; }
            if (kind == FrameKind.Audio)
            {
                audioFrames++; audioBytes += count;
            }
            else if (kind == FrameKind.AudioAac)
            {
                aacFrames++; aacWireBytes += count;
                AacStreamConfig c; int po, pc;
                if (AacFraming.TryParse(reader.Buffer, 0, count, out c, out po, out pc))
                {
                    if (config == null)
                    {
                        config = c;
                        decoder.Open(c);
                        Console.WriteLine("首帧配置：rate=" + c.SampleRate + " ch=" + c.Channels + " bitrate=" + c.Bitrate + " bps profile=0x" + c.ProfileLevel.ToString("X2") + " priming=" + c.PrimingSamples + " rawEqPerFrame=" + c.RawBytesEquivalent);
                    }
                    rawEquivalentBytes += c.RawBytesEquivalent;
                    decodedBytes += decoder.Feed(reader.Buffer, po, pc);
                }
            }
            else if (kind == FrameKind.AudioCompressed)
            {
                compressedFrames++;
            }
        }
        decoder.Close();
        try { SendText(stream, "/Pause"); } catch (Exception) { }
        client.Close();
        Console.WriteLine("模式=" + mode + " 时长=" + sw.Elapsed.TotalSeconds.ToString("F2") + "s 原始Audio帧=" + audioFrames + " 原始PCM字节=" + audioBytes + " AudioAac帧=" + aacFrames + " AAC线上字节(含20帧头)=" + aacWireBytes + " 旧无损帧=" + compressedFrames + " 文本帧=" + textFrames);
        if (config != null)
        {
            Console.WriteLine("AAC 实测：线上 " + (aacWireBytes * 8.0 / sw.Elapsed.TotalSeconds / 1000).ToString("F1") + " kbps；解码 float32 PCM " + decodedBytes + " 字节（" + (decodedBytes / sw.Elapsed.TotalSeconds).ToString("F0") + " B/s）；原始来源等效 " + rawEquivalentBytes + " 字节；压缩比(线上/原始等效)=" + (aacWireBytes * 100.0 / Math.Max(1, rawEquivalentBytes)).ToString("F2") + "%");
        }
        if (mode == "aac") return (aacFrames > 0 && audioFrames == 0 && compressedFrames == 0 && config != null && config.SampleRate == maxRateCapped(maxRate)) ? 0 : 1;
        return (audioFrames > 0 && aacFrames == 0 && compressedFrames == 0) ? 0 : 1;
    }

    private static int maxRateCapped(int announced) { return announced >= 44100 ? 44100 : (announced >= 32000 ? 32000 : announced); }

    private sealed class AacDecoderSink
    {
        private AacDecoder decoder;
        public void Open(AacStreamConfig c) { decoder = new AacDecoder(c.SampleRate, c.Channels, c.Bitrate, c.ProfileLevel, c.PrimingSamples); }
        public int Feed(byte[] data, int offset, int count)
        {
            try
            {
                var pcm = decoder.Decode(data, offset, count);
                return pcm == null ? 0 : pcm.Length;
            }
            catch (Exception e)
            {
                Console.WriteLine("解码出错：" + e.Message);
                return 0;
            }
        }
        public void Close() { if (decoder != null) decoder.Dispose(); }
    }
}
