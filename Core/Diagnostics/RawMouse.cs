using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinForge.Core.Diagnostics;

/// <summary>
/// Mide la frecuencia de sondeo REAL del ratón (Hz): se registra para recibir los mensajes de entrada en bruto (WM_INPUT) de la ventana y se
/// calcula el tiempo entre un informe y el siguiente mientras se mueve el ratón. Solo lee; no instala nada.
/// </summary>
public sealed class RawMouse : IDisposable
{
    private const int WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint RidevInputSink = 0x00000100;
    private const uint RidevRemove = 0x00000001;
    private const uint RimTypeMouse = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawMouseData
    {
        public ushort Flags;
        public ushort ButtonFlags;
        public ushort ButtonData;
        public uint RawButtons;
        public int LastX;
        public int LastY;
        public uint ExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    private readonly IntPtr _hwnd;
    private readonly List<double> _intervals = new();
    private long _lastTick;
    private bool _registered;

    public RawMouse(IntPtr hwnd) => _hwnd = hwnd;

    public bool Start()
    {
        var device = new RawInputDevice { UsagePage = 0x01, Usage = 0x02, Flags = RidevInputSink, Target = _hwnd };
        _registered = RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawInputDevice>());
        return _registered;
    }

    public void Stop()
    {
        if (!_registered)
            return;

        var device = new RawInputDevice { UsagePage = 0x01, Usage = 0x02, Flags = RidevRemove, Target = IntPtr.Zero };
        RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawInputDevice>());
        _registered = false;
    }

    public void Reset()
    {
        lock (_intervals)
            _intervals.Clear();

        _lastTick = 0;
    }

    /// <summary>Se llama desde el gancho de la ventana (HwndSource.AddHook) con cada mensaje.</summary>
    public void OnMessage(int message, IntPtr lParam)
    {
        if (message != WmInput || !_registered)
            return;

        uint size = 0;
        var headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        GetRawInputData(lParam, RidInput, IntPtr.Zero, ref size, headerSize);
        if (size == 0)
            return;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(lParam, RidInput, buffer, ref size, headerSize) != size)
                return;

            var header = Marshal.PtrToStructure<RawInputHeader>(buffer);
            if (header.Type != RimTypeMouse)
                return;

            var data = Marshal.PtrToStructure<RawMouseData>(buffer + (int)headerSize);
            if (data.LastX == 0 && data.LastY == 0)
                return; // clics y rueda: solo cuentan los informes con movimiento

            var now = Stopwatch.GetTimestamp();
            if (_lastTick != 0)
            {
                var ms = (now - _lastTick) * 1000.0 / Stopwatch.Frequency;

                // Pausas largas (se paró el ratón) no son periodo de sondeo.
                if (ms is > 0.05 and < 50)
                {
                    lock (_intervals)
                        _intervals.Add(ms);
                }
            }

            _lastTick = now;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Hz medios y mínimos de los últimos informes; null si aún no hay datos suficientes.</summary>
    public (double Average, double Peak, int Samples)? Snapshot()
    {
        lock (_intervals)
        {
            if (_intervals.Count < 20)
                return null;

            // Se descartan los mayores (arranques y frenadas) y se toma la mediana: el sondeo real es el periodo típico.
            var sorted = _intervals.OrderBy(v => v).ToList();
            var median = sorted[sorted.Count / 2];
            var best = sorted[(int)(sorted.Count * 0.05)];
            return (1000.0 / median, 1000.0 / Math.Max(best, 0.05), _intervals.Count);
        }
    }

    public void Dispose() => Stop();
}
