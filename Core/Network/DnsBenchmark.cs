using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WinForge.Core.Common;

namespace WinForge.Core.Network;

/// <param name="V6">Direcciones IPv6 del mismo servicio. Si el equipo tiene IPv6, Windows consulta primero el DNS IPv6 (el del router): hay que cambiar también esos o el cambio no sirve de nada.</param>
public sealed record DnsServer(string Name, string[] Addresses, string[]? V6 = null)
{
    /// <summary>IPv4 + IPv6 juntas, como se aplican al adaptador.</summary>
    public string[] AllAddresses => Addresses.Concat(V6 ?? Array.Empty<string>()).ToArray();
}

/// <summary>
/// Resultado de un servidor DNS. "Cacheado" = respuesta de dominios populares ya consultados (lo que ves a diario);
/// "Sin caché" = dominios que el servidor tiene que resolver desde cero (mide su conexión con el resto de Internet).
/// </summary>
public sealed record DnsResult(DnsServer Server, double CachedMs, double UncachedMs, int Failures, int Queries)
{
    public bool Reachable => Failures < Queries;
    public double ScoreMs => (CachedMs + UncachedMs) / 2.0;
}

/// <summary>Un adaptador de red físico activo y sus DNS actuales.</summary>
/// <param name="IsStatic">DNS IPv4 fijos (no automáticos). <paramref name="Addresses"/> son los IPv4; los IPv6 van aparte.</param>
public sealed record AdapterDns(int Index, string Alias, bool IsStatic, string[] Addresses, bool IsStatic6 = false, string[]? Addresses6 = null, bool HasGlobalIpv6 = false)
{
    public string[] V6 => Addresses6 ?? Array.Empty<string>();
}

public static class DnsBenchmark
{
    /// <summary>AdGuard DNS (modo por defecto): bloquea anuncios, rastreadores y dominios maliciosos a nivel de DNS.</summary>
    public static readonly DnsServer AdGuard = new("AdGuard", new[] { "94.140.14.14", "94.140.15.15" }, new[] { "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff" });

    public static readonly DnsServer[] Known =
    {
        new("Cloudflare", new[] { "1.1.1.1", "1.0.0.1" }, new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" }),
        new("Google", new[] { "8.8.8.8", "8.8.4.4" }, new[] { "2001:4860:4860::8888", "2001:4860:4860::8844" }),
        new("Quad9", new[] { "9.9.9.9", "149.112.112.112" }, new[] { "2620:fe::fe", "2620:fe::9" }),
        new("OpenDNS", new[] { "208.67.222.222", "208.67.220.220" }, new[] { "2620:119:35::35", "2620:119:53::53" }),
        AdGuard,
    };

    private static readonly string[] Domains =
    {
        "google.com", "youtube.com", "microsoft.com", "amazon.com", "wikipedia.org",
        "steampowered.com", "epicgames.com", "twitch.tv", "discord.com", "github.com",
    };

    private const int TimeoutMs = 2000;

    // -------------------------------------------------------------- medición

    public static async Task<DnsResult> TestAsync(DnsServer server, CancellationToken ct)
    {
        var address = IPAddress.Parse(server.Addresses[0]);
        var failures = 0;
        var queries = 0;

        // Calentamiento: la primera pasada hace que el servidor guarde los dominios en su caché.
        foreach (var domain in Domains)
            await QueryAsync(address, domain, ct);

        var cached = new List<double>();
        foreach (var domain in Domains)
        {
            queries++;
            var ms = await QueryAsync(address, domain, ct);
            if (ms is null) failures++; else cached.Add(ms.Value);
        }

        var uncached = new List<double>();
        foreach (var domain in Domains)
        {
            queries++;
            // Un subdominio aleatorio nunca está en caché: obliga al servidor a consultar a los servidores autoritativos.
            var ms = await QueryAsync(address, $"{Guid.NewGuid():N}.{domain}", ct);
            if (ms is null) failures++; else uncached.Add(ms.Value);
        }

        return new DnsResult(server,
            cached.Count > 0 ? Median(cached) : double.PositiveInfinity,
            uncached.Count > 0 ? Median(uncached) : double.PositiveInfinity,
            failures, queries);
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        return values.Count % 2 == 1 ? values[values.Count / 2] : (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2;
    }

    /// <summary>Envía una consulta DNS real por UDP y devuelve los ms hasta la respuesta (null si no responde).</summary>
    private static async Task<double?> QueryAsync(IPAddress server, string domain, CancellationToken ct)
    {
        try
        {
            var id = (ushort)Random.Shared.Next(ushort.MaxValue);
            var packet = BuildQuery(id, domain);

            using var client = new UdpClient(server.AddressFamily);
            client.Connect(server, 53);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeoutMs);

            var stopwatch = Stopwatch.StartNew();
            await client.SendAsync(packet, timeout.Token);
            var reply = await client.ReceiveAsync(timeout.Token);
            stopwatch.Stop();

            var data = reply.Buffer;
            if (data.Length < 12 || ((data[0] << 8) | data[1]) != id)
                return null;

            return stopwatch.Elapsed.TotalMilliseconds;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // tiempo de espera agotado
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static byte[] BuildQuery(ushort id, string domain)
    {
        var bytes = new List<byte>
        {
            (byte)(id >> 8), (byte)id,   // identificador
            0x01, 0x00,                  // flags: consulta estándar con recursión
            0x00, 0x01,                  // 1 pregunta
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        };

        foreach (var label in domain.Split('.'))
        {
            var encoded = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)encoded.Length);
            bytes.AddRange(encoded);
        }

        bytes.Add(0);
        bytes.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x01 }); // tipo A, clase IN
        return bytes.ToArray();
    }

    // --------------------------------------------------- DNS de los adaptadores

    private const string ReadScript = """
        $items = @(Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and $_.HardwareInterface } | ForEach-Object {
            $guid = $_.InterfaceGuid
            $ns4 = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\$guid" -ErrorAction SilentlyContinue).NameServer
            $ns6 = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\$guid" -ErrorAction SilentlyContinue).NameServer
            $dns4 = @((Get-DnsClientServerAddress -InterfaceIndex $_.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).ServerAddresses)
            $dns6 = @((Get-DnsClientServerAddress -InterfaceIndex $_.ifIndex -AddressFamily IPv6 -ErrorAction SilentlyContinue).ServerAddresses)
            # IPv6 de verdad = una dirección pública (no fe80 ni fc/fd) y salida por defecto por este adaptador.
            $global6 = @(Get-NetIPAddress -InterfaceIndex $_.ifIndex -AddressFamily IPv6 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notmatch '^(fe80|fc|fd)' }).Count -gt 0 -and
                       @(Get-NetRoute -InterfaceIndex $_.ifIndex -DestinationPrefix '::/0' -ErrorAction SilentlyContinue).Count -gt 0
            [pscustomobject]@{ Index = [int]$_.ifIndex; Alias = [string]$_.Name; Static = [bool]$ns4; Addresses = $dns4; Static6 = [bool]$ns6; Addresses6 = $dns6; Global6 = [bool]$global6 }
        })
        if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress -Depth 3 }
        """;

    private static string[] Strings(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(a => a.GetString() ?? string.Empty).Where(a => a.Length > 0).ToArray()
            : Array.Empty<string>();
    }

    public static List<AdapterDns> ReadAdapters()
    {
        var output = RunPs(ReadScript);
        var adapters = new List<AdapterDns>();

        using var document = JsonDocument.Parse(output);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var static6 = item.TryGetProperty("Static6", out var s6) && s6.ValueKind == JsonValueKind.True;
            var global6 = item.TryGetProperty("Global6", out var g6) && g6.ValueKind == JsonValueKind.True;

            adapters.Add(new AdapterDns(item.GetProperty("Index").GetInt32(), item.GetProperty("Alias").GetString() ?? string.Empty,
                item.GetProperty("Static").GetBoolean(), Strings(item, "Addresses"), static6, Strings(item, "Addresses6"), global6));
        }

        return adapters;
    }

    private const string StoreKey = "DnsOriginal";

    /// <summary>Aplica los DNS a todos los adaptadores activos. Guarda los originales la primera vez para poder restaurarlos.</summary>
    public static void Apply(DnsServer server)
    {
        var adapters = ReadAdapters();
        if (adapters.Count == 0)
            throw new InvalidOperationException("No active physical network adapters were found.");

        if (!OriginalStore.Has(StoreKey))
        {
            // Si el DNS fijo de un adaptador ya es uno de los de la lista (lo puso esta app antes y se perdió la copia), el "original" real
            // era automático: así «volver a mi DNS» deja el adaptador en automático y no con un DNS de la lista.
            var known = Known.SelectMany(k => k.AllAddresses).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var originals = adapters.Select(a => a with
            {
                IsStatic = a.IsStatic && !(a.Addresses.Length > 0 && a.Addresses.All(known.Contains)),
                IsStatic6 = a.IsStatic6 && !(a.V6.Length > 0 && a.V6.All(known.Contains)),
            }).ToList();

            OriginalStore.Set(StoreKey, JsonSerializer.Serialize(originals));
        }

        foreach (var adapter in adapters)
        {
            // Con IPv6 real Windows consulta primero el DNS IPv6 (normalmente el del router): se cambia también, o los anuncios
            // y todo lo demás se siguen resolviendo por el router y el cambio de DNS no tiene ningún efecto.
            var useV6 = adapter.HasGlobalIpv6 && server.V6 is { Length: > 0 };
            var addresses = string.Join(",", (useV6 ? server.AllAddresses : server.Addresses).Select(a => $"'{a}'"));
            RunPs($"Set-DnsClientServerAddress -InterfaceIndex {adapter.Index} -ServerAddresses ({addresses})");

            // Sin IPv6 real pero con un DNS IPv6 heredado (el del router): se quita para que no se salte el DNS elegido.
            if (!useV6 && adapter.V6.Length > 0)
                RunPs($"netsh interface ipv6 set dnsservers name={adapter.Index} source=static address=none validate=no | Out-Null");
        }

        RunPs("Clear-DnsClientCache");
    }

    public static bool HasOriginal => OriginalStore.Has(StoreKey);

    /// <summary>Restaura los DNS que había antes (automáticos por DHCP o los fijos que tuvieras).</summary>
    public static void Restore()
    {
        if (!OriginalStore.TryGet(StoreKey, out var json))
            return;

        var saved = JsonSerializer.Deserialize<List<AdapterDns>>(json) ?? new List<AdapterDns>();
        foreach (var adapter in saved)
        {
            // Primero se vuelve a "automático" (IPv4 e IPv6); después se reponen solo los que eran fijos.
            RunPs($"Set-DnsClientServerAddress -InterfaceIndex {adapter.Index} -ResetServerAddresses");

            var fixedAddresses = new List<string>();
            if (adapter.IsStatic)
                fixedAddresses.AddRange(adapter.Addresses);

            if (adapter.IsStatic6)
                fixedAddresses.AddRange(adapter.V6);

            if (fixedAddresses.Count > 0)
            {
                var addresses = string.Join(",", fixedAddresses.Select(a => $"'{a}'"));
                RunPs($"Set-DnsClientServerAddress -InterfaceIndex {adapter.Index} -ServerAddresses ({addresses})");
            }
        }

        RunPs("Clear-DnsClientCache");
        OriginalStore.Remove(StoreKey);
    }

    private static string RunPs(string script)
    {
        var result = ProcessRunner.RunPowerShell(script);
        if (!result.Success)
            throw new InvalidOperationException(result.Output);

        return result.StdOut.Trim();
    }
}
