using System.IO;
using System.Runtime.InteropServices;

namespace WinForge.Core.Display;

/// <summary>Una pantalla con el valor REAL que el controlador de la gráfica informa (en su escala propia).</summary>
/// <param name="Key">Identificador estable de la pantalla (nombre + posición).</param>
/// <param name="Default">El valor "normal" del controlador (100 en AMD, 0 en NVIDIA).</param>
public sealed record VibranceDisplay(string Key, string Name, int Min, int Max, int Default, int Current);

/// <summary>Acceso al control de saturación/vibrance de una marca de gráfica. Todas las lecturas salen del controlador, no de variables.</summary>
public interface IVibranceProvider : IDisposable
{
    string Name { get; }

    /// <summary>Lee todas las pantallas (vacío si no hay ninguna compatible).</summary>
    IReadOnlyList<VibranceDisplay> Read();

    /// <summary>Cambia el valor nativo de una pantalla. true si el controlador lo aceptó.</summary>
    bool Set(string key, int nativeValue);
}

/// <summary>
/// AMD Radeon mediante ADLX (la librería actual de AMD, amdadlx64.dll, incluida con el controlador): es el mismo ajuste
/// "Saturación" del panel de Radeon Software. La API antigua (ADL) ya no permite cambiarlo en las Radeon actuales.
/// Los índices de los métodos salen de las cabeceras oficiales de AMD (GPUOpen ADLX).
/// </summary>
public sealed unsafe class AmdAdlxProvider : IVibranceProvider
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);

    [StructLayout(LayoutKind.Sequential)]
    private struct IntRange
    {
        public int Min;
        public int Max;
        public int Step;
    }

    // ADLX solo admite una inicialización por proceso: todas las instancias comparten la misma conexión y la última la cierra.
    private static readonly object Shared = new();
    private static IntPtr _sharedDll;
    private static IntPtr _sharedSystem;
    private static delegate* unmanaged[Cdecl]<int> _sharedTerminate;
    private static int _sharedUsers;

    private IntPtr _system;
    private bool _disposed;

    public string Name => "AMD Radeon (ADLX)";

    // Llama al método n de la tabla de métodos de un objeto de ADLX (el primer campo del objeto apunta a ella).
    private static IntPtr Slot(IntPtr obj, int index) => ((IntPtr*)*(IntPtr*)obj)[index];

    private static long Release(IntPtr obj) => obj == IntPtr.Zero ? 0 : ((delegate* unmanaged[Stdcall]<IntPtr, long>)Slot(obj, 1))(obj);

    /// <summary>true si hay una Radeon con ADLX utilizable.</summary>
    public static AmdAdlxProvider? TryCreate()
    {
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "amdadlx64.dll")))
            return null;

        var provider = new AmdAdlxProvider();
        return provider.Initialize() ? provider : null;
    }

    private bool Initialize()
    {
        try
        {
            lock (Shared)
            {
                if (_sharedSystem == IntPtr.Zero)
                {
                    var dll = LoadLibraryW("amdadlx64.dll");
                    if (dll == IntPtr.Zero)
                        return false;

                    var queryFull = (delegate* unmanaged[Cdecl]<ulong*, int>)GetProcAddress(dll, "ADLXQueryFullVersion");
                    var init = (delegate* unmanaged[Cdecl]<ulong, IntPtr*, int>)GetProcAddress(dll, "ADLXInitialize");
                    var terminate = (delegate* unmanaged[Cdecl]<int>)GetProcAddress(dll, "ADLXTerminate");
                    if (queryFull == null || init == null)
                    {
                        FreeLibrary(dll);
                        return false;
                    }

                    // Se inicia con la versión que el propio controlador informa (así funciona con cualquier versión de Radeon Software).
                    ulong version = 0;
                    IntPtr system = IntPtr.Zero;
                    if (queryFull(&version) != 0 || init(version, &system) != 0 || system == IntPtr.Zero)
                    {
                        FreeLibrary(dll);
                        return false;
                    }

                    _sharedDll = dll;
                    _sharedSystem = system;
                    _sharedTerminate = terminate;
                }

                _sharedUsers++;
                _system = _sharedSystem;
            }

            if (Read().Count > 0)
                return true;

            Dispose();
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>Recorre las pantallas de ADLX y llama a <paramref name="action"/> con su interfaz de color personalizado.</summary>
    private void ForEachDisplay(Action<int, string, IntPtr> action)
    {
        if (_system == IntPtr.Zero)
            return;

        IntPtr services = IntPtr.Zero, list = IntPtr.Zero;
        try
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(_system, 3))(_system, &services) != 0 || services == IntPtr.Zero)   // GetDisplaysServices
                return;

            uint count = 0;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(services, 3))(services, &count) != 0 || count == 0)                    // GetNumberOfDisplays
                return;

            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(services, 4))(services, &list) != 0 || list == IntPtr.Zero)           // GetDisplays
                return;

            for (uint i = 0; i < count; i++)
            {
                IntPtr display = IntPtr.Zero, color = IntPtr.Zero;
                try
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(list, 11))(list, i, &display) != 0 || display == IntPtr.Zero)   // At_DisplayList
                        continue;

                    byte* namePtr = null;
                    ((delegate* unmanaged[Stdcall]<IntPtr, byte**, int>)Slot(display, 6))(display, &namePtr);                                      // Name
                    var name = namePtr == null ? $"Display {i + 1}" : Marshal.PtrToStringAnsi((IntPtr)namePtr) ?? $"Display {i + 1}";

                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(services, 16))(services, display, &color) != 0 || color == IntPtr.Zero)   // GetCustomColor
                        continue;

                    byte supported = 0;
                    ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(color, 7))(color, &supported);                                         // IsSaturationSupported
                    if (supported == 0)
                        continue;

                    action((int)i, name, color);
                }
                finally
                {
                    Release(color);
                    Release(display);
                }
            }
        }
        finally
        {
            Release(list);
            Release(services);
        }
    }

    public IReadOnlyList<VibranceDisplay> Read()
    {
        var result = new List<VibranceDisplay>();
        ForEachDisplay((index, name, color) =>
        {
            IntRange range = default;
            int current = 0;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntRange*, int>)Slot(color, 8))(color, &range) != 0)    // GetSaturationRange
                return;

            if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(color, 9))(color, &current) != 0)       // GetSaturation
                return;

            // El valor "normal" de Radeon Software es el centro del rango (100 de 0-200).
            result.Add(new VibranceDisplay($"{index}:{name}", name, range.Min, range.Max, (range.Min + range.Max) / 2, current));
        });

        return result;
    }

    public bool Set(string key, int nativeValue)
    {
        var ok = false;
        ForEachDisplay((index, name, color) =>
        {
            if ($"{index}:{name}" == key)
                ok = ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(color, 10))(color, nativeValue) == 0;   // SetSaturation
        });

        return ok;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _system = IntPtr.Zero;

        try
        {
            lock (Shared)
            {
                if (_sharedUsers > 0 && --_sharedUsers == 0 && _sharedSystem != IntPtr.Zero)
                {
                    // IADLXSystem no tiene Release (no hereda de IADLXInterface): la última instancia termina ADLX directamente.
                    _sharedSystem = IntPtr.Zero;
                    if (_sharedTerminate != null)
                        _sharedTerminate();

                    _sharedTerminate = null;
                    _sharedDll = IntPtr.Zero;
                }
            }
        }
        catch (Exception ex) when (ex is AccessViolationException or SEHException)
        {
            // La librería ya estaba descargada.
        }
    }
}

/// <summary>
/// NVIDIA mediante NvAPI (nvapi64.dll, incluida con el controlador): "Vibrance digital" del Panel de control de NVIDIA.
/// Las funciones se piden por su identificador a nvapi_QueryInterface, como hace el propio SDK.
/// </summary>
public sealed unsafe class NvidiaNvApiProvider : IVibranceProvider
{
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    private const uint IdInitialize = 0x0150E828;
    private const uint IdUnload = 0xD22BDD7E;
    private const uint IdEnumDisplayHandle = 0x9ABDD40D;
    private const uint IdGetAssociatedDisplayName = 0x22A78B05;
    private const uint IdGetDvcInfoEx = 0x0E45002D;
    private const uint IdSetDvcLevelEx = 0x4A82C2B1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DvcInfoEx
    {
        public uint Version;
        public int CurrentLevel;
        public int MinLevel;
        public int MaxLevel;
        public int DefaultLevel;
    }

    private static readonly uint DvcInfoExVersion = (uint)(sizeof(DvcInfoEx) | (1 << 16));

    private delegate* unmanaged[Cdecl]<int> _unload;
    private delegate* unmanaged[Cdecl]<uint, IntPtr*, int> _enum;
    private delegate* unmanaged[Cdecl]<IntPtr, byte*, int> _displayName;
    private delegate* unmanaged[Cdecl]<IntPtr, uint, DvcInfoEx*, int> _getDvc;
    private delegate* unmanaged[Cdecl]<IntPtr, uint, DvcInfoEx*, int> _setDvc;

    public string Name => "NVIDIA (NvAPI)";

    public static NvidiaNvApiProvider? TryCreate()
    {
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll")))
            return null;

        var provider = new NvidiaNvApiProvider();
        return provider.Initialize() ? provider : null;
    }

    private bool Initialize()
    {
        try
        {
            var init = (delegate* unmanaged[Cdecl]<int>)QueryInterface(IdInitialize);
            _unload = (delegate* unmanaged[Cdecl]<int>)QueryInterface(IdUnload);
            _enum = (delegate* unmanaged[Cdecl]<uint, IntPtr*, int>)QueryInterface(IdEnumDisplayHandle);
            _displayName = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int>)QueryInterface(IdGetAssociatedDisplayName);
            _getDvc = (delegate* unmanaged[Cdecl]<IntPtr, uint, DvcInfoEx*, int>)QueryInterface(IdGetDvcInfoEx);
            _setDvc = (delegate* unmanaged[Cdecl]<IntPtr, uint, DvcInfoEx*, int>)QueryInterface(IdSetDvcLevelEx);

            if (init == null || _enum == null || _getDvc == null || _setDvc == null)
                return false;

            return init() == 0 && Read().Count > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    private List<(IntPtr Handle, string Name)> Handles()
    {
        var handles = new List<(IntPtr, string)>();
        for (uint i = 0; i < 16; i++)
        {
            IntPtr handle = IntPtr.Zero;
            if (_enum(i, &handle) != 0 || handle == IntPtr.Zero)
                break;

            var name = $"Display {i + 1}";
            if (_displayName != null)
            {
                var buffer = stackalloc byte[64];
                if (_displayName(handle, buffer) == 0)
                    name = Marshal.PtrToStringAnsi((IntPtr)buffer) ?? name;
            }

            handles.Add((handle, name));
        }

        return handles;
    }

    public IReadOnlyList<VibranceDisplay> Read()
    {
        var result = new List<VibranceDisplay>();
        var index = 0;
        foreach (var (handle, name) in Handles())
        {
            var info = new DvcInfoEx { Version = DvcInfoExVersion };
            if (_getDvc(handle, 0, &info) == 0)
                result.Add(new VibranceDisplay($"{index}:{name}", name, info.MinLevel, info.MaxLevel, info.DefaultLevel, info.CurrentLevel));

            index++;
        }

        return result;
    }

    public bool Set(string key, int nativeValue)
    {
        var index = 0;
        foreach (var (handle, name) in Handles())
        {
            if ($"{index}:{name}" == key)
            {
                var info = new DvcInfoEx { Version = DvcInfoExVersion, CurrentLevel = nativeValue };
                return _setDvc(handle, 0, &info) == 0;
            }

            index++;
        }

        return false;
    }

    public void Dispose()
    {
        try
        {
            if (_unload != null)
                _unload();
        }
        catch (Exception ex) when (ex is AccessViolationException or SEHException)
        {
            // Ya estaba descargada.
        }
    }
}
