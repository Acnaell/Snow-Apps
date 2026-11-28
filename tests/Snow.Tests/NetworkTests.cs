using Snow.Core.Health;
using Snow.Core.Network;

namespace Snow.Tests;

public static class NetworkTests
{
    private static NetAdapter Cable(long speed = 1_000_000_000) => new()
    {
        Name = "Ethernet", Description = "Realtek PCIe GbE Family Controller", IfIndex = 7, Kind = LinkKind.Cabo, LinkSpeedBps = speed, Up = true,
        Gateway = "192.168.0.1", Dns = ["192.168.0.1"], DnsFromDhcp = true, Mtu = 1500, PowerSavingAllowed = false, DriverDate = DateTime.Today.AddMonths(-6),
    };

    private static DnsProvider P(string id) => NetworkCatalog.Get(id)!;
    private static readonly DnsProvider Isp = new("atual", "Atual", "192.168.0.1", "", "");

    [Test] public static void HealthyCableNeedsNothing()
    {
        var r = NetworkAnalyzer.Analyze(new NetworkSnapshot
        {
            Adapter = Cable(), AutoTuning = "Normal",
            Gateway = NetworkParsers.Stats("192.168.0.1", "o roteador", Enumerable.Repeat<double?>(1, 20).ToList()),
            Internet = NetworkParsers.Stats("1.1.1.1", "1.1.1.1", Enumerable.Repeat<double?>(12, 20).ToList()),
            Dns = [new(Isp, 14, 0, 18, true), new(P("cloudflare"), 9, 0, 18, false), new(P("google"), 15, 0, 18, false)],
        });
        Assert.Equal(0, r.Findings.Count(f => f.Level >= HealthLevel.Atencao), string.Join(" | ", r.Findings.Select(f => f.Title)));
        Assert.True(r.Findings.Any(f => f.Title.StartsWith("DNS atual está bom")), "diferença de 5 ms não justifica trocar");
        var vm = NetworkAnalyzer.Analyze(new NetworkSnapshot { Adapter = Cable() with { Description = "Microsoft Hyper-V Network Adapter", DriverDate = new DateTime(2006, 6, 21) } });
        Assert.False(vm.Findings.Any(f => f.Title.Contains("Driver") || f.Title.Contains("driver")), "driver nativo não é 'velho'");
        var generic = NetworkAnalyzer.Analyze(new NetworkSnapshot { Adapter = Cable() with { DriverDate = new DateTime(2006, 6, 21) } });
        Assert.True(generic.Findings.Any(f => f.Title == "Usando o driver genérico do Windows"));
    }

    [Test] public static void FindsCommonProblems()
    {
        var a = Cable(100_000_000) with
        {
            PowerSavingAllowed = true, Mtu = 1300,
            Advanced = [new("*EEE", "Energy-Efficient Ethernet", "1", "Ativado", ["0", "1"]), new("*FlowControl", "Controle de fluxo", "3", "Ativado", [])],
        };
        var lossy = new List<double?> { 2, null, 40, 3, 2, null, 35, 2, 3, 2 };
        var r = NetworkAnalyzer.Analyze(new NetworkSnapshot
        {
            Adapter = a, AutoTuning = "Disabled",
            Gateway = NetworkParsers.Stats("192.168.0.1", "o roteador", lossy),
            Internet = NetworkParsers.Stats("1.1.1.1", "1.1.1.1", lossy),
            Dns = [new(Isp, 80, 9, 18, true), new(P("cloudflare"), 10, 0, 18, false), new(P("google"), 12, 0, 18, false)],
        });
        string[] expect = ["100 Mbps", "Economia de energia", "desligar o adaptador", "MTU baixo", "Ajuste automático", "Rede de casa instável", "DNS atual está falhando"];
        foreach (var e in expect) Assert.True(r.Findings.Any(f => f.Title.Contains(e)), e);
        Assert.Equal("dns:cloudflare", r.Findings.Single(f => f.FixId?.StartsWith("dns:") == true).FixId);
        Assert.True(r.Findings.Single(f => f.Title.StartsWith("Economia")).Detail.Contains("Energy-Efficient") && !r.Findings.Single(f => f.Title.StartsWith("Economia")).Detail.Contains("fluxo"), "só chaves de economia");
        Assert.True(r.Findings.Any(f => f.Title.StartsWith("Internet") && f.Detail.Contains("dentro de casa")), "aponta a casa, não a operadora");
        Assert.True(r.Findings.Single(f => f.FixId?.StartsWith("dns") == true).Detail.Contains("não muda o ping"), "honesto sobre DNS");
    }

    [Test] public static void BlockedPingIsNotInstability()
    {
        var blocked = NetworkParsers.Stats("192.168.0.1", "o roteador", Enumerable.Repeat<double?>(null, 25).ToList());
        var r = NetworkAnalyzer.Analyze(new NetworkSnapshot
        {
            Adapter = Cable(), Gateway = blocked,
            Internet = NetworkParsers.Stats("1.1.1.1", "1.1.1.1:443", Enumerable.Repeat<double?>(5, 20).ToList()),
        });
        Assert.False(r.Findings.Any(f => f.Title.Contains("instável")), string.Join(" | ", r.Findings.Select(f => f.Title)));
        Assert.True(r.Findings.Any(f => f.Title == "O roteador não responde a ping" && f.Level == HealthLevel.Info));
        Assert.True(r.Findings.Any(f => f.Title.StartsWith("Internet: 5 ms") && f.Level == HealthLevel.Ok));
        var both = NetworkAnalyzer.Analyze(new NetworkSnapshot { Adapter = Cable(), Gateway = blocked, Internet = blocked });
        Assert.Equal(0, both.Findings.Count(f => f.Level >= HealthLevel.Atencao));
    }

    [Test] public static void WifiParsingPtAndEn()
    {
        const string pt = """
            Há 1 interface no sistema:
                Nome                   : Wi-Fi
                Descrição              : Intel(R) Wi-Fi 6 AX201 160MHz
                Estado                 : conectado
                Tipo de rádio          : 802.11ac
                Canal                  : 6
                Taxa de recepção (Mbps)  : 144,4
                Taxa de transmissão (Mbps) : 130
                Sinal                  : 48%
            """;
        var w = NetworkParsers.ParseWlan(pt)!;
        Assert.Equal(48, w.SignalPercent); Assert.Equal(6, w.Channel); Assert.Equal("802.11ac", w.Radio); Assert.Equal(144.4, w.ReceiveMbps); Assert.Equal("2,4 GHz", w.Band);
        const string en = "    Radio type : 802.11ax\n    Channel : 149\n    Receive rate (Mbps) : 1201\n    Signal : 92%\n";
        var e = NetworkParsers.ParseWlan(en)!;
        Assert.Equal(92, e.SignalPercent); Assert.Equal("5 GHz", e.Band); Assert.Equal(1201.0, e.ReceiveMbps);
        Assert.Equal((WifiInfo?)null, NetworkParsers.ParseWlan("O serviço Configuração Automática de WLAN não está em execução."));

        var wifiReport = NetworkAnalyzer.Analyze(new NetworkSnapshot { Adapter = Cable() with { Kind = LinkKind.WiFi }, Wifi = w });
        Assert.True(wifiReport.Findings.Any(f => f.Title.Contains("2,4 GHz")) && wifiReport.Findings.Any(f => f.Title.Contains("Sinal do Wi-Fi fraco")));
    }

    [Test] public static void PingStatsAndDnsWire()
    {
        var s = NetworkParsers.Stats("x", "x", [10, 20, 10, 20, null]);
        Assert.Equal(15.0, s.AvgMs); Assert.Equal(10.0, s.JitterMs); Assert.Equal(1, s.Lost); Assert.Equal(20.0, s.LossPercent);
        Assert.Equal(100.0, NetworkParsers.Stats("x", "x", [null, null]).LossPercent);

        var q = DnsWire.BuildQuery(0xBEEF, "riotgames.com");
        Assert.Equal(0xBE, (int)q[0]); Assert.Equal(1, (int)q[5]);
        Assert.Equal(9, (int)q[12]); // tamanho de "riotgames"
        Assert.Equal(12 + 1 + 9 + 1 + 3 + 1 + 4, q.Length);
        var resp = (byte[])q.Clone();
        resp[2] = 0x81; resp[3] = 0x80; resp[7] = 1; // resposta, sem erro, 1 resposta
        Assert.True(DnsWire.IsGoodAnswer(resp, 0xBEEF));
        Assert.False(DnsWire.IsGoodAnswer(resp, 0x1234), "id diferente");
        resp[3] = 0x83; // NXDOMAIN
        Assert.False(DnsWire.IsGoodAnswer(resp, 0xBEEF));
        Assert.Equal(12.0, NetworkParsers.Median([30, 10, 12, 14, 11]));
    }
}
