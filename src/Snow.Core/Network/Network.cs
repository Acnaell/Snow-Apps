using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Snow.Core.Health;

namespace Snow.Core.Network;

public enum LinkKind { Cabo, WiFi, Outro }

public sealed record AdvancedProp(string Keyword, string DisplayName, string Value, string DisplayValue, IReadOnlyList<string> ValidValues);

public sealed record NetAdapter
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public int IfIndex { get; init; }
    public string Guid { get; init; } = "";
    public LinkKind Kind { get; init; }
    public long LinkSpeedBps { get; init; }
    public bool Up { get; init; }
    public bool Virtual { get; init; }
    public string DriverVersion { get; init; } = "";
    public DateTime? DriverDate { get; init; }
    public IReadOnlyList<string> Dns { get; init; } = [];
    /// <summary>DNS veio do roteador (DHCP) ou foi digitado à mão.</summary>
    public bool DnsFromDhcp { get; init; } = true;
    public string? Gateway { get; init; }
    public int? Mtu { get; init; }
    /// <summary>"Permitir que o computador desligue este dispositivo para economizar energia".</summary>
    public bool? PowerSavingAllowed { get; init; }
    public IReadOnlyList<AdvancedProp> Advanced { get; init; } = [];
}

public sealed record WifiInfo(int? SignalPercent, int? Channel, string? Radio, double? ReceiveMbps)
{
    public string Band => Channel switch { null => "?", <= 14 => "2,4 GHz", <= 177 => "5 GHz", _ => "6 GHz" };
}

public sealed record PingStats(string Target, string Label, int Sent, int Lost, double AvgMs, double JitterMs, double P95Ms)
{
    public double LossPercent => Sent == 0 ? 0 : 100.0 * Lost / Sent;
}

public sealed record DnsProvider(string Id, string Name, string Primary, string Secondary, string Note);

public sealed record DnsResult(DnsProvider Provider, double MedianMs, int Failures, int Queries, bool Current);

public sealed record NetworkFinding(HealthLevel Level, string Title, string Detail, string? Action = null, string? FixId = null);

public sealed record NetworkSnapshot
{
    public NetAdapter? Adapter { get; init; }
    public IReadOnlyList<NetAdapter> Others { get; init; } = [];
    public WifiInfo? Wifi { get; init; }
    public PingStats? Gateway { get; init; }
    public PingStats? Internet { get; init; }
    public IReadOnlyList<DnsResult> Dns { get; init; } = [];
    public string? AutoTuning { get; init; }
}

public sealed record NetworkReport(NetworkSnapshot Data, IReadOnlyList<NetworkFinding> Findings, string Summary, DnsResult? BestDns);

public static class NetworkCatalog
{
    public static readonly IReadOnlyList<DnsProvider> Providers =
    [
        new("cloudflare", "Cloudflare", "1.1.1.1", "1.0.0.1", "Costuma ser o mais rápido no Brasil. Não guarda o seu IP."),
        new("google", "Google", "8.8.8.8", "8.8.4.4", "Muito estável, servidores no Brasil."),
        new("quad9", "Quad9", "9.9.9.9", "149.112.112.112", "Bloqueia sites de golpe e malware conhecidos."),
    ];

    /// <summary>Domínios que jogos e launchers resolvem ao abrir e ao entrar em partida.</summary>
    public static readonly IReadOnlyList<string> TestDomains =
        ["riotgames.com", "epicgames.com", "steampowered.com", "discord.com", "google.com", "youtube.com"];

    /// <summary>Chaves de economia de energia do adaptador com cabo. 0 = desligado em todas.</summary>
    public static readonly IReadOnlyList<string> PowerSavingKeywords =
        ["*EEE", "EEE", "AdvancedEEE", "EnableGreenEthernet", "GigaLite", "PowerSavingMode", "EnablePowerSaving", "ULPMode", "*SelectiveSuspend"];

    public static DnsProvider? Get(string id) => Providers.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}

public static class NetworkAnalyzer
{
    public static NetworkReport Analyze(NetworkSnapshot d)
    {
        var f = new List<NetworkFinding>();
        var a = d.Adapter;
        if (a is null)
        {
            f.Add(new(HealthLevel.Critico, "Nenhuma conexão ativa", "Nenhum adaptador de rede com cabo ou Wi-Fi está conectado."));
            return new(d, f, "Sem conexão.", null);
        }

        // ── Tipo de conexão
        var speed = a.LinkSpeedBps >= 1_000_000_000 ? $"{a.LinkSpeedBps / 1e9:0.#} Gbps" : $"{a.LinkSpeedBps / 1e6:0} Mbps";
        if (a.Kind == LinkKind.Cabo)
        {
            f.Add(new(HealthLevel.Ok, $"Conectado por cabo a {speed}", $"{a.Description}. Cabo é a conexão mais estável para jogar."));
            if (a.LinkSpeedBps is > 0 and <= 100_000_000)
                f.Add(new(HealthLevel.Atencao, "O cabo está conectado a só 100 Mbps",
                    "Adaptadores e roteadores atuais conectam a 1 Gbps. A 100 Mbps, quase sempre o cabo está ruim, é antigo (Cat5 com 4 fios) ou o encaixe está frouxo. Se a sua internet for maior que 100 Mega, você está perdendo velocidade.",
                    "Troque o cabo por um Cat5e ou Cat6 e teste outra porta do roteador."));
        }
        else if (a.Kind == LinkKind.WiFi)
        {
            var w = d.Wifi;
            var detail = w is null ? a.Description
                : $"{a.Description}. Sinal {w.SignalPercent}% · {w.Band} · canal {w.Channel} · {w.Radio}" + (w.ReceiveMbps is { } r ? $" · {r:0} Mbps" : "");
            f.Add(new(HealthLevel.Info, "Conectado por Wi-Fi", detail,
                "Para jogos competitivos, cabo é sempre mais estável: o Wi-Fi sofre com paredes, vizinhos e micro-ondas. Se não der para passar cabo, use a rede de 5 GHz perto do roteador."));
            if (w?.SignalPercent is < 60)
                f.Add(new(HealthLevel.Atencao, $"Sinal do Wi-Fi fraco ({w.SignalPercent}%)",
                    "Com sinal abaixo de 60%, a conexão perde pacotes e o ping oscila.", "Aproxime o PC do roteador, tire obstáculos ou use um repetidor/cabo."));
            if (w is { Channel: <= 14 })
                f.Add(new(HealthLevel.Atencao, "Wi-Fi na faixa de 2,4 GHz",
                    "A faixa de 2,4 GHz é mais lenta e disputada com vizinhos, Bluetooth e micro-ondas, o que causa picos de ping.",
                    "Se o roteador tiver rede de 5 GHz (às vezes com \"5G\" no nome), conecte nela."));
        }

        // ── Driver
        // Drivers que vêm com o Windows têm a data fixa 21/06/2006: não é "driver velho"
        var inbox = a.DriverDate is { Year: 2006, Month: 6, Day: 21 };
        if (inbox && !a.Description.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            f.Add(new(HealthLevel.Info, "Usando o driver genérico do Windows",
                $"O driver do fabricante costuma ter mais opções e corrigir quedas que o genérico não corrige.",
                "Baixe o driver de rede no site do fabricante da placa-mãe ou do adaptador (Realtek, Intel, Killer)."));
        else if (!inbox && a.DriverDate is { } dd && dd < DateTime.Today.AddYears(-3))
            f.Add(new(HealthLevel.Info, $"Driver de rede de {dd:MM/yyyy}",
                $"Versão {a.DriverVersion}. Drivers mais novos corrigem quedas e desconexões.",
                "Baixe o driver mais novo no site do fabricante da placa-mãe ou do adaptador (Realtek, Intel, Killer)."));

        // ── Economia de energia
        var saving = a.Advanced.Where(p => NetworkCatalog.PowerSavingKeywords.Contains(p.Keyword, StringComparer.OrdinalIgnoreCase) && p.Value != "0").ToList();
        if (a.Kind == LinkKind.Cabo && saving.Count > 0)
            f.Add(new(HealthLevel.Atencao, "Economia de energia do adaptador ligada",
                $"{string.Join(", ", saving.Select(s => s.DisplayName).Distinct())}: o adaptador reduz a energia quando o tráfego cai e demora para \"acordar\", o que causa picos de ping e pequenas quedas.",
                "Desligar (a conexão cai por 2 a 5 segundos enquanto o adaptador reinicia).", "eee"));
        if (a.PowerSavingAllowed == true)
            f.Add(new(HealthLevel.Atencao, "O Windows pode desligar o adaptador para economizar energia",
                "Isso pode derrubar a conexão quando o PC fica parado (download noturno, partida em espera).", "Não permitir.", "powermgmt"));

        // ── MTU
        if (a.Mtu is { } mtu && mtu < 1400)
            f.Add(new(HealthLevel.Atencao, $"MTU baixo ({mtu})",
                "Um valor abaixo do padrão (1500, ou 1492 em PPPoE) costuma vir de algum \"otimizador\" ou VPN e quebra pacotes grandes.",
                "Volte o MTU para 1500 (netsh interface ipv4 set subinterface \"<adaptador>\" mtu=1500 store=persistent)."));

        // ── Ajuste automático do TCP
        if (d.AutoTuning is { } at && !at.Equals("Normal", StringComparison.OrdinalIgnoreCase) && !at.Equals("Experimental", StringComparison.OrdinalIgnoreCase))
            f.Add(new(HealthLevel.Atencao, $"Ajuste automático do TCP em \"{at}\"",
                "Com o ajuste automático limitado, downloads (Steam, atualizações) ficam mais lentos. Geralmente foi alterado por um \"otimizador\".",
                "Voltar ao padrão do Windows (Normal).", "autotuning"));

        // ── Latência local e internet
        if (d.Gateway is { Lost: var gl, Sent: var gs } && gs > 0 && gl == gs)
            f.Add(new(HealthLevel.Info, "O roteador não responde a ping",
                "Alguns roteadores bloqueiam ping. Sem isso não dá para medir a rede de casa separadamente; a medição da internet abaixo continua valendo."));
        else if (d.Gateway is { } g)
        {
            if (g.LossPercent >= 2 || g.JitterMs >= 10 || g.AvgMs >= 15)
                f.Add(new(HealthLevel.Atencao, $"Rede de casa instável: {g.AvgMs:0} ms até o roteador, variação {g.JitterMs:0} ms, perda {g.LossPercent:0}%",
                    "O caminho até o roteador deveria ter menos de 3 ms e variação perto de zero. Aqui o problema está dentro de casa: Wi-Fi, cabo ou roteador sobrecarregado.",
                    a.Kind == LinkKind.WiFi ? "Use cabo ou a rede de 5 GHz e reinicie o roteador." : "Troque o cabo e reinicie o roteador."));
            else
                f.Add(new(HealthLevel.Ok, $"Rede de casa estável ({g.AvgMs:0.#} ms até o roteador)", $"Variação {g.JitterMs:0.#} ms, sem perda."));
        }
        if (d.Internet is { Lost: var il, Sent: var isent } && isent > 0 && il == isent)
            f.Add(new(HealthLevel.Info, "Ping para a internet bloqueado nesta rede",
                "Não houve resposta a ping nem a conexão de teste. Redes de empresa, faculdade e algumas VPNs bloqueiam isso. Se os sites abrem normalmente, a conexão funciona."));
        else if (d.Internet is { } i)
        {
            var level = i.LossPercent >= 2 || i.JitterMs >= 15 ? HealthLevel.Atencao : HealthLevel.Ok;
            var homeOk = d.Gateway is null || d.Gateway.Lost == d.Gateway.Sent || (d.Gateway.LossPercent < 2 && d.Gateway.JitterMs < 10);
            f.Add(new(level, $"Internet: {i.AvgMs:0} ms, variação {i.JitterMs:0} ms, perda {i.LossPercent:0}%",
                level == HealthLevel.Ok ? $"Medido até {i.Label}. Estável." :
                homeOk ? "A rede de casa está boa, então a instabilidade vem da operadora. Anote horário e resultado e abra um chamado com a operadora." :
                         "A instabilidade começa dentro de casa (veja o item do roteador)."));
        }

        // ── DNS
        DnsResult? best = null;
        var cur = d.Dns.FirstOrDefault(x => x.Current);
        var ok = d.Dns.Where(x => x.Failures * 3 <= x.Queries && x.MedianMs > 0).ToList();
        if (ok.Count > 0)
        {
            best = ok.Where(x => !x.Current).OrderBy(x => x.MedianMs).FirstOrDefault();
            if (cur is not null && best is not null)
            {
                var curBad = cur.Failures * 3 > cur.Queries;
                if (curBad || cur.MedianMs - best.MedianMs >= 10)
                    f.Add(new(HealthLevel.Atencao,
                        curBad ? $"O DNS atual está falhando ({cur.Failures} de {cur.Queries} consultas)" : $"DNS {best.Provider.Name} responde mais rápido ({best.MedianMs:0} ms × {cur.MedianMs:0} ms)",
                        "O DNS traduz nomes (riotgames.com) em endereços. Um DNS mais rápido e estável acelera a abertura de launchers, lojas, lobbies e sites, e evita erros de \"sem conexão\". Ele não muda o ping dentro da partida.",
                        $"Usar o DNS {best.Provider.Name}.", "dns:" + best.Provider.Id));
                else
                    f.Add(new(HealthLevel.Ok, $"DNS atual está bom ({cur.MedianMs:0} ms)", "Nenhum dos DNS públicos testados é bem mais rápido. Não precisa trocar."));
            }
        }

        var problems = f.Count(x => x.Level >= HealthLevel.Atencao);
        var summary = problems == 0 ? "Conexão saudável: nada importante para ajustar." : $"{problems} ponto(s) para melhorar na conexão.";
        return new(d, f, summary, best);
    }
}

public static class NetworkParsers
{
    /// <summary>Lê "netsh wlan show interfaces" em qualquer idioma (português e inglês testados).</summary>
    public static WifiInfo? ParseWlan(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        int? signal = null, channel = null; string? radio = null; double? rx = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            var idx = line.IndexOf(" : ", StringComparison.Ordinal);
            if (idx < 0) continue;
            var key = line[..idx].Trim(); var val = line[(idx + 3)..].Trim();
            if (signal is null && Regex.Match(val, @"^(\d{1,3})\s*%$") is { Success: true } s) signal = int.Parse(s.Groups[1].Value);
            else if (channel is null && Regex.IsMatch(key, @"^(Channel|Canal)$", RegexOptions.IgnoreCase) && int.TryParse(val, out var c)) channel = c;
            else if (radio is null && val.StartsWith("802.11", StringComparison.OrdinalIgnoreCase)) radio = val;
            else if (rx is null && key.Contains("(Mbps)") && Regex.IsMatch(key, "Receive|Rece", RegexOptions.IgnoreCase)
                     && double.TryParse(val.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var r)) rx = r;
        }
        return signal is null && channel is null ? null : new(signal, channel, radio, rx);
    }

    public static PingStats Stats(string target, string label, IReadOnlyList<double?> rtts)
    {
        var ok = rtts.Where(x => x is not null).Select(x => x!.Value).ToList();
        if (ok.Count == 0) return new(target, label, rtts.Count, rtts.Count, 0, 0, 0);
        var jitter = ok.Count < 2 ? 0 : ok.Zip(ok.Skip(1), (x, y) => Math.Abs(y - x)).Average();
        var sorted = ok.OrderBy(x => x).ToList();
        var p95 = sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(sorted.Count * 0.95) - 1)];
        return new(target, label, rtts.Count, rtts.Count - ok.Count, Math.Round(ok.Average(), 1), Math.Round(jitter, 1), Math.Round(p95, 1));
    }

    public static double Median(IEnumerable<double> xs)
    {
        var s = xs.OrderBy(x => x).ToList();
        if (s.Count == 0) return 0;
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }
}

/// <summary>Consulta DNS mínima (registro A, UDP) para medir o tempo de resposta de um servidor específico.</summary>
public static class DnsWire
{
    public static byte[] BuildQuery(ushort id, string domain)
    {
        var ms = new MemoryStream();
        Span<byte> h = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(h, id);
        h[2] = 0x01; // recursão desejada
        BinaryPrimitives.WriteUInt16BigEndian(h[4..], 1); // 1 pergunta
        ms.Write(h);
        foreach (var label in domain.TrimEnd('.').Split('.'))
        {
            var b = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)b.Length); ms.Write(b);
        }
        ms.WriteByte(0);
        ms.Write([0, 1, 0, 1]); // tipo A, classe IN
        return ms.ToArray();
    }

    /// <summary>true se a resposta é deste id, sem erro (RCODE 0) e com pelo menos uma resposta.</summary>
    public static bool IsGoodAnswer(ReadOnlySpan<byte> resp, ushort id) =>
        resp.Length >= 12 && BinaryPrimitives.ReadUInt16BigEndian(resp) == id
        && (resp[2] & 0x80) != 0 && (resp[3] & 0x0F) == 0 && BinaryPrimitives.ReadUInt16BigEndian(resp[6..]) > 0;
}

public static class NetworkChangeText
{
    /// <summary>Descrição de uma alteração guardada no backup de rede, em português simples.</summary>
    public static string Describe(string kind, string adapter, string key, string oldValue) => kind switch
    {
        "dns" => $"DNS de {adapter} trocado (antes: {(oldValue == "DHCP" ? "automático, do roteador" : oldValue.Replace(",", ", "))})",
        "adv" => $"{adapter}: economia de energia \"{key.TrimStart('*')}\" desligada (antes: {oldValue})",
        "pnp" => $"{adapter}: o Windows não desliga mais o adaptador para economizar energia",
        "pm" => $"{adapter}: o Windows não desliga mais o adaptador para economizar energia",
        "tcp" => $"Ajuste automático do TCP voltou ao padrão (antes: {(oldValue.Length == 0 ? "desconhecido" : oldValue)})",
        _ => $"{kind} {key}",
    };
}
