using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using VGAudio.Containers.Hca;
using VGAudio.Formats.Pcm16;
using Xv2CoreLib.ACB;

namespace MajdataSync.Sinmai;

/// <summary>
/// 把任意音频（mp3/wav/ogg 等，通过 NAudio 解码）编码成 CRI HCA，再套用 ACB 模板封装成
/// musicXXXXXX.acb + musicXXXXXX.awb，供 Sinmai 原生播放。
/// </summary>
internal static class SinmaiAudioConverter
{
    private static readonly object TemplateLock = new();
    private static byte[]? _template;

    public static byte[] TemplateBytes(string templatePath)
    {
        lock (TemplateLock)
        {
            return _template ??= File.ReadAllBytes(templatePath);
        }
    }

    public static async Task ConvertToAcbAsync(
        string audioPath,
        string templatePath,
        string acbPath,
        string awbPath,
        float paddingSeconds,
        CancellationToken cancellationToken)
    {
        var samples = await Task.Run(() => DecodeToPcm16(audioPath, paddingSeconds, cancellationToken), cancellationToken);

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pcm = new Pcm16FormatBuilder(samples.Channels, samples.SampleRate).Build();
            var hca = new HcaWriter().GetFile(
                pcm,
                new HcaConfiguration
                {
                    EncryptionKey = new VGAudio.Codecs.CriHca.CriHcaKey(9170825592834449000uL)
                });

            ACB_File acb;
            lock (TemplateLock)
            {
                acb = ACB_File.Load(TemplateBytes(templatePath), null);
            }

            var wrapper = new ACB_Wrapper(acb);
            wrapper.Cues[0].AddTrackToCue(hca, streaming: true, loop: false, EncodeType.HCA);

            var directory = Path.GetDirectoryName(acbPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // ACB_File.Save 以 .acb 为基准，同时写出同名 .acb 与 .awb。
            var stagingBase = Path.Combine(
                Path.GetDirectoryName(acbPath) ?? ".",
                Path.GetFileNameWithoutExtension(acbPath) + ".tmp" + Path.GetFileName(acbPath));
            wrapper.AcbFile.Save(stagingBase);
            var stagingAcb = Path.ChangeExtension(stagingBase, ".acb");
            var stagingAwb = Path.ChangeExtension(stagingBase, ".awb");

            File.Move(stagingAcb, acbPath, overwrite: true);
            if (File.Exists(stagingAwb))
            {
                File.Move(stagingAwb, awbPath, overwrite: true);
            }
        }, cancellationToken);
    }

    private sealed class PcmData
    {
        public short[][] Channels { get; init; } = [];
        public int SampleRate { get; init; }
    }

    private static PcmData DecodeToPcm16(string audioPath, float paddingSeconds, CancellationToken cancellationToken)
    {
        using var reader = new AudioFileReader(audioPath);
        var sampleProvider = reader.ToSampleProvider();
        var channels = reader.WaveFormat.Channels;
        var sampleRate = reader.WaveFormat.SampleRate;

        var interleaved = new List<float>((int)Math.Max(0, reader.Length / 2));
        var buffer = new float[sampleRate * channels];
        int read;
        while ((read = sampleProvider.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++)
            {
                interleaved.Add(buffer[i]);
            }
        }

        var paddingFrames = paddingSeconds > 0
            ? (int)Math.Round(paddingSeconds * sampleRate)
            : 0;
        var frameCount = interleaved.Count / channels + Math.Max(0, paddingFrames);

        var result = new short[channels][];
        for (var c = 0; c < channels; c++)
        {
            result[c] = new short[frameCount];
        }

        for (var frame = 0; frame < frameCount; frame++)
        {
            var sourceFrame = frame - Math.Max(0, paddingFrames);
            for (var c = 0; c < channels; c++)
            {
                float value = 0f;
                if (sourceFrame >= 0)
                {
                    var index = sourceFrame * channels + c;
                    if (index < interleaved.Count)
                    {
                        value = interleaved[index];
                    }
                }

                result[c][frame] = (short)Math.Clamp(value * 32767f, -32768f, 32767f);
            }
        }

        return new PcmData { Channels = result, SampleRate = sampleRate };
    }
}
