using System.Diagnostics;
using System.Text;
using DubStudio.Core.Interfaces;
using MathNet.Numerics;
using MathNet.Numerics.IntegralTransforms;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DubStudio.Engines.Providers;

public class OnnxVocalSeparator : IAudioSeparator
{
    private const int SampleRate = 44100;
    private const int Nfft = 7680;
    private const int HalfNfft = Nfft / 2;
    private const int HopLength = 1024;
    private const int DimF = 3072;
    private const int DimT = 256;
    private const float Compensate = 1.009f;

    private const int ChunkSize = HopLength * (DimT - 1); // 261,120 samples (~5.92s)
    private const int Trim = 16384;                        // bỏ 0.37s mép mỗi bên
    private const int Fade = 2048;                         // làm mượt 46ms khi nối đoạn
    private const int ValidLen = ChunkSize - 2 * Trim;     // 228,352 samples
    private const int Step = ValidLen - Fade;              // 226,304 samples

    private readonly string _modelsDir;
    private readonly string _ffmpegPath;

    public string ProviderName => "ONNX Tách nhạc nền (Kim_Vocal_2)";

    public OnnxVocalSeparator(string modelsDir, string? ffmpegPath = null)
    {
        _modelsDir = modelsDir;
        _ffmpegPath = ResolveFfmpegPath(ffmpegPath);
    }

    public async Task<SeparatedAudioResult> SeparateAsync(
        string inputAudioPath,
        string outputDir,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var modelPath = VocalSeparatorModelManager.GetModelPath(_modelsDir);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException(
                "Chưa tải mô hình tách nhạc nền Kim_Vocal_2.onnx. Hãy vào Cài đặt AI → tab Mô hình AI để tải.");

        Directory.CreateDirectory(outputDir);
        var temp44kWav = Path.Combine(outputDir, "_sep_input_44k.wav");
        var vocalsPath = Path.Combine(outputDir, "vocals.wav");
        var bgmPath = Path.Combine(outputDir, "bgm.wav");

        progress?.Report("Đang chuẩn hóa âm thanh 44.1 kHz Stereo để tách nhạc nền...");
        await ConvertTo44kStereoWavAsync(inputAudioPath, temp44kWav, ct);

        try
        {
            await Task.Run(() => RunOnnxSeparation(modelPath, temp44kWav, vocalsPath, bgmPath, progress, ct), ct);
        }
        finally
        {
            if (File.Exists(temp44kWav))
                File.Delete(temp44kWav);
        }

        // Lưu ý: kiểm tra đúng thứ tự tham số (VocalsPath, BgmPath) của record SeparatedAudioResult trong IAudioSeparator.cs
        return new SeparatedAudioResult(vocalsPath, bgmPath);
    }

    private static void RunOnnxSeparation(
        string modelPath,
        string input44kWav,
        string vocalsPath,
        string bgmPath,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var (origL, origR) = ReadStereo16BitWav(input44kWav);
        int totalSamples = origL.Length;
        if (totalSamples == 0)
            throw new InvalidOperationException("Tệp âm thanh đầu vào rỗng.");

        var hann = BuildPeriodicHannWindow(Nfft);

        using var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8)
        };
        using var session = new InferenceSession(modelPath, opts);
        var inputName = session.InputMetadata.Keys.First();

        var vocalsAccL = new float[totalSamples];
        var vocalsAccR = new float[totalSamples];
        var weightAcc = new float[totalSamples];

        var chunkL = new float[ChunkSize];
        var chunkR = new float[ChunkSize];
        var inputData = new float[4 * DimF * DimT];
        var fftBuf = new Complex32[Nfft];
        var padded = new float[ChunkSize + Nfft];
        var istftOut = new float[ChunkSize + Nfft];
        var istftWin = new float[ChunkSize + Nfft];
        var outVocL = new float[ChunkSize];
        var outVocR = new float[ChunkSize];

        int totalChunks = Math.Max(1, (int)Math.Ceiling(Math.Max(1, totalSamples - Fade) / (double)Step));

        for (int c = 0; c < totalChunks; c++)
        {
            ct.ThrowIfCancellationRequested();
            int outStart = c * Step;
            if (outStart >= totalSamples) break;

            progress?.Report($"Đang tách nhạc nền ONNX: đoạn {c + 1}/{totalChunks} ({(c + 1) * 100 / totalChunks}%)...");

            // 1. Trích đoạn đầu vào kèm biên đệm Trim mỗi bên
            for (int i = 0; i < ChunkSize; i++)
            {
                int idx = outStart - Trim + i;
                if ((uint)idx < (uint)totalSamples)
                {
                    chunkL[i] = origL[idx];
                    chunkR[i] = origR[idx];
                }
                else
                {
                    chunkL[i] = 0f;
                    chunkR[i] = 0f;
                }
            }

            // 2. STFT cho kênh Trái (channel 0,1) và Phải (channel 2,3)
            ComputeStftChannel(chunkL, hann, padded, fftBuf, inputData, realCh: 0, imagCh: 1);
            ComputeStftChannel(chunkR, hann, padded, fftBuf, inputData, realCh: 2, imagCh: 3);

            // 3. Chạy mô hình Kim_Vocal_2.onnx
            var tensor = new DenseTensor<float>(inputData, new[] { 1, 4, DimF, DimT });
            using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
            var outTensor = results.First().AsTensor<float>();

            // 4. iSTFT tái tạo tín hiệu giọng nói (Vocals)
            ComputeIstftChannel(outTensor, hann, fftBuf, istftOut, istftWin, outVocL, realCh: 0, imagCh: 1);
            ComputeIstftChannel(outTensor, hann, fftBuf, istftOut, istftWin, outVocR, realCh: 2, imagCh: 3);

            // 5. Overlap-Add có làm mượt biên
            bool hasPrev = c > 0;
            bool hasNext = outStart + ValidLen < totalSamples;
            for (int k = 0; k < ValidLen; k++)
            {
                int outIdx = outStart + k;
                if (outIdx >= totalSamples) break;

                float w = 1f;
                if (hasPrev && k < Fade)
                    w = (float)k / Fade;
                else if (hasNext && k >= ValidLen - Fade)
                    w = (float)(ValidLen - 1 - k) / Fade;

                vocalsAccL[outIdx] += outVocL[Trim + k] * Compensate * w;
                vocalsAccR[outIdx] += outVocR[Trim + k] * Compensate * w;
                weightAcc[outIdx] += w;
            }
        }

        // 6. Tách thành 2 luồng hoàn chỉnh: Vocals và BGM (Gốc - Vocals)
        var finalVocL = new float[totalSamples];
        var finalVocR = new float[totalSamples];
        var finalBgmL = new float[totalSamples];
        var finalBgmR = new float[totalSamples];

        for (int i = 0; i < totalSamples; i++)
        {
            float w = weightAcc[i] > 1e-6f ? 1f / weightAcc[i] : 0f;
            float vl = Math.Clamp(vocalsAccL[i] * w, -1f, 1f);
            float vr = Math.Clamp(vocalsAccR[i] * w, -1f, 1f);

            finalVocL[i] = vl;
            finalVocR[i] = vr;
            finalBgmL[i] = Math.Clamp(origL[i] - vl, -1f, 1f);
            finalBgmR[i] = Math.Clamp(origR[i] - vr, -1f, 1f);
        }

        WriteStereo16BitWav(vocalsPath, finalVocL, finalVocR);
        WriteStereo16BitWav(bgmPath, finalBgmL, finalBgmR);
        progress?.Report("Tách nhạc nền hoàn tất (đã giữ nguyên nhạc & hiệu ứng SFX).");
    }

    private static void ComputeStftChannel(
        float[] signal,
        float[] window,
        float[] padded,
        Complex32[] fftBuf,
        float[] tensorOut,
        int realCh,
        int imagCh)
    {
        Array.Clear(padded, 0, padded.Length);
        Array.Copy(signal, 0, padded, HalfNfft, ChunkSize);

        // Reflect padding ở 2 đầu cho khớp hành vi mặc định center=True của PyTorch
        for (int i = 0; i < HalfNfft; i++)
        {
            padded[HalfNfft - 1 - i] = signal[Math.Min(i + 1, ChunkSize - 1)];
            padded[HalfNfft + ChunkSize + i] = signal[Math.Max(0, ChunkSize - 2 - i)];
        }

        int realBase = realCh * DimF * DimT;
        int imagBase = imagCh * DimF * DimT;

        for (int t = 0; t < DimT; t++)
        {
            int offset = t * HopLength;
            for (int n = 0; n < Nfft; n++)
                fftBuf[n] = new Complex32(padded[offset + n] * window[n], 0f);

            Fourier.Forward(fftBuf, FourierOptions.Matlab);

            for (int f = 0; f < DimF; f++)
            {
                int idx = f * DimT + t;
                tensorOut[realBase + idx] = fftBuf[f].Real;
                tensorOut[imagBase + idx] = fftBuf[f].Imaginary;
            }
        }
    }

    private static void ComputeIstftChannel(
        Tensor<float> spec,
        float[] window,
        Complex32[] fftBuf,
        float[] outBuf,
        float[] winSum,
        float[] dest,
        int realCh,
        int imagCh)
    {
        Array.Clear(outBuf, 0, outBuf.Length);
        Array.Clear(winSum, 0, winSum.Length);

        for (int t = 0; t < DimT; t++)
        {
            Array.Clear(fftBuf, 0, Nfft);
            fftBuf[0] = new Complex32(spec[0, realCh, 0, t], 0f);

            for (int f = 1; f < DimF; f++)
            {
                float re = spec[0, realCh, f, t];
                float im = spec[0, imagCh, f, t];
                fftBuf[f] = new Complex32(re, im);
                fftBuf[Nfft - f] = new Complex32(re, -im); // đối xứng liên hợp cho tín hiệu thực
            }

            Fourier.Inverse(fftBuf, FourierOptions.Matlab);

            int offset = t * HopLength;
            for (int n = 0; n < Nfft; n++)
            {
                float w = window[n];
                outBuf[offset + n] += fftBuf[n].Real * w;
                winSum[offset + n] += w * w;
            }
        }

        for (int i = 0; i < ChunkSize; i++)
        {
            int p = HalfNfft + i;
            dest[i] = winSum[p] > 1e-8f ? outBuf[p] / winSum[p] : 0f;
        }
    }

    private static float[] BuildPeriodicHannWindow(int size)
    {
        var w = new float[size];
        for (int n = 0; n < size; n++)
            w[n] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * n / size));
        return w;
    }

    private async Task ConvertTo44kStereoWavAsync(string inputPath, string outputWav, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("44100");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("pcm_s16le");
        psi.ArgumentList.Add(outputWav);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var err = await errTask;

        if (proc.ExitCode != 0 || !File.Exists(outputWav))
            throw new InvalidOperationException($"FFmpeg không chuyển đổi được âm thanh 44.1 kHz để tách nhạc nền:\n{err}");
    }

    private static (float[] Left, float[] Right) ReadStereo16BitWav(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);

        fs.Seek(12, SeekOrigin.Begin); // bỏ qua "RIFF", size, "WAVE"
        while (fs.Position < fs.Length - 8)
        {
            var chunkId = new string(br.ReadChars(4));
            int chunkSize = br.ReadInt32();
            if (chunkId == "data")
            {
                int samplePairs = chunkSize / 4;
                var left = new float[samplePairs];
                var right = new float[samplePairs];
                var raw = br.ReadBytes(samplePairs * 4);

                for (int i = 0; i < samplePairs; i++)
                {
                    int b = i * 4;
                    short sL = (short)(raw[b] | (raw[b + 1] << 8));
                    short sR = (short)(raw[b + 2] | (raw[b + 3] << 8));
                    left[i] = sL / 32768f;
                    right[i] = sR / 32768f;
                }
                return (left, right);
            }

            fs.Seek(chunkSize + (chunkSize & 1), SeekOrigin.Current);
        }

        throw new InvalidDataException("Không tìm thấy khối dữ liệu PCM trong file WAV.");
    }

    private static void WriteStereo16BitWav(string path, float[] left, float[] right)
    {
        int n = left.Length;
        int dataBytes = n * 4;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)2); // Stereo
        bw.Write(SampleRate);
        bw.Write(SampleRate * 4);
        bw.Write((short)4);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);

        var buf = new byte[dataBytes];
        for (int i = 0; i < n; i++)
        {
            short sL = (short)Math.Clamp((int)MathF.Round(left[i] * 32767f), short.MinValue, short.MaxValue);
            short sR = (short)Math.Clamp((int)MathF.Round(right[i] * 32767f), short.MinValue, short.MaxValue);
            int b = i * 4;
            buf[b] = (byte)(sL & 0xFF);
            buf[b + 1] = (byte)((sL >> 8) & 0xFF);
            buf[b + 2] = (byte)(sR & 0xFF);
            buf[b + 3] = (byte)((sR >> 8) & 0xFF);
        }
        bw.Write(buf);
    }

    private static string ResolveFfmpegPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;

        var localData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DubStudio", "ffmpeg", "bin", "ffmpeg.exe");
        if (File.Exists(localData)) return localData;

        return "ffmpeg";
    }
}