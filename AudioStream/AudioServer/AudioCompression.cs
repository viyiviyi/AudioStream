using CSCore;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace AudioStream.AudioServer
{
    /// <summary>
    /// float32 与「有序整数」之间的映射，以及数值域预测结果的取整。
    /// 符号位为 0 时翻转符号位，为 1 时按位取反：-∞..+∞ 单调映射到 0..2^32-1。
    /// 这是双射，解码按逆映射即可还原一个 bit 不差的原值。
    /// </summary>
    internal static class AudioFloatOrdering
    {
        [StructLayout(LayoutKind.Explicit)]
        private struct Union
        {
            [FieldOffset(0)] public float Value;
            [FieldOffset(0)] public uint Bits;
        }

        public static long ToOrdered(uint bits)
        {
            return (bits & 0x80000000u) != 0 ? ~bits : bits ^ 0x80000000u;
        }

        public static uint FromOrdered(long ordered)
        {
            var o = (uint)ordered;
            return (o & 0x80000000u) != 0 ? o ^ 0x80000000u : ~o;
        }

        public static float ValueFromOrdered(long ordered)
        {
            var u = new Union();
            u.Bits = FromOrdered(ordered);
            return u.Value;
        }

        /// <summary>
        /// 把数值域的预测值（double）圆整到 float32 再映射成有序整数。
        /// 编解码必须做完全相同的运算：非数按 0、超出 float 范围先夹到 ±float.MaxValue。
        /// </summary>
        public static long OrderedFromPredictedValue(double predicted)
        {
            if (double.IsNaN(predicted)) predicted = 0;
            const double maxFloat = 3.4028234663852886E+38;
            if (predicted > maxFloat) predicted = maxFloat;
            else if (predicted < -maxFloat) predicted = -maxFloat;
            var u = new Union();
            u.Value = (float)predicted;
            return ToOrdered(u.Bits);
        }

        /// <summary>predictor 3..6：一阶 / 二阶 / 三阶 / 四阶数值域外推，历史不足时退回用前一个值。</summary>
        public static long PredictOrdered(int predictor, int i, double prev1, double prev2, double prev3, double prev4)
        {
            double predicted;
            switch (predictor)
            {
                case 3: predicted = prev1; break;
                case 4: predicted = i == 1 ? prev1 : 2 * prev1 - prev2; break;
                case 5: predicted = i < 3 ? prev1 : 3 * prev1 - 3 * prev2 + prev3; break;
                default: predicted = i < 4 ? prev1 : 4 * prev1 - 6 * prev2 + 4 * prev3 - prev4; break;
            }
            return OrderedFromPredictedValue(predicted);
        }
    }

    /// <summary>
    /// 网络音频链路用的无损 PCM 压缩。
    ///
    /// 为什么不用 FLAC：WASAPI 共享模式采集出来的通常是 32-bit IEEE float（混合格式），
    /// FLAC 只处理整数 PCM，要无损就得先找到精确的整数表示，反而绕远；而且这里每次只有
    /// 约 10ms 一块数据，逐块压缩不能攒帧。所以自己做了一个很轻的编码：
    ///
    ///   逐声道取样本 → 在候选预测器里挑代价最小的一个 → 残差 zig-zag 成无符号数
    ///   → Rice（Golomb-Rice）编码按位打包。
    ///   整数 PCM 用有序整数域上的 0/一阶/二阶预测；float32 除了这三种还多试四种数值域外推
    ///   （前值、二阶线性、三阶、四阶），先按真实的浮点数值外推、再圆整回 float32 映射到有序整数，
    ///   这样跨指数段（例如正弦过零）残差不会在按位域里突然放大。
    ///
    /// float 的处理：把一个 32 位 IEEE float 的位模式按「有序整数」重新排列——
    /// 符号位为 0 时翻转符号位，为 1 时按位取反。这样从 -∞ 到 +∞ 映射成单调递增的
    /// 32 位无符号数，相邻采样在数值上的接近就变成整数上的接近，预测和差分才成立；
    /// 解码时按同样的规则逆变换回来，32 位一个不差，是完全无损的。
    ///
    /// 帧负载布局（小端）：
    ///   [0]      版本 = 1
    ///   [1]      flags：bit0 = 1 表示 IEEE float 32
    ///   [2]      bytesPerSample（每声道每采样占的字节数 1..4）
    ///   [3]      channels（1..8）
    ///   [4..7]   frameCount（每声道采样数）
    ///   [8..11]  remainder（末尾凑不满一帧的原始字节数）
    ///   [12..]   每个声道 2 字节：predictor（0..6），k（Rice 参数 0..34）
    ///   随后是按位打包的码流（LSB 优先），最后是 remainder 个原始字节。
    /// 每个声道：先写首采样的原始定宽值，其余写残差的 Rice 码。
    ///
    /// 压缩是逐块的、有界的：压出来不比原文小就由调用方改发原始帧，绝不会膨胀。
    /// 编解码都不加锁也不共享状态：一条发送会话一个 PcmEncoder，一条接收会话一个 PcmDecoder。
    /// </summary>
    internal sealed class PcmCompressionFormat
    {
        public readonly int BytesPerSample;
        public readonly int Channels;
        public readonly bool IsFloat;

        public PcmCompressionFormat(int bytesPerSample, int channels, bool isFloat)
        {
            BytesPerSample = bytesPerSample;
            Channels = channels;
            IsFloat = isFloat;
        }

        public int BlockAlign { get { return BytesPerSample * Channels; } }

        /// <summary>判断一个采集格式能不能吃这套编码；不支持的格式返回 null，调用方回退原始 PCM。</summary>
        public static PcmCompressionFormat FromWaveFormat(WaveFormat format)
        {
            if (format == null) return null;
            var channels = format.Channels;
            if (channels < 1 || channels > 8) return null;
            var blockAlign = format.BlockAlign;
            if (blockAlign <= 0 || blockAlign % channels != 0) return null;
            var bytesPerSample = blockAlign / channels;
            if (bytesPerSample < 1 || bytesPerSample > 4) return null;

            bool isFloat;
            var extensible = format as WaveFormatExtensible;
            if (extensible != null)
            {
                if (extensible.SubFormat == AudioSubTypes.IeeeFloat) isFloat = true;
                else if (extensible.SubFormat == AudioSubTypes.Pcm) isFloat = false;
                else return null;
            }
            else
            {
                if (format.WaveFormatTag == AudioEncoding.IeeeFloat) isFloat = true;
                else if (format.WaveFormatTag == AudioEncoding.Pcm) isFloat = false;
                else return null;
            }
            if (isFloat && bytesPerSample != 4) return null;
            return new PcmCompressionFormat(bytesPerSample, channels, isFloat);
        }
    }

    internal sealed class PcmEncoder
    {
        private const int CodecVersion = 1;

        private readonly PcmCompressionFormat format;
        private readonly int[] predictors;
        private readonly int[] riceK;
        private long[] values;
        private float[] floatValues;
        private long[] residuals;
        private readonly BitWriter writer = new BitWriter();

        public PcmCompressionFormat Format { get { return format; } }

        private PcmEncoder(PcmCompressionFormat format)
        {
            this.format = format;
            predictors = new int[format.Channels];
            riceK = new int[format.Channels];
        }

        /// <summary>按采集格式建编码器；格式不在支持范围时返回 null。</summary>
        public static PcmEncoder TryCreate(WaveFormat format)
        {
            var descriptor = PcmCompressionFormat.FromWaveFormat(format);
            return descriptor == null ? null : new PcmEncoder(descriptor);
        }

        /// <summary>
        /// 把一块 PCM 编成压缩负载。返回的字节数若不小于原始长度，调用方应改发原始帧。
        /// 编码失败（数据长度不合法等）返回 null。
        /// </summary>
        public byte[] Encode(byte[] pcm, int offset, int count)
        {
            if (pcm == null || offset < 0 || count <= 0 || offset + count > pcm.Length) return null;
            var blockAlign = format.BlockAlign;
            var frameCount = count / blockAlign;
            if (frameCount <= 0) return null;
            var remainder = count - frameCount * blockAlign;

            if (values == null || values.Length < frameCount)
            {
                values = new long[frameCount];
                residuals = new long[frameCount];
                if (format.IsFloat) floatValues = new float[frameCount];
            }

            // 第一遍：为每个声道选预测阶数与其 Rice 参数
            for (var c = 0; c < format.Channels; c++)
            {
                ExtractChannel(pcm, offset, frameCount, c, values, floatValues);
                var bestPredictor = 0;
                var bestK = 0;
                var bestCost = double.MaxValue;
                // 浮点声道在数值有限时才启用数值域预测（3..6）；出现 NaN/Inf 时只用在有序整数域上做预测（0..2）
                var maxPredictor = format.IsFloat && AllFinite(floatValues, frameCount) ? 6 : 2;
                for (var predictor = 0; predictor <= maxPredictor; predictor++)
                {
                    FillResiduals(values, floatValues, frameCount, predictor, residuals);
                    int k;
                    var cost = ChooseRice(residuals, frameCount, out k);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestPredictor = predictor;
                        bestK = k;
                    }
                }
                predictors[c] = bestPredictor;
                riceK[c] = bestK;
            }

            // 第二遍：写负载
            writer.Reset();
            writer.WriteBits(CodecVersion, 8);
            writer.WriteBits(format.IsFloat ? 1UL : 0UL, 8);
            writer.WriteBits((ulong)format.BytesPerSample, 8);
            writer.WriteBits((ulong)format.Channels, 8);
            writer.WriteBits((ulong)(uint)frameCount, 32);
            writer.WriteBits((ulong)(uint)remainder, 32);
            for (var c = 0; c < format.Channels; c++)
            {
                writer.WriteBits((ulong)predictors[c], 8);
                writer.WriteBits((ulong)riceK[c], 8);
            }

            var sampleBits = format.BytesPerSample * 8;
            for (var c = 0; c < format.Channels; c++)
            {
                ExtractChannel(pcm, offset, frameCount, c, values, floatValues);
                FillResiduals(values, floatValues, frameCount, predictors[c], residuals);
                writer.WriteBits((ulong)values[0], sampleBits);
                var k = riceK[c];
                for (var i = 1; i < frameCount; i++)
                {
                    WriteRice(ZigZag(residuals[i]), k);
                }
            }

            // 位流收尾到字节边界，再补上末尾凑不满一帧的原始字节
            writer.Flush();
            var tail = offset + frameCount * blockAlign;
            for (var i = 0; i < remainder; i++) writer.WriteBits(pcm[tail + i], 8);
            writer.Flush();
            return writer.ToArray();
        }

        private static ulong ZigZag(long value)
        {
            return (ulong)((value << 1) ^ (value >> 63));
        }

        private void ExtractChannel(byte[] pcm, int offset, int frameCount, int channel, long[] target, float[] targetFloat)
        {
            var pos = offset + channel * format.BytesPerSample;
            var stride = format.BlockAlign;
            if (format.IsFloat)
            {
                for (var i = 0; i < frameCount; i++)
                {
                    var bits = (uint)(pcm[pos] | (pcm[pos + 1] << 8) | (pcm[pos + 2] << 16) | (pcm[pos + 3] << 24));
                    // 有序映射：负数按位取反，非负数翻转符号位。结果落在 0..2^32-1，单调递增。
                    target[i] = AudioFloatOrdering.ToOrdered(bits);
                    if (targetFloat != null) targetFloat[i] = BitConverter.ToSingle(pcm, pos);
                    pos += stride;
                }
            }
            else
            {
                for (var i = 0; i < frameCount; i++)
                {
                    long value;
                    switch (format.BytesPerSample)
                    {
                        case 1: value = (sbyte)pcm[pos]; break;
                        case 2: value = (short)(pcm[pos] | (pcm[pos + 1] << 8)); break;
                        case 3:
                            value = pcm[pos] | (pcm[pos + 1] << 8) | (pcm[pos + 2] << 16);
                            if ((value & 0x800000) != 0) value |= ~0xFFFFFFL;
                            break;
                        default:
                            value = (int)(pcm[pos] | (pcm[pos + 1] << 8) | (pcm[pos + 2] << 16) | (pcm[pos + 3] << 24));
                            break;
                    }
                    target[i] = value;
                    pos += stride;
                }
            }
        }

        private static bool AllFinite(float[] values, int frameCount)
        {
            for (var i = 0; i < frameCount; i++)
            {
                var v = values[i];
                if (float.IsNaN(v) || float.IsInfinity(v)) return false;
            }
            return true;
        }

        /// <summary>predictor 0..2：在有序整数 / 整数样本上预测；3..6：在数值域预测（仅 float32）。</summary>
        private static void FillResiduals(long[] values, float[] floatValues, int frameCount, int predictor, long[] residuals)
        {
            if (frameCount <= 1) return;
            if (predictor >= 3)
            {
                double prev1 = floatValues[0], prev2 = 0, prev3 = 0, prev4 = 0;
                for (var i = 1; i < frameCount; i++)
                {
                    var predicted = AudioFloatOrdering.PredictOrdered(predictor, i, prev1, prev2, prev3, prev4);
                    residuals[i] = values[i] - predicted;
                    prev4 = prev3;
                    prev3 = prev2;
                    prev2 = prev1;
                    prev1 = floatValues[i];
                }
                return;
            }

            var prev = values[0];
            long prevPrevious = 0;
            if (predictor == 0)
            {
                for (var i = 1; i < frameCount; i++) residuals[i] = values[i];
                return;
            }
            if (predictor == 1)
            {
                // 一阶预测：用前一个采样预测当前采样，预测值要随每个采样递进
                for (var i = 1; i < frameCount; i++)
                {
                    residuals[i] = values[i] - prev;
                    prev = values[i];
                }
                return;
            }
            for (var i = 1; i < frameCount; i++)
            {
                var predicted = i == 1 ? prev : 2 * prev - prevPrevious;
                residuals[i] = values[i] - predicted;
                prevPrevious = prev;
                prev = values[i];
            }
        }

        private static double ChooseRice(long[] residuals, int frameCount, out int bestK)
        {
            bestK = 0;
            var n = frameCount - 1;
            if (n <= 0) return 0;
            double sum = 0;
            for (var i = 1; i < frameCount; i++) sum += ZigZag(residuals[i]);
            var mean = sum / n;
            var estimate = 0;
            if (mean >= 1)
            {
                estimate = (int)Math.Floor(Math.Log(mean, 2));
                if (estimate > 34) estimate = 34;
            }
            var lo = Math.Max(0, estimate - 2);
            var hi = Math.Min(34, estimate + 2);
            var best = double.MaxValue;
            for (var k = lo; k <= hi; k++)
            {
                double cost = 0;
                for (var i = 1; i < frameCount; i++)
                {
                    var u = ZigZag(residuals[i]);
                    cost += (double)(u >> k) + 1 + k;
                }
                if (cost < best)
                {
                    best = cost;
                    bestK = k;
                }
            }
            return best;
        }

        private void WriteRice(ulong value, int k)
        {
            var quotient = value >> k;
            while (quotient >= 32)
            {
                writer.WriteBits(0, 32);
                quotient -= 32;
            }
            if (quotient > 0) writer.WriteBits(0, (int)quotient);
            writer.WriteBits(1, 1);
            if (k > 0) writer.WriteBits(value & ((1UL << k) - 1), k);
        }
    }

    internal sealed class PcmDecoder
    {
        private readonly int[] predictors = new int[8];
        private readonly int[] riceK = new int[8];
        private byte[] output;
        private readonly BitReader reader = new BitReader();
        private bool isFloatFormat;
        private int bytesPerSample;

        /// <summary>
        /// 解一帧压缩负载。返回值是内部复用的缓冲，长度见 decodedLength；调用方须在下次 Decode 前用完。
        /// 负载不合法时抛 InvalidDataException——连接上的数据已经不可信，只能让上层断开重连。
        /// </summary>
        public byte[] Decode(byte[] payload, int offset, int count, out int decodedLength)
        {
            decodedLength = 0;
            if (payload == null || offset < 0 || count < 12 || offset + count > payload.Length)
                throw new InvalidDataException("音频压缩帧太短");

            var version = payload[offset];
            if (version != 1) throw new InvalidDataException("音频压缩帧版本不支持：" + version);
            var isFloat = (payload[offset + 1] & 1) != 0;
            var sampleBytes = payload[offset + 2];
            var channels = payload[offset + 3];
            isFloatFormat = isFloat;
            bytesPerSample = sampleBytes;
            if (bytesPerSample < 1 || bytesPerSample > 4 || channels < 1 || channels > 8)
                throw new InvalidDataException("音频压缩帧的格式字段不合法");
            var frameCount = (int)((uint)(payload[offset + 4] | (payload[offset + 5] << 8) | (payload[offset + 6] << 16) | (payload[offset + 7] << 24)));
            var remainder = (int)((uint)(payload[offset + 8] | (payload[offset + 9] << 8) | (payload[offset + 10] << 16) | (payload[offset + 11] << 24)));
            if (frameCount < 0 || remainder < 0 || remainder >= channels * bytesPerSample)
                throw new InvalidDataException("音频压缩帧的采样数不合法");
            var headerBytes = 12 + channels * 2;
            if (count < headerBytes + remainder) throw new InvalidDataException("音频压缩帧头部不完整");

            var blockAlign = channels * bytesPerSample;
            var totalBytes = frameCount * blockAlign + remainder;
            if (output == null || output.Length < totalBytes) output = new byte[totalBytes];

            var planPos = offset + 12;
            for (var c = 0; c < channels; c++)
            {
                var predictor = payload[planPos + c * 2];
                var k = payload[planPos + c * 2 + 1];
                if (predictor > 6 || (predictor > 2 && !isFloat) || k > 34)
                    throw new InvalidDataException("音频压缩帧的预测参数不合法");
                predictors[c] = predictor;
                riceK[c] = k;
            }

            var bitStart = offset + headerBytes;
            var bitEnd = offset + count - remainder;
            if (bitEnd < bitStart) throw new InvalidDataException("音频压缩帧的码流长度不合法");
            reader.Reset(payload, bitStart, bitEnd);

            var sampleBits = bytesPerSample * 8;
            for (var c = 0; c < channels; c++)
            {
                ulong raw;
                if (!reader.ReadBits(sampleBits, out raw)) throw new InvalidDataException("音频压缩帧码流过短");
                long value;
                if (isFloat)
                {
                    value = (long)raw; // 有序映射值本身是 0..2^32-1 的无符号数
                }
                else
                {
                    var shift = 64 - sampleBits;
                    value = (long)(raw << shift) >> shift; // 符号扩展回有符号整数
                }
                WriteSample(value, c, 0, blockAlign);

                long prev1 = value;
                long prev2 = 0;
                // 数值域预测需要最近解码出的几个浮点值，且必须与编码端的递推完全一致
                double history1 = isFloat ? (double)AudioFloatOrdering.ValueFromOrdered(value) : 0;
                double history2 = 0, history3 = 0, history4 = 0;
                var predictor = predictors[c];
                var k = riceK[c];
                for (var i = 1; i < frameCount; i++)
                {
                    var residual = reader.ReadRice(k);
                    long predicted;
                    if (predictor == 0) predicted = 0;
                    else if (predictor == 1) predicted = prev1;
                    else if (predictor == 2) predicted = i == 1 ? prev1 : 2 * prev1 - prev2;
                    else predicted = AudioFloatOrdering.PredictOrdered(predictor, i, history1, history2, history3, history4);
                    value = predicted + residual;
                    if (isFloat && (value < 0 || value > 0xFFFFFFFFL))
                        throw new InvalidDataException("音频压缩帧的浮点值越界：声道 " + c + " 样本 " + i + " 值 " + value + "（预测阶数 " + predictor + "，k=" + k + "）");
                    WriteSample(value, c, i, blockAlign);
                    prev2 = prev1;
                    prev1 = value;
                    if (predictor >= 3)
                    {
                        history4 = history3;
                        history3 = history2;
                        history2 = history1;
                        history1 = (double)AudioFloatOrdering.ValueFromOrdered(value);
                    }
                }
            }

            if (remainder > 0)
            {
                Buffer.BlockCopy(payload, bitEnd, output, frameCount * blockAlign, remainder);
            }
            decodedLength = totalBytes;
            return output;
        }

        private void WriteSample(long value, int channel, int frameIndex, int blockAlign)
        {
            var pos = frameIndex * blockAlign + channel * bytesPerSample;
            if (isFloatFormat)
            {
                var ordered = (uint)value;
                var bits = (ordered & 0x80000000u) != 0 ? ordered ^ 0x80000000u : ~ordered;
                output[pos] = (byte)bits;
                output[pos + 1] = (byte)(bits >> 8);
                output[pos + 2] = (byte)(bits >> 16);
                output[pos + 3] = (byte)(bits >> 24);
            }
            else
            {
                var bits = (ulong)value;
                for (var b = 0; b < bytesPerSample; b++) output[pos + b] = (byte)(bits >> (8 * b));
            }
        }
    }

    /// <summary>按位写的缓冲。位序 LSB 优先，字节内低位先进。</summary>
    internal sealed class BitWriter
    {
        private byte[] buffer = new byte[256];
        private int bytePos;
        private int bitCount;
        private ulong acc;

        public void Reset()
        {
            bytePos = 0;
            bitCount = 0;
            acc = 0;
        }

        public void WriteBits(ulong value, int count)
        {
            if (count <= 0) return;
            if (count < 64) value &= (1UL << count) - 1;
            acc |= value << bitCount;
            bitCount += count;
            while (bitCount >= 8)
            {
                if (bytePos >= buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                buffer[bytePos++] = (byte)acc;
                acc >>= 8;
                bitCount -= 8;
            }
        }

        public void Flush()
        {
            if (bitCount > 0)
            {
                if (bytePos >= buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                buffer[bytePos++] = (byte)acc;
                acc = 0;
                bitCount = 0;
            }
        }

        public byte[] ToArray()
        {
            var result = new byte[bytePos];
            Buffer.BlockCopy(buffer, 0, result, 0, bytePos);
            return result;
        }
    }

    /// <summary>按位读的缓冲，与 BitWriter 对应。</summary>
    internal sealed class BitReader
    {
        private byte[] data;
        private int pos;
        private int end;
        private ulong acc;
        private int bits;

        public void Reset(byte[] source, int start, int end)
        {
            data = source;
            pos = start;
            this.end = end;
            acc = 0;
            bits = 0;
        }

        public bool ReadBits(int count, out ulong value)
        {
            value = 0;
            if (count <= 0) return true;
            while (bits < count)
            {
                if (pos >= end) return false;
                acc |= (ulong)data[pos++] << bits;
                bits += 8;
            }
            value = acc & ((1UL << count) - 1);
            acc >>= count;
            bits -= count;
            return true;
        }

        public long ReadRice(int k)
        {
            ulong quotient = 0;
            while (true)
            {
                ulong bit;
                if (!ReadBits(1, out bit)) throw new InvalidDataException("音频压缩帧码流过短");
                if (bit != 0) break;
                quotient++;
                if (quotient > (1UL << 40)) throw new InvalidDataException("音频压缩帧码流损坏");
            }
            ulong remainder = 0;
            if (k > 0 && !ReadBits(k, out remainder)) throw new InvalidDataException("音频压缩帧码流过短");
            if (quotient > (ulong.MaxValue >> k)) throw new InvalidDataException("音频压缩帧码流损坏");
            var u = (quotient << k) | remainder;
            return (long)((u >> 1) ^ (ulong)-(long)(u & 1));
        }
    }
}
