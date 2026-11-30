using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace WinForge.Core.Network;

/// <summary>Un servidor de referencia de una región: Valve (CS2, Dota 2…) o AWS (Fortnite, Apex, PUBG y muchos más).</summary>
public sealed record RegionTarget(string Group, string Name, string Address, bool Tcp);

/// <summary>
/// Ping por región de juego. Valve publica en su API pública la lista de sus puntos de presencia (Steam Datagram Relay) con la IP de cada uno:
/// se mide con ping normal. Muchos juegos corren en AWS, que no responde al ping pero sí a una conexión TCP al puerto 443: se mide el
/// tiempo de ese saludo (que es el mismo viaje de ida y vuelta).
/// </summary>
public static class RegionPing
{
    private static readonly (string Region, string Name)[] Aws =
    {
        ("us-east-1", "AWS · Virginia (EE. UU. este)"), ("us-east-2", "AWS · Ohio"), ("us-west-1", "AWS · California"), ("us-west-2", "AWS · Oregón"),
        ("ca-central-1", "AWS · Montreal"), ("sa-east-1", "AWS · São Paulo"), ("eu-west-1", "AWS · Irlanda"), ("eu-west-2", "AWS · Londres"),
        ("eu-central-1", "AWS · Fráncfort"), ("ap-southeast-1", "AWS · Singapur"), ("ap-southeast-2", "AWS · Sídney"), ("ap-northeast-1", "AWS · Tokio"),
        ("ap-northeast-2", "AWS · Seúl"), ("ap-south-1", "AWS · Bombay"),
    };

    /// <summary>Los puntos de presencia de Valve (los de China se omiten: casi nadie juega allí con servidores de otro país).</summary>
    public static async Task<List<RegionTarget>> LoadTargetsAsync(CancellationToken ct)
    {
        var targets = new List<RegionTarget>();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var json = await http.GetStringAsync("https://api.steampowered.com/ISteamApps/GetSDRConfig/v1?appid=730", ct);
            using var document = JsonDocument.Parse(json);
            foreach (var pop in document.RootElement.GetProperty("pops").EnumerateObject())
            {
                var desc = pop.Value.TryGetProperty("desc", out var d) ? d.GetString() ?? pop.Name : pop.Name;
                if (desc.Contains("China", StringComparison.OrdinalIgnoreCase) || !pop.Value.TryGetProperty("relays", out var relays))
                    continue;

                foreach (var relay in relays.EnumerateArray())
                {
                    if (relay.TryGetProperty("ipv4", out var ip) && ip.GetString() is { Length: > 0 } address)
                    {
                        targets.Add(new RegionTarget("Valve", "Valve · " + desc, address, Tcp: false));
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            // Sin acceso a la lista de Valve: solo se mide AWS.
        }

        foreach (var (region, name) in Aws)
            targets.Add(new RegionTarget("AWS", name, $"ec2.{region}.amazonaws.com", Tcp: true));

        return targets;
    }

    /// <summary>Latencia mínima (ms) de varios intentos, o null si no responde.</summary>
    public static async Task<double?> MeasureAsync(RegionTarget target, CancellationToken ct)
    {
        double? best = null;
        for (var i = 0; i < 4; i++)
        {
            ct.ThrowIfCancellationRequested();
            var ms = target.Tcp ? await TcpAsync(target.Address, ct) : await IcmpAsync(target.Address, ct);
            if (ms is { } value && (best is null || value < best))
                best = value;
        }

        return best;
    }

    private static async Task<double?> IcmpAsync(string address, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, 1500).WaitAsync(ct);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (PingException)
        {
            return null;
        }
    }

    private static async Task<double?> TcpAsync(string host, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            var addresses = await System.Net.Dns.GetHostAddressesAsync(host, ct);
            var sw = Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2500);
            await client.ConnectAsync(addresses[0], 443, timeout.Token);
            return sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            if (ct.IsCancellationRequested)
                throw;

            return null;
        }
    }
}
