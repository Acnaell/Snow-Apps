using System.Diagnostics;
using System.Net.Http.Headers;
using Snow.Core.Network;

namespace Snow.Platform.Network;

/// <summary>
/// Teste de velocidade com os servidores da Cloudflare (speed.cloudflare.com): download e upload com 4 conexões em paralelo
/// por alguns segundos e ping medido parado e com a linha ocupada. Usa em torno de 50 a 500 MB conforme a velocidade da internet.
/// </summary>
public static class SpeedTestService
{
    private const string Base = "https://speed.cloudflare.com";

    private static HttpClient Client()
    {
        var c = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(1), MaxConnectionsPerServer = 16 }) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SnowApps", "1"));
        return c;
    }

    /// <summary>Latência por HTTP (pedido de 0 bytes numa conexão já aberta).</summary>
    private static async Task<double?> Rtt(HttpClient c, CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            using var r = await c.GetAsync($"{Base}/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            return r.IsSuccessStatusCode ? sw.Elapsed.TotalMilliseconds : null;
        }
        // Fim da fase (cancelamento), tempo esgotado ou falha de rede: só não conta este ping
        catch (OperationCanceledException) { return null; }
        catch (HttpRequestException) { return null; }
    }

    private static async Task<List<double>> Pings(HttpClient c, int n, int gapMs, CancellationToken ct)
    {
        var list = new List<double>();
        for (var i = 0; i < n && !ct.IsCancellationRequested; i++)
        {
            if (await Rtt(c, ct) is { } ms) list.Add(ms);
            try { await Task.Delay(gapMs, ct); } catch (OperationCanceledException) { break; }
        }
        return list;
    }

    private static async Task<(long bytes, double secs, List<double> loaded)> Phase(bool upload, TimeSpan duration, IProgress<double>? mbps, CancellationToken ct)
    {
        using var data = Client();
        using var probe = Client();
        long total = 0;
        var sw = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(duration);
        var payload = new byte[4 << 20];
        Random.Shared.NextBytes(payload);

        async Task Worker()
        {
            var buf = new byte[64 * 1024];
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (upload)
                    {
                        using var content = new ByteArrayContent(payload);
                        using var r = await data.PostAsync($"{Base}/__up", content, stop.Token);
                        if (r.IsSuccessStatusCode) Interlocked.Add(ref total, payload.Length);
                    }
                    else
                    {
                        using var r = await data.GetAsync($"{Base}/__down?bytes={50 << 20}", HttpCompletionOption.ResponseHeadersRead, stop.Token);
                        await using var s = await r.Content.ReadAsStreamAsync(stop.Token);
                        int n;
                        while ((n = await s.ReadAsync(buf, stop.Token)) > 0) Interlocked.Add(ref total, n);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (HttpRequestException) { await Task.Delay(200, CancellationToken.None); }
                catch (IOException) { }
                catch (ObjectDisposedException) { break; }
            }
        }

        async Task Reporter()
        {
            while (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(500, stop.Token); } catch (OperationCanceledException) { break; }
                mbps?.Report(SpeedVerdict.Mbps(Interlocked.Read(ref total), sw.Elapsed.TotalSeconds));
            }
        }

        // Deixa a linha encher (1,5 s) antes de medir o ping com carga
        var loadedTask = Task.Run(async () =>
        {
            try { await Task.Delay(1500, stop.Token); return await Pings(probe, 20, 250, stop.Token); }
            catch (OperationCanceledException) { return new List<double>(); }
        });
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Worker()).Append(Reporter()));
        sw.Stop();
        List<double> loaded;
        try { loaded = await loadedTask; } catch (OperationCanceledException) { loaded = []; }
        ct.ThrowIfCancellationRequested();
        return (total, sw.Elapsed.TotalSeconds, loaded);
    }

    /// <summary>progress: (etapa 0..3, texto, Mbps parcial).</summary>
    public static async Task<SpeedResult> RunAsync(IProgress<(int step, string text, double mbps)>? progress = null, TimeSpan? phase = null, CancellationToken ct = default)
    {
        var dur = phase ?? TimeSpan.FromSeconds(8);
        progress?.Report((0, "Medindo o ping com a internet parada…", 0));
        using var c = Client();
        await Rtt(c, ct); // abre a conexão (DNS + TLS) antes de medir
        var idle = await Pings(c, 12, 150, ct);
        if (idle.Count == 0) throw new InvalidOperationException("Sem resposta do servidor de teste (speed.cloudflare.com). Verifique a internet ou o firewall.");

        progress?.Report((1, "Testando download…", 0));
        var down = await Phase(false, dur, new Progress<double>(m => progress?.Report((1, $"Testando download… {m:0} Mbps", m))), ct);
        progress?.Report((2, "Testando upload…", 0));
        var up = await Phase(true, dur, new Progress<double>(m => progress?.Report((2, $"Testando upload… {m:0} Mbps", m))), ct);
        progress?.Report((3, "Calculando…", 0));

        var idleMed = NetworkParsers.Median(idle);
        var jitter = idle.Count < 2 ? 0 : idle.Zip(idle.Skip(1), (a, b) => Math.Abs(b - a)).Average();
        return new SpeedResult(
            SpeedVerdict.Mbps(down.bytes, down.secs), SpeedVerdict.Mbps(up.bytes, up.secs),
            Math.Round(idleMed, 1),
            Math.Round(down.loaded.Count > 0 ? NetworkParsers.Median(down.loaded) : idleMed, 1),
            Math.Round(up.loaded.Count > 0 ? NetworkParsers.Median(up.loaded) : idleMed, 1),
            Math.Round(jitter, 1), down.bytes + up.bytes, "Cloudflare (speed.cloudflare.com)");
    }
}
