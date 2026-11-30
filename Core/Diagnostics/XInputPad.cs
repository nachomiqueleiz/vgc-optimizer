using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinForge.Core.Diagnostics;

/// <summary>Estado de un mando Xbox (XInput): botones, gatillos y sticks (−1 a 1), y un contador que sube con cada informe nuevo del mando.</summary>
public sealed record PadState(bool Connected, uint Packet, ushort Buttons, double LeftX, double LeftY, double RightX, double RightY, double LeftTrigger, double RightTrigger);

/// <summary>Lectura de mandos con XInput (los de Xbox y los que Steam o el driver convierten a Xbox). Solo lee; no cambia nada del mando.</summary>
public static class XInputPad
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Gamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct State
    {
        public uint PacketNumber;
        public Gamepad Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState(int user, out State state);

    public static readonly (ushort Mask, string Name)[] ButtonNames =
    {
        (0x0001, "↑"), (0x0002, "↓"), (0x0004, "←"), (0x0008, "→"), (0x0010, "Start"), (0x0020, "Back"), (0x0040, "L3"), (0x0080, "R3"),
        (0x0100, "LB"), (0x0200, "RB"), (0x1000, "A"), (0x2000, "B"), (0x4000, "X"), (0x8000, "Y"),
    };

    public static PadState Read(int slot)
    {
        try
        {
            if (XInputGetState(slot, out var state) != 0)
                return new PadState(false, 0, 0, 0, 0, 0, 0, 0, 0);

            var g = state.Gamepad;
            return new PadState(true, state.PacketNumber, g.Buttons, g.ThumbLX / 32768.0, g.ThumbLY / 32768.0, g.ThumbRX / 32768.0, g.ThumbRY / 32768.0,
                g.LeftTrigger / 255.0, g.RightTrigger / 255.0);
        }
        catch (DllNotFoundException)
        {
            return new PadState(false, 0, 0, 0, 0, 0, 0, 0, 0);
        }
    }

    /// <summary>Primer mando conectado (0-3), o -1.</summary>
    public static int FirstConnected()
    {
        for (var i = 0; i < 4; i++)
        {
            if (Read(i).Connected)
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Cuántos informes distintos por segundo entrega el mando (el «Hz de sondeo» que se puede medir con XInput): se lee a toda velocidad
    /// durante <paramref name="milliseconds"/> y se cuentan los cambios del contador de paquetes. Hay que mover algo (un stick) durante la prueba.
    /// </summary>
    public static async Task<double> MeasurePollingHzAsync(int slot, int milliseconds, CancellationToken ct) =>
        await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var last = Read(slot).Packet;
            var changes = 0;
            while (sw.ElapsedMilliseconds < milliseconds)
            {
                ct.ThrowIfCancellationRequested();
                var packet = Read(slot).Packet;
                if (packet != last)
                {
                    changes++;
                    last = packet;
                }
            }

            return changes / sw.Elapsed.TotalSeconds;
        }, ct);

    /// <summary>
    /// Deriva de los sticks: con las manos fuera del mando, mide cuánto se mueven solos durante unos segundos y sugiere la zona muerta (en %)
    /// que hay que poner en el juego para que no se mueva la cámara sola.
    /// </summary>
    public static async Task<(double Left, double Right)> MeasureDriftAsync(int slot, int milliseconds, CancellationToken ct) =>
        await Task.Run(() =>
        {
            double left = 0, right = 0;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < milliseconds)
            {
                ct.ThrowIfCancellationRequested();
                var s = Read(slot);
                left = Math.Max(left, Math.Sqrt(s.LeftX * s.LeftX + s.LeftY * s.LeftY));
                right = Math.Max(right, Math.Sqrt(s.RightX * s.RightX + s.RightY * s.RightY));
                Thread.Sleep(2);
            }

            return (left, right);
        }, ct);
}
