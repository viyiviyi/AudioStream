// AAC 能力与编解码探针（开发用）：枚举 Media Foundation 的 AAC 编解码 MFT、支持类型，
// 并真跑一遍“PCM -> AAC MFT -> 原始 AAC 帧 -> AAC 解码 MFT -> PCM”看通不通。
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.MediaFoundation;

internal static class AacProbe
{
    private static readonly Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFAudioFormat_AAC = new Guid("00001610-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFAudioFormat_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFAudioFormat_Float = new Guid("00000003-0000-0010-8000-00aa00389b71");

    private static Guid Key(string name)
    {
        var t = typeof(MediaFoundationAttributes);
        var f = t.GetField(name);
        if (f == null) throw new Exception("no attr " + name);
        return (Guid)f.GetValue(null);
    }

    private static string Name(IMFActivate a)
    {
        try { string s; int len; a.GetAllocatedString(Key("MFT_FRIENDLY_NAME_Attribute"), out s, out len); return s; }
        catch (Exception e) { return "<" + e.Message + ">"; }
    }

    private static int Get(IMFMediaType t, Guid k)
    {
        try { int v; t.GetUINT32(k, out v); return v; } catch { return -1; }
    }

    private static Guid GetGuid(IMFMediaType t, Guid k)
    {
        try { Guid v; t.GetGUID(k, out v); return v; } catch { return Guid.Empty; }
    }

    private static string Desc(IMFMediaType t)
    {
        return "sub=" + GetGuid(t, Key("MF_MT_SUBTYPE")).ToString().Substring(0, 8)
            + " rate=" + Get(t, Key("MF_MT_AUDIO_SAMPLES_PER_SECOND"))
            + " ch=" + Get(t, Key("MF_MT_AUDIO_NUM_CHANNELS"))
            + " bits=" + Get(t, Key("MF_MT_AUDIO_BITS_PER_SAMPLE"))
            + " avgBps=" + Get(t, Key("MF_MT_AUDIO_AVG_BYTES_PER_SECOND"))
            + " blockAlign=" + Get(t, Key("MF_MT_AUDIO_BLOCK_ALIGNMENT"))
            + " payload=" + Get(t, Key("MF_MT_AAC_PAYLOAD_TYPE"))
            + " profile=" + Get(t, Key("MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION"));
    }

    private static IMFTransform Activate(IMFActivate a)
    {
        object o;
        a.ActivateObject(typeof(IMFTransform).GUID, out o);
        return (IMFTransform)o;
    }

    private static IMFActivate FindMFT(string categoryName, string namePart)
    {
        var cat = (Guid)typeof(MediaFoundationTransformCategories).GetField(categoryName).GetValue(null);
        foreach (var a in MediaFoundationApi.EnumerateTransforms(cat))
        {
            var n = Name(a);
            if (n.IndexOf(namePart, StringComparison.OrdinalIgnoreCase) >= 0) return a;
        }
        throw new Exception("找不到 MFT: " + categoryName + " / " + namePart);
    }

    private static void DumpTypes(IMFTransform t, bool input)
    {
        int shown = 0;
        for (var i = 0; i < 1000; i++)
        {
            IMFMediaType mt;
            try
            {
                if (input) t.GetInputAvailableType(0, i, out mt);
                else t.GetOutputAvailableType(0, i, out mt);
            }
            catch { break; }
            var d = Desc(mt);
            if (showAll || (d.Contains("ch=2 ") && d.Contains("rate=" + ArgRate))) { Console.WriteLine("    " + d); shown++; }
        }
        Console.WriteLine("    (listed " + shown + " types)");
    }

    private static int ArgRate = 96000;
    private static bool showAll;

    private static void EncodeDecodeTest(int rate, int seconds)
    {
        Console.WriteLine("===== encode/decode test rate=" + rate + " =====");
        var enc = Activate(FindMFT("AudioEncoder", "AAC"));
        // 选最高码率的 raw AAC 双声道输出类型
        IMFMediaType bestOut = null; int bestBps = -1;
        for (var i = 0; i < 1000; i++)
        {
            IMFMediaType mt;
            try { enc.GetOutputAvailableType(0, i, out mt); } catch { break; }
            if (Get(mt, Key("MF_MT_AUDIO_SAMPLES_PER_SECOND")) != rate) continue;
            if (Get(mt, Key("MF_MT_AUDIO_NUM_CHANNELS")) != 2) continue;
            if (Get(mt, Key("MF_MT_AAC_PAYLOAD_TYPE")) != 0) continue;
            var bps = Get(mt, Key("MF_MT_AUDIO_AVG_BYTES_PER_SECOND"));
            if (bps > bestBps) { bestBps = bps; bestOut = mt; }
        }
        if (bestOut == null) { Console.WriteLine("  no output type for rate " + rate); return; }
        Console.WriteLine("  out selected: " + Desc(bestOut));
        try { enc.SetOutputType(0, bestOut, 0); Console.WriteLine("  SetOutputType ok"); }
        catch (Exception e) { Console.WriteLine("  SetOutputType ERR " + e.Message); return; }

        IMFMediaType bestIn = null;
        for (var i = 0; i < 1000; i++)
        {
            IMFMediaType mt;
            try { enc.GetInputAvailableType(0, i, out mt); } catch { break; }
            if (Get(mt, Key("MF_MT_AUDIO_SAMPLES_PER_SECOND")) != rate) continue;
            if (Get(mt, Key("MF_MT_AUDIO_NUM_CHANNELS")) != 2) continue;
            if (GetGuid(mt, Key("MF_MT_SUBTYPE")) == MFAudioFormat_PCM) { bestIn = mt; break; }
        }
        if (bestIn == null) { Console.WriteLine("  no PCM input type"); return; }
        Console.WriteLine("  in selected: " + Desc(bestIn));
        try { enc.SetInputType(0, bestIn, 0); Console.WriteLine("  SetInputType ok"); }
        catch (Exception e) { Console.WriteLine("  SetInputType ERR " + e.Message); return; }

        MFT_INPUT_STREAM_INFO ii; enc.GetInputStreamInfo(0, out ii);
        MFT_OUTPUT_STREAM_INFO oi; enc.GetOutputStreamInfo(0, out oi);
        Console.WriteLine("  inInfo cbsize=" + ii.cbSize + " flags=" + ii.dwFlags + " | outInfo cbsize=" + oi.cbSize + " flags=" + oi.dwFlags);

        enc.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
        enc.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);

        int frameSamples = 1024;
        int totalFrames = rate * seconds / frameSamples;
        var packets = new List<byte[]>();
        int inCount = 0, outCount = 0;
        for (int f = 0; f < totalFrames; f++)
        {
            int sampleCount = frameSamples;
            var pcm = new byte[sampleCount * 4];
            for (int i = 0; i < sampleCount; i++)
            {
                int n = f * frameSamples + i;
                double t = (double)n / rate;
                short v = (short)(Math.Sin(2 * Math.PI * 440 * t) * 12000);
                if (constInput) v = 8192;
                byte[] b = BitConverter.GetBytes(v);
                Buffer.BlockCopy(b, 0, pcm, i * 4, 2);
                Buffer.BlockCopy(b, 0, pcm, i * 4 + 2, 2);
            }
            var sample = MediaFoundationApi.CreateSample();
            var mb = MediaFoundationApi.CreateMemoryBuffer(pcm.Length);
            IntPtr p; int mx, cur;
            mb.Lock(out p, out mx, out cur);
            Marshal.Copy(pcm, 0, p, pcm.Length);
            mb.Unlock();
            mb.SetCurrentLength(pcm.Length);
            sample.AddBuffer(mb);
            sample.SetSampleTime((long)f * frameSamples * 10000000L / rate);
            sample.SetSampleDuration((long)frameSamples * 10000000L / rate);
            try { enc.ProcessInput(0, sample, 0); inCount++; }
            catch (Exception e) { Console.WriteLine("  ProcessInput ERR at " + f + ": " + e.Message); break; }
            var beforePackets = packets.Count;
            DrainEncoder(enc, oi, packets);
            if (beforePackets == 0 && packets.Count > 0) Console.WriteLine("  first encoder output after feeding " + (f + 1) + " input frames");
        }
        try { enc.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch (Exception e) { Console.WriteLine("  EOS msg err " + e.Message); }
        // 排空
        DrainEncoder(enc, oi, packets);
        Console.WriteLine("  fed=" + inCount + " packets=" + packets.Count);
        int totalBytes = 0; foreach (var pk in packets) totalBytes += pk.Length;
        Console.WriteLine("  encoded bytes=" + totalBytes + " for " + seconds + "s -> " + (totalBytes * 8 / seconds / 1000) + " kbps; first packet: " + (packets.Count > 0 ? BitConverter.ToString(packets[0], 0, Math.Min(12, packets[0].Length)) : "-"));
        if (packets.Count > 0) File.WriteAllBytes("_aac_packets_" + rate + ".bin", packets[0]);

        // 解码
        Console.WriteLine("  -- decode --");
        var dec = Activate(FindMFT("AudioDecoder", "AAC"));
        int[] freqIdxTable = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };
        int freqIdx = Array.IndexOf(freqIdxTable, rate);
        if (freqIdx < 0) { Console.WriteLine("  invalid AAC rate " + rate); return; }
        int asc = (2 << 11) | (freqIdx << 7) | (2 << 3);
        byte profileByte = (byte)Get(bestOut, Key("MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION"));
        var userData = new byte[] { 0, 0, profileByte, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(asc >> 8), (byte)(asc & 0xFF) };
        var di = MediaFoundationApi.CreateMediaType();
        di.SetGUID(Key("MF_MT_MAJOR_TYPE"), MFMediaType_Audio);
        di.SetGUID(Key("MF_MT_SUBTYPE"), MFAudioFormat_AAC);
        di.SetUINT32(Key("MF_MT_AUDIO_SAMPLES_PER_SECOND"), rate);
        di.SetUINT32(Key("MF_MT_AUDIO_NUM_CHANNELS"), 2);
        di.SetUINT32(Key("MF_MT_AUDIO_BITS_PER_SAMPLE"), 32);
        di.SetUINT32(Key("MF_MT_AAC_PAYLOAD_TYPE"), 0);
        di.SetUINT32(Key("MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION"), profileByte);
        di.SetBlob(Key("MF_MT_USER_DATA"), userData, userData.Length);
        try { dec.SetInputType(0, di, 0); Console.WriteLine("  dec SetInputType ok (ASC=0x" + asc.ToString("X4") + ", profile=0x" + profileByte.ToString("X2") + ")"); }
        catch (Exception e) { Console.WriteLine("  dec SetInputType ERR " + e.Message); return; }
        showAll = true;
        Console.WriteLine("  dec output available:");
        DumpTypes(dec, false);
        IMFMediaType decOut = null;
        for (var i = 0; i < 1000; i++)
        {
            IMFMediaType mt;
            try { dec.GetOutputAvailableType(0, i, out mt); } catch { break; }
            if (Get(mt, Key("MF_MT_AUDIO_SAMPLES_PER_SECOND")) != rate) continue;
            if (Get(mt, Key("MF_MT_AUDIO_NUM_CHANNELS")) != 2) continue;
            var sub = GetGuid(mt, Key("MF_MT_SUBTYPE"));
            if (sub == MFAudioFormat_Float) { decOut = mt; break; }
            if (sub == MFAudioFormat_PCM && decOut == null) decOut = mt;
        }
        if (decOut == null) { Console.WriteLine("  dec no output type at rate"); return; }
        Console.WriteLine("  dec out selected: " + Desc(decOut));
        try { dec.SetOutputType(0, decOut, 0); Console.WriteLine("  dec SetOutputType ok"); }
        catch (Exception e) { Console.WriteLine("  dec SetOutputType ERR " + e.Message); return; }
        MFT_OUTPUT_STREAM_INFO doi; dec.GetOutputStreamInfo(0, out doi);
        Console.WriteLine("  dec outInfo cbsize=" + doi.cbSize + " flags=" + doi.dwFlags);
        dec.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
        dec.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
        int decodedBytes = 0, decodedPackets = 0;
        var firstOut = new byte[0];
        decodedAll = new MemoryStream();
        for (int pi = 0; pi < packets.Count; pi++)
        {
            var pk = packets[pi];
            var sample = MediaFoundationApi.CreateSample();
            var mb = MediaFoundationApi.CreateMemoryBuffer(pk.Length);
            IntPtr p; int mx, cur;
            mb.Lock(out p, out mx, out cur);
            Marshal.Copy(pk, 0, p, pk.Length);
            mb.Unlock();
            mb.SetCurrentLength(pk.Length);
            sample.AddBuffer(mb);
            sample.SetSampleTime((long)pi * 10000000L * 1024 / rate);
            sample.SetSampleDuration((long)10000000L * 1024 / rate);
            try { dec.ProcessInput(0, sample, 0); }
            catch (Exception e) { Console.WriteLine("  dec ProcessInput ERR at " + pi + ": " + e.Message); break; }
            DrainDecoder(dec, doi, ref decodedBytes, ref decodedPackets, ref firstOut);
        }
        try { dec.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch { }
        try { dec.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, IntPtr.Zero); } catch { }
        DrainDecoder(dec, doi, ref decodedBytes, ref decodedPackets, ref firstOut);
        Console.WriteLine("  decoded packets=" + decodedPackets + " bytes=" + decodedBytes + " -> pcm bytes/sec=" + (decodedBytes / seconds) + (firstOut.Length > 0 ? " firstOut=" + BitConverter.ToString(firstOut, 0, Math.Min(16, firstOut.Length)) : ""));
        var decBytes = decodedAll.ToArray();
        int firstNonZero = -1;
        for (int i = 0; i + 4 <= decBytes.Length; i += 8)
        {
            float v = BitConverter.ToSingle(decBytes, i);
            if (v != 0f) { firstNonZero = i / 8; break; }
        }
        double peak = 0;
        for (int i = 0; i + 4 <= decBytes.Length; i += 4)
        {
            double v = Math.Abs(BitConverter.ToSingle(decBytes, i));
            if (v > peak) peak = v;
        }
        Console.WriteLine("  decoded frames=" + (decBytes.Length / 8) + " firstNonZeroFrame=" + firstNonZero + " peak=" + peak.ToString("F4"));
    }

    private static MemoryStream decodedAll;
    private static bool constInput;

    private static void DrainDecoder(IMFTransform dec, MFT_OUTPUT_STREAM_INFO doi, ref int totalBytes, ref int packets, ref byte[] firstOut)
    {
        while (true)
        {
            var buffers = new MFT_OUTPUT_DATA_BUFFER[1];
            buffers[0].dwStreamID = 0;
            if ((doi.dwFlags & _MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0)
            {
                var outSample = MediaFoundationApi.CreateSample();
                var outBuf = MediaFoundationApi.CreateMemoryBuffer(Math.Max(doi.cbSize, 65536));
                outSample.AddBuffer(outBuf);
                buffers[0].pSample = outSample;
            }
            int hr = 0;
            _MFT_PROCESS_OUTPUT_STATUS status;
            try { hr = dec.ProcessOutput(_MFT_PROCESS_OUTPUT_FLAGS.None, 1, buffers, out status); }
            catch (Exception e) { Console.WriteLine("  dec ProcessOutput EX " + e.Message); return; }
            if (hr == unchecked((int)0xC00D6D72)) return;
            if (hr != 0) { Console.WriteLine("  dec ProcessOutput hr=0x" + hr.ToString("X8")); return; }
            if (buffers[0].pSample == null) return;
            IMFMediaBuffer mb;
            buffers[0].pSample.ConvertToContiguousBuffer(out mb);
            int len; mb.GetCurrentLength(out len);
            IntPtr p; int mx, cur;
            mb.Lock(out p, out mx, out cur);
            var bytes = new byte[len];
            Marshal.Copy(p, bytes, 0, len);
            mb.Unlock();
            if (decodedAll != null) decodedAll.Write(bytes, 0, bytes.Length);
            totalBytes += len; packets++;
            if (firstOut.Length == 0 && len > 0) firstOut = bytes;
        }
    }

    private static void DrainEncoder(IMFTransform enc, MFT_OUTPUT_STREAM_INFO oi, List<byte[]> packets)
    {
        while (true)
        {
            var buffers = new MFT_OUTPUT_DATA_BUFFER[1];
            buffers[0].dwStreamID = 0;
            if (buffers[0].pSample == null && (oi.dwFlags & _MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0)
            {
                var outSample = MediaFoundationApi.CreateSample();
                var outBuf = MediaFoundationApi.CreateMemoryBuffer(Math.Max(oi.cbSize, 8192));
                outSample.AddBuffer(outBuf);
                buffers[0].pSample = outSample;
            }
            var hr = 0;
            _MFT_PROCESS_OUTPUT_STATUS status;
            try { hr = enc.ProcessOutput(_MFT_PROCESS_OUTPUT_FLAGS.None, 1, buffers, out status); }
            catch (Exception e) { Console.WriteLine("  ProcessOutput EX " + e.Message); return; }
            if (hr != 0)
            {
                Console.WriteLine("  ProcessOutput hr=0x" + hr.ToString("X8"));
                return;
            }
            if (buffers[0].pSample == null) return;
            IMFMediaBuffer mb;
            buffers[0].pSample.ConvertToContiguousBuffer(out mb);
            int len; mb.GetCurrentLength(out len);
            IntPtr p; int mx, cur;
            mb.Lock(out p, out mx, out cur);
            var bytes = new byte[len];
            Marshal.Copy(p, bytes, 0, len);
            mb.Unlock();
            packets.Add(bytes);
        }
    }

    private static int Main(string[] args)
    {
        MediaFoundationApi.Startup();
        if (args.Length >= 2 && args[0] == "test")
        {
            if (args.Length >= 3 && args[2] == "const") constInput = true;
            EncodeDecodeTest(int.Parse(args[1]), 1);
        }
        else
        {
            showAll = true;
            foreach (var catName in new[] { "AudioEncoder", "AudioDecoder" })
            {
                var cat = (Guid)typeof(MediaFoundationTransformCategories).GetField(catName).GetValue(null);
                Console.WriteLine("===== " + catName + " =====");
                foreach (var a in MediaFoundationApi.EnumerateTransforms(cat))
                {
                    var n = Name(a);
                    if (!n.ToUpperInvariant().Contains("AAC")) continue;
                    Console.WriteLine("MFT: " + n);
                    IMFTransform t = null;
                    try
                    {
                        t = Activate(a);
                        Console.WriteLine(" -- input types --");
                        DumpTypes(t, true);
                        Console.WriteLine(" -- output types --");
                        DumpTypes(t, false);
                    }
                    catch (Exception e) { Console.WriteLine(" ERR " + e); }
                    finally { if (t != null) try { Marshal.FinalReleaseComObject(t); } catch { } }
                }
            }
        }
        MediaFoundationApi.Shutdown();
        return 0;
    }
}
