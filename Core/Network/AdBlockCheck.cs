using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WinForge.Core.Common;

namespace WinForge.Core.Network;

/// <summary>Un navegador con DNS propio ("DNS seguro" / DoH): puede saltarse el DNS de Windows y, con él, el bloqueo de anuncios.</summary>
/// <param name="Name">Chrome, Edge, Brave, Firefox…</param>
/// <param name="Mode">Modo del navegador (automatic, secure, off…); vacío si no usa DNS propio.</param>
/// <param name="Provider">Dirección del servicio DoH si el navegador tiene uno elegido.</param>
/// <param name="BypassesSystemDns">true si ese navegador no usará el DNS de Windows (o el de AdGuard).</param>
public sealed record BrowserDns(string Name, string Mode, string Provider, bool BypassesSystemDns);

/// <summary>Resultado real de comprobar si el bloqueo de anuncios funciona.</summary>
/// <param name="AdGuardServerBlocks">El servidor de AdGuard responde 0.0.0.0 a un dominio de anuncios (lo hace bien).</param>
/// <param name="SystemBlocks">Windows, preguntando como cualquier programa, también recibe el bloqueo.</param>
/// <param name="ServerReachable">Se pudo hablar con el servidor de AdGuard (si no, puede ser el cortafuegos o la red).</param>
/// <param name="AdGuardIsDns">Todos los adaptadores activos usan AdGuard como DNS IPv4.</param>
/// <param name="Ipv6Leak">Algún adaptador sigue con un DNS IPv6 que no es de AdGuard (el del router): Windows lo consulta primero.</param>
/// <param name="ResolvedBy">Adaptadores y DNS que usan ahora (para mostrar).</param>
public sealed record AdBlockReport(bool ServerReachable, bool AdGuardServerBlocks, bool SystemBlocks, bool AdGuardIsDns, bool Ipv6Leak,
    string TestDomain, string SystemAnswer, IReadOnlyList<string> ResolvedBy, IReadOnlyList<BrowserDns> Browsers)
{
    public bool Working => SystemBlocks;
    public IEnumerable<BrowserDns> BypassingBrowsers => Browsers.Where(b => b.BypassesSystemDns);
}

public static class AdBlockCheck
{
    /// <summary>Dominios de anuncios que AdGuard bloquea siempre (con ellos se comprueba que el bloqueo llega de verdad).</summary>
    private static readonly string[] TestDomains = { "doubleclick.net", "googleadservices.com", "pagead2.googlesyndication.com" };

    public static async Task<AdBlockReport> CheckAsync(CancellationToken ct)
    {
        // Servidor de AdGuard: consulta directa, sin pasar por la configuración de Windows.
        var domain = TestDomains[0];
        var reachable = false;
        var serverBlocks = false;
        foreach (var candidate in TestDomains)
        {
            var answers = await QueryAAsync(IPAddress.Parse(DnsBenchmark.AdGuard.Addresses[0]), candidate, ct);
            if (answers is null)
                continue;

            reachable = true;
            if (answers.Count > 0 && answers.All(IPAddress.Any.Equals))
            {
                serverBlocks = true;
                domain = candidate;
                break;
            }
        }

        // Windows: lo que recibe cualquier programa al preguntar por ese dominio (caché vaciada antes).
        await Task.Run(() => ProcessRunner.RunPowerShell("Clear-DnsClientCache"), ct);
        var systemBlocks = false;
        var systemAnswer = string.Empty;
        try
        {
            var system = await Dns.GetHostAddressesAsync(domain, ct);
            systemAnswer = string.Join(", ", system.Select(a => a.ToString()));
            systemBlocks = system.Length > 0 && system.All(a => a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any));
        }
        catch (SocketException)
        {
            // Sin respuesta (dominio "inexistente"): también es una forma de bloquear.
            systemAnswer = "—";
            systemBlocks = true;
        }

        var adapters = await Task.Run(DnsBenchmark.ReadAdapters, ct);
        var adGuardV4 = new HashSet<string>(DnsBenchmark.AdGuard.Addresses);
        var adGuardIsDns = adapters.Count > 0 && adapters.All(a => a.Addresses.Length > 0 && a.Addresses.All(adGuardV4.Contains));
        var ipv6Leak = adapters.Any(a => a.V6.Any(x => !DnsBenchmark.AdGuard.V6!.Contains(x, StringComparer.OrdinalIgnoreCase)));
        var resolvedBy = adapters.Select(a => $"{a.Alias}: {string.Join(", ", a.Addresses.Concat(a.V6))}").ToList();

        return new AdBlockReport(reachable, serverBlocks, systemBlocks, adGuardIsDns, ipv6Leak, domain, systemAnswer, resolvedBy, ReadBrowsers());
    }

    // ------------------------------------------------------------ navegadores con DNS propio

    private static IReadOnlyList<BrowserDns> ReadBrowsers()
    {
        var result = new List<BrowserDns>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var chromium = new (string Name, string Path)[]
        {
            ("Chrome", Path.Combine(local, @"Google\Chrome\User Data\Local State")),
            ("Edge", Path.Combine(local, @"Microsoft\Edge\User Data\Local State")),
            ("Brave", Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data\Local State")),
            ("Opera", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Opera Software\Opera Stable\Local State")),
        };

        foreach (var (name, path) in chromium)
        {
            if (!File.Exists(path))
                continue;

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (!document.RootElement.TryGetProperty("dns_over_https", out var doh))
                    continue;

                var mode = doh.TryGetProperty("mode", out var m) ? m.GetString() ?? string.Empty : string.Empty;
                var templates = doh.TryGetProperty("templates", out var t) ? t.GetString() ?? string.Empty : string.Empty;

                // "automatic" solo mejora a cifrado si el DNS de Windows lo admite (AdGuard sí): sigue siendo el de Windows.
                // "secure" fuerza SU proveedor: si no es AdGuard, el bloqueo no llega a ese navegador.
                var bypasses = mode == "secure" && !templates.Contains("adguard", StringComparison.OrdinalIgnoreCase);
                if (mode.Length > 0 && mode != "off")
                    result.Add(new BrowserDns(name, mode, templates, bypasses));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Navegador abierto o archivo ilegible: no se puede saber, se omite.
            }
        }

        var profiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Mozilla\Firefox\Profiles");
        if (Directory.Exists(profiles))
        {
            foreach (var dir in Directory.GetDirectories(profiles))
            {
                var prefs = Path.Combine(dir, "prefs.js");
                if (!File.Exists(prefs))
                    continue;

                try
                {
                    var text = File.ReadAllText(prefs);
                    var mode = System.Text.RegularExpressions.Regex.Match(text, @"user_pref\(""network\.trr\.mode"",\s*(\d)\)");
                    var uri = System.Text.RegularExpressions.Regex.Match(text, @"user_pref\(""network\.trr\.uri"",\s*""([^""]*)""\)");
                    if (!mode.Success || mode.Groups[1].Value is "0" or "5")
                        continue;

                    var provider = uri.Success ? uri.Groups[1].Value : "Firefox";
                    var bypasses = !provider.Contains("adguard", StringComparison.OrdinalIgnoreCase);
                    result.Add(new BrowserDns("Firefox", mode.Groups[1].Value, provider, bypasses));
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Perfil en uso: se omite.
                }
            }
        }

        return result;
    }

    // ------------------------------------------------------------ consulta DNS directa (tipo A)

    /// <summary>Consulta tipo A por UDP directamente a un servidor. null = no responde; lista vacía = respuesta sin direcciones.</summary>
    private static async Task<List<IPAddress>?> QueryAAsync(IPAddress server, string domain, CancellationToken ct)
    {
        try
        {
            var id = (ushort)Random.Shared.Next(ushort.MaxValue);
            var query = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
            foreach (var label in domain.Split('.'))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                query.Add((byte)bytes.Length);
                query.AddRange(bytes);
            }

            query.Add(0);
            query.AddRange(new byte[] { 0, 1, 0, 1 });

            using var client = new UdpClient(server.AddressFamily);
            client.Connect(server, 53);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2500);

            await client.SendAsync(query.ToArray(), timeout.Token);
            var reply = (await client.ReceiveAsync(timeout.Token)).Buffer;
            if (reply.Length < 12 || ((reply[0] << 8) | reply[1]) != id)
                return null;

            return ParseAnswers(reply);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static List<IPAddress> ParseAnswers(byte[] data)
    {
        var addresses = new List<IPAddress>();
        var questions = (data[4] << 8) | data[5];
        var answers = (data[6] << 8) | data[7];
        var position = 12;

        for (var i = 0; i < questions && position < data.Length; i++)
        {
            position = SkipName(data, position) + 4;
        }

        for (var i = 0; i < answers && position + 10 <= data.Length; i++)
        {
            position = SkipName(data, position);
            if (position + 10 > data.Length)
                break;

            var type = (data[position] << 8) | data[position + 1];
            var length = (data[position + 8] << 8) | data[position + 9];
            position += 10;
            if (type == 1 && length == 4 && position + 4 <= data.Length)
                addresses.Add(new IPAddress(new[] { data[position], data[position + 1], data[position + 2], data[position + 3] }));

            position += length;
        }

        return addresses;
    }

    private static int SkipName(byte[] data, int position)
    {
        while (position < data.Length)
        {
            var length = data[position];
            if (length == 0)
                return position + 1;

            if ((length & 0xC0) == 0xC0)
                return position + 2; // puntero de compresión

            position += length + 1;
        }

        return position;
    }
}
