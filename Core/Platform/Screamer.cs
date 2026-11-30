using System.IO;
using System.Media;

namespace WinForge.Core.Platform;

/// <summary>
/// Sonido del easter egg: un grito agudo y áspero, generado aquí mismo (onda con vibrato que sube de tono, ruido y saturación).
/// No usa ningún archivo de audio ni descarga nada.
/// </summary>
public static class Screamer
{
    private const int SampleRate = 44100;
    private static SoundPlayer? _player;

    /// <summary>Empieza a sonar (sin bloquear). Si el sonido no se puede reproducir, no pasa nada.</summary>
    public static void Play()
    {
        try
        {
            _player?.Dispose();
            _player = new SoundPlayer(new MemoryStream(BuildWave()));
            _player.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            // Sin dispositivo de audio: el easter egg sale igual, sin sonido.
        }
    }

    private static byte[] BuildWave()
    {
        const double seconds = 1.7;
        var count = (int)(SampleRate * seconds);
        var samples = new short[count];
        var random = new Random(1234);
        double phase1 = 0, phase2 = 0;

        for (var i = 0; i < count; i++)
        {
            var t = i / (double)SampleRate;
            var progress = t / seconds;

            // Tono agudo que sube de ~700 Hz a ~1900 Hz con vibrato rápido y una segunda voz desafinada (suena a grito).
            var vibrato = Math.Sin(2 * Math.PI * 9 * t) * 90 + Math.Sin(2 * Math.PI * 23 * t) * 40;
            var f1 = 700 + 1200 * Math.Min(1, progress * 1.6) + vibrato;
            var f2 = f1 * 1.51 + Math.Sin(2 * Math.PI * 5 * t) * 60;
            phase1 += 2 * Math.PI * f1 / SampleRate;
            phase2 += 2 * Math.PI * f2 / SampleRate;

            // Onda diente de sierra (áspera) + armónico + ruido.
            var saw1 = 2 * (phase1 / (2 * Math.PI) % 1.0) - 1;
            var saw2 = 2 * (phase2 / (2 * Math.PI) % 1.0) - 1;
            var voice = saw1 * 0.55 + saw2 * 0.3 + Math.Sin(phase1 * 3) * 0.2 + (random.NextDouble() * 2 - 1) * 0.28;

            // Entrada brusca, cuerpo fuerte y final cortado (un susto no se desvanece suave).
            var envelope = progress < 0.02 ? progress / 0.02 : progress > 0.93 ? Math.Max(0, (1 - progress) / 0.07) : 1.0;

            // Saturación: la onda se aprieta contra el techo (distorsión de grito) con un tope de volumen razonable.
            var distorted = Math.Tanh(voice * 3.2) * envelope * 0.7;
            samples[i] = (short)(distorted * short.MaxValue);
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var dataBytes = count * 2;
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);          // PCM
        writer.Write((short)1);          // mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);    // bytes por segundo
        writer.Write((short)2);          // bytes por muestra
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);
        foreach (var sample in samples)
            writer.Write(sample);

        writer.Flush();
        return stream.ToArray();
    }
}
