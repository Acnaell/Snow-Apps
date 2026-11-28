namespace Snow.Core.Network;

/// <summary>Resultado do teste de velocidade (servidores da Cloudflare, os mesmos do speed.cloudflare.com).</summary>
public sealed record SpeedResult(double DownloadMbps, double UploadMbps, double IdleMs, double LoadedDownMs, double LoadedUpMs, double JitterMs, long BytesUsed, string Server)
{
    /// <summary>Quanto o ping sobe com a internet ocupada (bufferbloat): é o que causa lag quando alguém baixa ou assiste algo na casa.</summary>
    public double BloatMs => Math.Max(Math.Max(LoadedDownMs, LoadedUpMs) - IdleMs, 0);
}

public static class SpeedVerdict
{
    public static string Grade(double bloatMs) => bloatMs switch { < 30 => "A", < 60 => "B", < 200 => "C", _ => "D" };

    public static IReadOnlyList<string> Explain(SpeedResult r)
    {
        var lines = new List<string>();
        lines.Add(r.DownloadMbps switch
        {
            >= 100 => "Download de sobra para jogar, fazer stream e baixar jogos ao mesmo tempo.",
            >= 25 => "Download suficiente para jogar e assistir vídeos; downloads grandes de jogos vão demorar mais.",
            _ => "Download baixo: um jogo online usa pouco, mas qualquer outro uso na casa pode causar lag.",
        });
        lines.Add(r.UploadMbps switch
        {
            >= 10 => "Upload bom para jogar e fazer live (6 Mbps de live cabem com folga).",
            >= 3 => "Upload dá para jogar; para live, use bitrate de 3000–4500 kbps no OBS.",
            _ => "Upload baixo: live vai engasgar, e o jogo pode sofrer se alguém enviar arquivos.",
        });
        var g = Grade(r.BloatMs);
        lines.Add(g switch
        {
            "A" => $"Nota A em bufferbloat: o ping quase não sobe com a internet ocupada (+{r.BloatMs:0} ms). Ótimo para jogar enquanto outros usam a rede.",
            "B" => $"Nota B em bufferbloat: o ping sobe {r.BloatMs:0} ms com a internet ocupada. Dá para jogar, mas downloads na casa podem causar picos.",
            _ => $"Nota {g} em bufferbloat: o ping sobe {r.BloatMs:0} ms com a internet ocupada. Downloads, atualizações ou vídeos na casa vão causar lag. Se o roteador tiver QoS ou SQM (\"controle de banda\", \"modo jogo\"), ligue e limite a banda a ~90% do contratado.",
        });
        return lines;
    }

    /// <summary>Mbps a partir de bytes e segundos.</summary>
    public static double Mbps(long bytes, double seconds) => seconds <= 0 ? 0 : Math.Round(bytes * 8 / seconds / 1e6, 1);
}
