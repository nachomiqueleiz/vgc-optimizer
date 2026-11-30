using System.Net.NetworkInformation;

namespace WinForge.Core.Monitor;

/// <param name="LastMs">null si el último ping se perdió.</param>
public sealed record LatencySample(double? LastMs, double? AverageMs, double? JitterMs, double LossPercent, string Host);

/// <summary>Ping real a un servidor: latencia actual, media, jitter (variación entre pings seguidos) y pérdida sobre los últimos 30 envíos.</summary>
public sealed class LatencyProbe : IDisposable
{
    private const int Window = 30;

    private readonly Ping _ping = new();
    private readonly Queue<double?> _history = new();

    public async Task<LatencySample> ProbeAsync(string host)
    {
        double? rtt = null;
        try
        {
            var reply = await _ping.SendPingAsync(host, 1000);
            if (reply.Status == IPStatus.Success)
                rtt = reply.RoundtripTime;
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or ArgumentException)
        {
            // Sin red o nombre que no resuelve: cuenta como paquete perdido.
        }

        _history.Enqueue(rtt);
        while (_history.Count > Window)
            _history.Dequeue();

        var ok = _history.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        double? average = ok.Count > 0 ? ok.Average() : null;

        double? jitter = null;
        if (ok.Count > 1)
        {
            var differences = new List<double>();
            for (var i = 1; i < ok.Count; i++)
                differences.Add(Math.Abs(ok[i] - ok[i - 1]));

            jitter = differences.Average();
        }

        var loss = _history.Count == 0 ? 0 : _history.Count(v => v is null) * 100.0 / _history.Count;
        return new LatencySample(rtt, average, jitter, loss, host);
    }

    public void Dispose() => _ping.Dispose();
}
