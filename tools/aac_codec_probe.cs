// AAC 编解码链路验证探针（开发用，不参与产品运行）。
// 直接编译产品的 AudioCompression.cs / AudioFraming.cs，验证：
//   动态采样率选择规则、真实 Media Foundation AAC 编解码往返、priming 丢弃、声道/频率/相关性、
//   实测压缩比、以及来源采样率高于播放端上限时的下采样路径。
//
// 编译：
//   csc /nologo /out:tools\aac_codec_probe.exe tools\aac_codec_probe.cs ^
//       AudioStream\AudioServer\AudioCompression.cs AudioStream\AudioServer\AudioFraming.cs ^
//       /r:AudioStream\bin\Debug\CSCore.dll /r:tools\NAudio.Core.dll /r:tools\NAudio.Wasapi.dll ^
//       /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\netstandard.dll
using System;
using System.Collections.Generic;
using System.IO;
using AudioStream.AudioServer;
using CSCore;

internal static class AacCodecProbe
{
    private static int checks;
    private static int failures;

    private static void Check(string name, bool ok, string detail)
    {
        checks++;
        if (!ok) failures++;
        Console.WriteLine((ok ? "[通过] " : "[失败] ") + name + (string.IsNullOrEmpty(detail) ? "" : "  | " + detail));
    }

    private static int Main()
    {
        try
        {
            SelectorTests();
            RoundTrip(44100, 96000, 1, false);
            RoundTrip(48000, 96000, 1, false);
            RoundTrip(96000, 96000, 1, false);
            RoundTrip(48000, 44100, 1, true);
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine("[异常] " + e);
        }
        Console.WriteLine();
        Console.WriteLine("合计 " + checks + " 项，失败 " + failures + " 项");
        return failures == 0 ? 0 : 1;
    }

    private static void SelectorTests()
    {
        Check("来源44100 播放端96000 → 44100（不超过来源）", AacCodec.ChooseSampleRate(44100, 96000) == 44100, "");
        Check("来源96000 播放端96000 → 96000（三端都够，取最高）", AacCodec.ChooseSampleRate(96000, 96000) == 96000, "");
        Check("来源96000 播放端44100 → 44100（不超过播放端）", AacCodec.ChooseSampleRate(96000, 44100) == 44100, "");
        Check("来源48000 播放端96000 → 48000", AacCodec.ChooseSampleRate(48000, 96000) == 48000, "");
        Check("来源32000 播放端96000 → 32000", AacCodec.ChooseSampleRate(32000, 96000) == 32000, "");
        Check("来源16000 播放端48000 → 16000", AacCodec.ChooseSampleRate(16000, 48000) == 16000, "");
        Check("来源12000（编码器无此档）→ 11025", AacCodec.ChooseSampleRate(12000, 48000) == 11025, "");
        Check("来源192000 播放端192000 → 96000（编码器上限）", AacCodec.ChooseSampleRate(192000, 192000) == 96000, "");
        Check("来源8000 → 0（无可用档位，回退原样）", AacCodec.ChooseSampleRate(8000, 96000) == 0, "");
        Check("播放端未声明 → 0", AacCodec.ChooseSampleRate(44100, 0) == 0, "");
    }

    private static void RoundTrip(int sourceRate, int playbackMax, int seconds, bool expectResample)
    {
        var srcFormat = new WaveFormatExtensible(sourceRate, 32, 2, AudioSubTypes.IeeeFloat);
        string error;
        var encoder = AacEncoder.TryCreate(srcFormat, playbackMax, out error);
        Console.WriteLine();
        Console.WriteLine("===== 来源 " + sourceRate + " Hz float32 双声道，播放端上限 " + playbackMax + " Hz =====");
        if (encoder == null)
        {
            Check("创建 AAC 编码器", false, error);
            return;
        }
        var expectedRate = AacCodec.ChooseSampleRate(sourceRate, playbackMax);
        Check("编码器选择采样率=" + expectedRate + " 码率=" + (encoder.Bitrate / 1000) + "kbps", encoder.SampleRate == expectedRate && encoder.Bitrate >= 16000, "profile=0x" + encoder.ProfileLevel.ToString("X2"));

        int inputFrames = sourceRate * seconds;
        float[] inL = new float[inputFrames];
        float[] inR = new float[inputFrames];
        for (int i = 0; i < inputFrames; i++)
        {
            double t = (double)i / sourceRate;
            inL[i] = (float)(0.30 * Math.Sin(2 * Math.PI * 440 * t));
            inR[i] = (float)(0.16 * Math.Sin(2 * Math.PI * 880 * t));
        }
        if (Environment.GetEnvironmentVariable("AAC_PROBE_NOISE") == "1")
        {
            uint seed = 12345;
            for (int i = 0; i < inputFrames; i++)
            {
                seed = seed * 1664525u + 1013904223u;
                inL[i] = ((seed >> 8) / 8388608f - 1f) * 0.30f;
                seed = seed * 1664525u + 1013904223u;
                inR[i] = ((seed >> 8) / 8388608f - 1f) * 0.16f;
            }
        }
        var rawPcm = new byte[inputFrames * 8];
        for (int i = 0; i < inputFrames; i++)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(inL[i]), 0, rawPcm, i * 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(inR[i]), 0, rawPcm, i * 8 + 4, 4);
        }

        var allPackets = new List<byte[]>();
        int chunkFrames = Math.Max(1, sourceRate / 100); // 10ms 一块，模拟 WASAPI 回调
        int offset = 0;
        while (offset < inputFrames)
        {
            int frames = Math.Min(chunkFrames, inputFrames - offset);
            var packets = encoder.Encode(rawPcm, offset * 8, frames * 8);
            if (packets != null) allPackets.AddRange(packets);
            offset += frames;
        }
        int payloadBytes = 0;
        foreach (var p in allPackets) payloadBytes += p.Length;
        double rawBytes = (double)inputFrames * 8;
        double ratio = payloadBytes / rawBytes;
        double wireRatio = (payloadBytes + allPackets.Count * AacFraming.HeaderSize) / rawBytes;
        Console.WriteLine("  原始 float32 PCM " + rawPcm.Length + " 字节 / " + seconds + "s（" + (rawPcm.Length * 8.0 / seconds / 1000) + " kbps）；AAC payload " + payloadBytes + " 字节 / " + allPackets.Count + " 包（" + (payloadBytes * 8.0 / seconds / 1000) + " kbps）；含帧头 " + (payloadBytes + allPackets.Count * AacFraming.HeaderSize) + " 字节");
        Check("压缩后显著小于原始 PCM（<20%）", ratio < 0.20 && allPackets.Count > 0, "payload 占原始 " + (ratio * 100).ToString("F2") + "%，含帧头 " + (wireRatio * 100).ToString("F2") + "%");
        Check("产生 AAC 帧", allPackets.Count > 0, allPackets.Count + " 包");

        byte[] first = allPackets[0];
        var header = AacFraming.Build(encoder.SampleRate, encoder.Bitrate, encoder.ProfileLevel, AacCodec.PrimingSamples, encoder.RawBytesPerEncodedFrame, first, 0, first.Length);
        AacStreamConfig config; int po, pc;
        bool parsed = AacFraming.TryParse(header, 0, header.Length, out config, out po, out pc);
        Check("帧头可解析且参数一致", parsed && config.SampleRate == encoder.SampleRate && config.Channels == 2 && config.Bitrate == encoder.Bitrate && config.PrimingSamples == AacCodec.PrimingSamples && pc == first.Length,
            parsed ? ("rate=" + config.SampleRate + " bitrate=" + config.Bitrate + " profile=0x" + config.ProfileLevel.ToString("X2") + " priming=" + config.PrimingSamples + " rawEq=" + encoder.RawBytesPerEncodedFrame) : "解析失败");
        if (!parsed) return;

        var decoder = new AacDecoder(config.SampleRate, config.Channels, config.Bitrate, config.ProfileLevel,
            Environment.GetEnvironmentVariable("AAC_PROBE_NOPRIME") == "1" ? 0 : config.PrimingSamples);
        var decoded = new MemoryStream();
        try
        {
            foreach (var packet in allPackets)
            {
                var frame = AacFraming.Build(encoder.SampleRate, encoder.Bitrate, encoder.ProfileLevel, AacCodec.PrimingSamples, encoder.RawBytesPerEncodedFrame, packet, 0, packet.Length);
                AacStreamConfig c2; int o2, n2;
                if (!AacFraming.TryParse(frame, 0, frame.Length, out c2, out o2, out n2)) continue;
                var pcm = decoder.Decode(frame, o2, n2);
                if (pcm != null && pcm.Length > 0) decoded.Write(pcm, 0, pcm.Length);
            }
        }
        finally
        {
            decoder.Dispose();
            encoder.Dispose();
        }
        var outBytes = decoded.ToArray();
        int outFrames = outBytes.Length / 8;
        Console.WriteLine("  解码输出 float32 双声道 " + outFrames + " 帧（" + (outFrames / (double)config.SampleRate).ToString("F3") + " 秒）");
        Check("解码有输出且为整帧", outFrames > 0 && outBytes.Length % 8 == 0, outFrames + " 帧");
        Check("解码开头过了编码器启动段后不是静音", outFrames > 2048 && Rms(outBytes, 2, 1024, 2048) > 0.01, outFrames > 2048 ? Rms(outBytes, 2, 1024, 2048).ToString("F4") : "-");

        // 与输入对齐后算左右声道相关性与过零率
        int compareFrames = Math.Min(outFrames, inputFrames) - 4096 - 1024;
        if (compareFrames < 4096) { Check("解码数据足够比较", false, "compareFrames=" + compareFrames); return; }
        int start = 4096;
        float[] refL = inL;
        float[] refR = inR;
        if (config.SampleRate != sourceRate)
        {
            // 下采样场景：拿理想目标采样率正弦当参考相位
            refL = new float[inputFrames];
            refR = new float[inputFrames];
            for (int i = 0; i < inputFrames; i++)
            {
                double t = (double)i / config.SampleRate;
                refL[i] = (float)(0.30 * Math.Sin(2 * Math.PI * 440 * t));
                refR[i] = (float)(0.16 * Math.Sin(2 * Math.PI * 880 * t));
            }
        }
        int lagL, lagR;
        double cL = BestCorrelation(outBytes, 0, refL, start, Math.Min(compareFrames, 4096), 3000, out lagL);
        double cR = BestCorrelation(outBytes, 1, refR, start, Math.Min(compareFrames, 4096), 3000, out lagR);
        double rmsL = Rms(outBytes, 2, start, compareFrames);
        double rmsR = Rms(outBytes, 1, start, compareFrames);
        double zcL = ZeroCrossRate(outBytes, 0, start, compareFrames, config.SampleRate);
        double zcR = ZeroCrossRate(outBytes, 1, start, compareFrames, config.SampleRate);
        Console.WriteLine("  左声道：RMS=" + rmsL.ToString("F4") + " 过零≈" + zcL.ToString("F0") + " Hz 相关=" + cL.ToString("F4") + " 延迟=" + lagL + " 帧；右声道：RMS=" + rmsR.ToString("F4") + " 过零≈" + zcR.ToString("F0") + " Hz 相关=" + cR.ToString("F4") + " 延迟=" + lagR + " 帧");
        Check("左声道波形与 440Hz 输入高度相关（>0.95）", cL > 0.95, cL.ToString("F4"));
        Check("右声道波形与 880Hz 输入高度相关（>0.95）", cR > 0.95, cR.ToString("F4"));
        Check("左右声道没有串/互换（左≈440Hz 右≈880Hz）", Math.Abs(zcL - 440) < 30 && Math.Abs(zcR - 880) < 50, zcL.ToString("F0") + " / " + zcR.ToString("F0"));
        Check("左右幅度比例保持（右/左≈0.533）", Math.Abs(rmsR / rmsL - (0.16 / 0.30)) < 0.08, (rmsR / rmsL).ToString("F3"));
        Check("采样率符合动态选择", config.SampleRate == expectedRate, config.SampleRate + " Hz");
        if (expectResample)
        {
            Check("来源高于上限时确实下采样编码", sourceRate != expectedRate && config.SampleRate == expectedRate, "来源 " + sourceRate + " → 编码 " + config.SampleRate);
        }
        // 整秒输入时编码器尾部还压着约 3 帧（约 70ms@44.1k/40ms@96k），不 flush 就不会出现在输出里；这正是流式延迟来源
        double expectedOutFrames = (double)inputFrames * config.SampleRate / sourceRate;
        double latencyFrames = expectedOutFrames - outFrames;
        double latencyMs = latencyFrames * 1000.0 / config.SampleRate;
        Console.WriteLine("  未输出尾部（编码器缓冲/延迟）≈" + latencyFrames.ToString("F0") + " 个编码后采样帧（" + latencyMs.ToString("F1") + " ms）");
        Check("时长合理（仅缺编码器尾部缓冲，不丢大段音频）", latencyFrames >= 0 && latencyMs < 120, latencyMs.ToString("F1") + " ms");
    }

    private static double Correlation(byte[] decoded, int channelOffsetFloats, float[] input, int startFrame, int frames)
    {
        double sumXY = 0, sumXX = 0, sumYY = 0;
        for (int i = 0; i < frames; i++)
        {
            double x = BitConverter.ToSingle(decoded, (startFrame + i) * 8 + channelOffsetFloats * 4);
            double y = input[startFrame + i];
            sumXY += x * y; sumXX += x * x; sumYY += y * y;
        }
        return sumXY / Math.Sqrt(sumXX * sumYY + 1e-30);
    }

    /// <summary>在 ±maxLag 范围内找使 decoded[start+i] 与 input[start+i+lag] 最相关的 lag。</summary>
    private static double BestCorrelation(byte[] decoded, int channelOffsetFloats, float[] input, int startFrame, int frames, int maxLag, out int bestLag)
    {
        bestLag = 0;
        double best = -2;
        for (int lag = -maxLag; lag <= maxLag; lag++)
        {
            double sumXY = 0, sumXX = 0, sumYY = 0;
            for (int i = 0; i < frames; i++)
            {
                double x = BitConverter.ToSingle(decoded, (startFrame + i) * 8 + channelOffsetFloats * 4);
                double y = input[startFrame + i + lag];
                sumXY += x * y; sumXX += x * x; sumYY += y * y;
            }
            double c = sumXY / Math.Sqrt(sumXX * sumYY + 1e-30);
            if (c > best) { best = c; bestLag = lag; }
        }
        return best;
    }

    private static double Rms(byte[] decoded, int channelCount, int startFrame, int frames)
    {
        double sum = 0; int n = 0;
        int stride = channelCount; // 传 2 取左声道、1 取右声道（调用处约定）
        for (int i = 0; i < frames; i++)
        {
            for (int ch = 0; ch < 2; ch++)
            {
                double v = BitConverter.ToSingle(decoded, (startFrame + i) * 8 + ch * 4);
                if (channelCount == 1 && ch == 0) continue;
                if (channelCount == 2 && ch == 1) continue;
                sum += v * v; n++;
            }
        }
        return Math.Sqrt(sum / Math.Max(1, n));
    }

    private static double ZeroCrossRate(byte[] decoded, int channelOffsetFloats, int startFrame, int frames, int sampleRate)
    {
        int crossings = 0; float prev = 0;
        for (int i = 0; i < frames; i++)
        {
            float v = BitConverter.ToSingle(decoded, (startFrame + i) * 8 + channelOffsetFloats * 4);
            if (i > 0 && ((prev < 0 && v >= 0) || (prev > 0 && v <= 0))) crossings++;
            prev = v;
        }
        return crossings * sampleRate / (2.0 * frames);
    }
}
