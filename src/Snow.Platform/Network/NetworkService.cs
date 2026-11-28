using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Snow.Core.Network;
using Snow.Platform.Services;

namespace Snow.Platform.Network;

/// <summary>
/// Rede e DNS: lê adaptador, Wi-Fi, ping e DNS; aplica correções com backup (network-backup.json) para desfazer.
/// Usa só ferramentas do Windows (PowerShell NetAdapter/DnsClient, netsh); não instala driver nem mexe em jogos.
/// </summary>
public static class NetworkService
{
    private const string CollectScript = """
        $ErrorActionPreference = 'SilentlyContinue'
        $out = @()
        $list = @(Get-NetAdapter -Physical)
        if ($list.Count -eq 0) { $list = @(Get-NetAdapter | Where-Object { $_.HardwareInterface }) }
        foreach ($a in $list) {
            $ip = Get-NetIPConfiguration -InterfaceIndex $a.ifIndex
            $dns = (Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4).ServerAddresses
            $ns = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\$($a.InterfaceGuid)" -Name NameServer).NameServer
            $pm = Get-NetAdapterPowerManagement -Name $a.Name
            $cls = Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}' | Where-Object { (Get-ItemProperty $_.PSPath -Name NetCfgInstanceId).NetCfgInstanceId -eq "$($a.InterfaceGuid)" } | Select-Object -First 1
            $pnp = if ($cls) { (Get-ItemProperty $cls.PSPath -Name PnPCapabilities).PnPCapabilities } else { $null }
            $mtu = (Get-NetIPInterface -InterfaceIndex $a.ifIndex -AddressFamily IPv4).NlMtu
            $adv = @(Get-NetAdapterAdvancedProperty -Name $a.Name | ForEach-Object {
                [pscustomobject]@{ K = "$($_.RegistryKeyword)"; N = "$($_.DisplayName)"; V = "$($_.RegistryValue)"; D = "$($_.DisplayValue)"; Valid = @($_.ValidRegistryValues) } })
            $out += [pscustomobject]@{
                Name = $a.Name; Desc = $a.InterfaceDescription; Index = $a.ifIndex; Guid = "$($a.InterfaceGuid)"
                Media = "$($a.NdisPhysicalMedium)"; Speed = [int64]$a.ReceiveLinkSpeed; Up = ($a.Status -eq 'Up')
                Virtual = [bool]$a.Virtual; DriverVersion = $a.DriverVersion
                DriverDate = if ($a.DriverDate) { ([datetime]$a.DriverDate).ToString('yyyy-MM-dd') } else { '' }
                Dns = @($dns); DnsStatic = -not [string]::IsNullOrWhiteSpace($ns)
                Gateway = "$($ip.IPv4DefaultGateway.NextHop)"; Mtu = [int]$mtu
                PowerSaving = if ($null -ne $pnp -and (($pnp -band 0x10) -ne 0)) { 'Disabled' } elseif ($pm) { "$($pm.AllowComputerToTurnOffDevice)" } else { '' }
                Advanced = $adv
            }
        }
        $tcp = (Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal
        [pscustomobject]@{ adapters = $out; autotuning = "$tcp" } | ConvertTo-Json -Depth 6 -Compress
        """;

    public static (List<NetAdapter> adapters, string? autoTuning) ReadAdapters()
    {
        var r = PowerShell.Run(CollectScript, TimeSpan.FromSeconds(60));
        var start = r.StdOut.IndexOf('{');
        if (start < 0) return ([], null);
        using var doc = JsonDocument.Parse(r.StdOut[start..]);
        var root = doc.RootElement;
        var list = new List<NetAdapter>();
        if (root.TryGetProperty("adapters", out var arr))
        {
            var items = arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray().ToList() : [arr];
            foreach (var a in items)
            {
                var media = S(a, "Media");
                // NdisPhysicalMedium: 9 = Wi-Fi (Native 802.11), 14 = Ethernet 802.3, 0 = não especificado (muitos cabos)
                var kind = media is "9" or "Native802_11" ? LinkKind.WiFi : media is "14" or "802.3" or "0" or "Unspecified" ? LinkKind.Cabo : LinkKind.Outro;
                var desc = S(a, "Desc") ?? "";
                if (desc.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) || desc.Contains("Wireless", StringComparison.OrdinalIgnoreCase) || desc.Contains("802.11")) kind = LinkKind.WiFi;
                list.Add(new NetAdapter
                {
                    Name = S(a, "Name") ?? "", Description = S(a, "Desc") ?? "", IfIndex = I(a, "Index"), Guid = S(a, "Guid") ?? "",
                    Kind = kind, LinkSpeedBps = a.TryGetProperty("Speed", out var sp) && sp.TryGetInt64(out var spd) ? spd : 0,
                    Up = a.TryGetProperty("Up", out var up) && up.ValueKind == JsonValueKind.True,
                    Virtual = a.TryGetProperty("Virtual", out var vi) && vi.ValueKind == JsonValueKind.True,
                    DriverVersion = S(a, "DriverVersion") ?? "",
                    DriverDate = DateTime.TryParseExact(S(a, "DriverDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dd) ? dd : null,
                    Dns = Strings(a, "Dns"), DnsFromDhcp = !(a.TryGetProperty("DnsStatic", out var st) && st.ValueKind == JsonValueKind.True),
                    Gateway = S(a, "Gateway") is { Length: > 0 } gw ? gw : null,
                    Mtu = I(a, "Mtu") is > 0 and var m ? m : null,
                    PowerSavingAllowed = S(a, "PowerSaving") switch { "Enabled" => true, "Disabled" => false, _ => null },
                    Advanced = a.TryGetProperty("Advanced", out var adv) && adv.ValueKind == JsonValueKind.Array
                        ? adv.EnumerateArray().Select(p => new AdvancedProp(S(p, "K") ?? "", S(p, "N") ?? "", S(p, "V") ?? "", S(p, "D") ?? "", Strings(p, "Valid"))).ToList()
                        : [],
                });
            }
        }
        return (list, root.TryGetProperty("autotuning", out var at) ? at.GetString() : null);
    }

    private static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;
    private static int I(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
    private static List<string> Strings(JsonElement e, string n) =>
        !e.TryGetProperty(n, out var v) ? [] : v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.ToString()).Where(x => x.Length > 0).ToList()
        : v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? [s] : [];

    /// <summary>Adaptador principal: conectado, físico, com gateway; cabo antes de Wi-Fi.</summary>
    public static NetAdapter? Primary(IEnumerable<NetAdapter> all) =>
        all.Where(a => a.Up && !a.Virtual).OrderByDescending(a => a.Gateway is not null).ThenBy(a => a.Kind == LinkKind.Cabo ? 0 : a.Kind == LinkKind.WiFi ? 1 : 2).FirstOrDefault();

    public static WifiInfo? ReadWifi()
    {
        try { return NetworkParsers.ParseWlan(ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "netsh.exe"), "wlan show interfaces", TimeSpan.FromSeconds(10)).StdOut); }
        catch { return null; }
    }

    public static PingStats Ping(string target, string label, int count = 25, int intervalMs = 120)
    {
        using var p = new Ping();
        var rtts = new List<double?>();
        for (var i = 0; i < count; i++)
        {
            try
            {
                var r = p.Send(target, 1000);
                rtts.Add(r.Status == IPStatus.Success ? r.RoundtripTime : null);
            }
            catch { rtts.Add(null); }
            Thread.Sleep(intervalMs);
        }
        return NetworkParsers.Stats(target, label, rtts);
    }

    /// <summary>Quando o ping (ICMP) é bloqueado: mede o tempo para abrir uma conexão TCP na porta 443.</summary>
    public static PingStats TcpPing(string target, string label, int count = 20, int intervalMs = 120)
    {
        var rtts = new List<double?>();
        for (var i = 0; i < count; i++)
        {
            try
            {
                using var c = new TcpClient(AddressFamily.InterNetwork);
                var sw = Stopwatch.StartNew();
                var ok = c.ConnectAsync(IPAddress.Parse(target), 443).Wait(1000);
                sw.Stop();
                rtts.Add(ok && c.Connected ? Math.Round(sw.Elapsed.TotalMilliseconds, 1) : null);
            }
            catch { rtts.Add(null); }
            Thread.Sleep(intervalMs);
        }
        return NetworkParsers.Stats(target, label, rtts);
    }

    public static DnsResult BenchDns(DnsProvider p, bool current, int rounds = 3)
    {
        var times = new List<double>();
        int fails = 0, queries = 0;
        var rnd = new Random();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.ReceiveTimeout = 1000;
        var ep = new IPEndPoint(IPAddress.Parse(p.Primary), 53);
        for (var round = 0; round < rounds; round++)
            foreach (var domain in NetworkCatalog.TestDomains)
            {
                queries++;
                var id = (ushort)rnd.Next(1, 65535);
                var q = DnsWire.BuildQuery(id, domain);
                var sw = Stopwatch.StartNew();
                try
                {
                    udp.Send(q, q.Length, ep);
                    IPEndPoint? from = null;
                    var resp = udp.Receive(ref from);
                    sw.Stop();
                    if (DnsWire.IsGoodAnswer(resp, id)) times.Add(sw.Elapsed.TotalMilliseconds); else fails++;
                }
                catch { fails++; }
            }
        // Descarta a 1ª rodada (o servidor pode não ter o nome em cache ainda): mede o uso normal
        var steady = times.Count > NetworkCatalog.TestDomains.Count ? times.Skip(NetworkCatalog.TestDomains.Count) : times;
        return new(p, Math.Round(NetworkParsers.Median(steady), 1), fails, queries, current);
    }

    public static NetworkSnapshot Collect(IProgress<(int done, int total, string step)>? progress = null)
    {
        const int total = 5;
        progress?.Report((0, total, "Lendo adaptadores de rede…"));
        var (adapters, autotuning) = ReadAdapters();
        var a = Primary(adapters);
        var wifi = a?.Kind == LinkKind.WiFi ? ReadWifi() : null;

        PingStats? gw = null, net = null;
        if (a?.Gateway is { } g)
        {
            progress?.Report((1, total, "Medindo o caminho até o roteador…"));
            gw = Ping(g, "o roteador");
        }
        progress?.Report((2, total, "Medindo a internet (Cloudflare e Google)…"));
        var c = Ping("1.1.1.1", "1.1.1.1 (Cloudflare)");
        var go = Ping("8.8.8.8", "8.8.8.8 (Google)");
        net = c.LossPercent <= go.LossPercent && (c.AvgMs <= go.AvgMs || go.AvgMs == 0) && c.AvgMs > 0 ? c : go;
        if (net.Lost == net.Sent)
        {
            progress?.Report((2, total, "Ping bloqueado: medindo por conexão TCP…"));
            net = TcpPing("1.1.1.1", "1.1.1.1:443 (conexão TCP, ping bloqueado)");
        }

        progress?.Report((3, total, "Comparando servidores DNS…"));
        var dns = new List<DnsResult>();
        var currentIp = a?.Dns.FirstOrDefault();
        if (currentIp is not null && IPAddress.TryParse(currentIp, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
            && !NetworkCatalog.Providers.Any(p => p.Primary == currentIp || p.Secondary == currentIp))
            dns.Add(BenchDns(new DnsProvider("atual", a!.DnsFromDhcp ? "Atual (do roteador/operadora)" : "Atual (configurado)", currentIp, a.Dns.Skip(1).FirstOrDefault() ?? "", ""), current: true));
        foreach (var p in NetworkCatalog.Providers)
            dns.Add(BenchDns(p, current: a?.Dns.FirstOrDefault() == p.Primary));
        progress?.Report((4, total, "Montando o relatório…"));
        return new NetworkSnapshot
        {
            Adapter = a, Others = adapters.Where(x => !ReferenceEquals(x, a)).ToList(), Wifi = wifi,
            Gateway = gw, Internet = net, Dns = dns, AutoTuning = autotuning,
        };
    }

    // ───────────── Correções com backup ─────────────

    public sealed record NetChange(string Kind, string Adapter, int IfIndex, string Key, string OldValue, DateTime AppliedUtc);

    private static string BackupFile => Path.Combine(AppPaths.DataDir, "network-backup.json");

    public static List<NetChange> Changes()
    {
        try { return File.Exists(BackupFile) ? JsonSerializer.Deserialize<List<NetChange>>(File.ReadAllText(BackupFile)) ?? [] : []; }
        catch { return []; }
    }

    private static void Save(List<NetChange> c) => File.WriteAllText(BackupFile, JsonSerializer.Serialize(c, new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>Guarda só o primeiro valor original de cada item (aplicar duas vezes não perde o original).</summary>
    private static void Remember(NetChange change)
    {
        var all = Changes();
        if (!all.Any(c => c.Kind == change.Kind && c.Adapter == change.Adapter && c.Key == change.Key)) { all.Add(change); Save(all); }
    }

    private static string Ps(string script)
    {
        var r = PowerShell.Run("$ErrorActionPreference='Stop'; " + script + "; 'SNOW_OK'", TimeSpan.FromSeconds(60));
        if (!r.StdOut.Contains("SNOW_OK")) throw new InvalidOperationException(CleanPsError(r.StdErr + r.StdOut));
        return r.StdOut;
    }

    private static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    public static string ApplyDns(NetAdapter a, DnsProvider p)
    {
        Remember(new("dns", a.Name, a.IfIndex, "ipv4", a.DnsFromDhcp ? "DHCP" : string.Join(",", a.Dns), DateTime.UtcNow));
        Ps($"Set-DnsClientServerAddress -InterfaceIndex {a.IfIndex} -ServerAddresses ('{p.Primary}','{p.Secondary}')");
        FlushDns();
        return $"DNS {p.Name} ({p.Primary}, {p.Secondary}) aplicado em {a.Name}.";
    }

    public static string DisablePowerSaving(NetAdapter a)
    {
        var n = 0;
        foreach (var prop in a.Advanced.Where(p => NetworkCatalog.PowerSavingKeywords.Contains(p.Keyword, StringComparer.OrdinalIgnoreCase) && p.Value != "0"))
        {
            if (prop.ValidValues.Count > 0 && !prop.ValidValues.Contains("0")) continue;
            Remember(new("adv", a.Name, a.IfIndex, prop.Keyword, prop.Value, DateTime.UtcNow));
            Ps($"Set-NetAdapterAdvancedProperty -Name {Q(a.Name)} -RegistryKeyword {Q(prop.Keyword)} -RegistryValue '0' -NoRestart");
            n++;
        }
        if (n > 0) Ps($"Restart-NetAdapter -Name {Q(a.Name)}");
        return n > 0 ? $"Economia de energia desligada em {n} opção(ões) de {a.Name}. A conexão voltou após reiniciar o adaptador." : "Nada para mudar.";
    }

    private const string NetClass = @"HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";

    /// <summary>
    /// "Permitir que o computador desligue este dispositivo": no Windows 10 o Set-NetAdapterPowerManagement não tem esse
    /// parâmetro. A caixa do Gerenciador de Dispositivos grava PnPCapabilities = 24 (0x18) na chave do adaptador; o Snow faz o mesmo.
    /// </summary>
    public static string DisableAdapterSleep(NetAdapter a)
    {
        var key = Ps($"$k = Get-ChildItem {Q(NetClass)} -ErrorAction SilentlyContinue | Where-Object {{ (Get-ItemProperty $_.PSPath -Name NetCfgInstanceId -ErrorAction SilentlyContinue).NetCfgInstanceId -eq {Q(a.Guid)} }} | Select-Object -First 1; " +
                     "if (-not $k) { throw 'chave do adaptador não encontrada' }; $v = (Get-ItemProperty $k.PSPath -Name PnPCapabilities -ErrorAction SilentlyContinue).PnPCapabilities; " +
                     "'KEY=' + $k.PSPath + '|OLD=' + $(if ($null -eq $v) { 'ausente' } else { $v })");
        var line = key.Split('\n').First(l => l.StartsWith("KEY="));
        var path = line[4..line.IndexOf("|OLD=", StringComparison.Ordinal)];
        var old = line[(line.IndexOf("|OLD=", StringComparison.Ordinal) + 5)..].Trim();
        Remember(new("pnp", a.Name, a.IfIndex, path, old, DateTime.UtcNow));
        Ps($"Set-ItemProperty -Path {Q(path)} -Name PnPCapabilities -Value 24 -Type DWord");
        return $"O Windows não vai mais desligar {a.Name} para economizar energia. Vale a partir da próxima reinicialização do PC.";
    }

    /// <summary>Erros do PowerShell chegam em CLIXML; extrai só a mensagem legível.</summary>
    public static string CleanPsError(string raw)
    {
        if (!raw.Contains("CLIXML")) return raw.Trim();
        var parts = System.Text.RegularExpressions.Regex.Matches(raw, "<S S=\"Error\">(.*?)</S>").Select(m => m.Groups[1].Value
            .Replace("_x000D__x000A_", " ").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&").Trim());
        var text = string.Join(" ", parts);
        var cut = text.IndexOf("No linha:", StringComparison.OrdinalIgnoreCase) is >= 0 and var i ? i : text.IndexOf("At line:", StringComparison.OrdinalIgnoreCase);
        return (cut > 0 ? text[..cut] : text).Trim();
    }

    public static string ResetAutoTuning(string? current)
    {
        Remember(new("tcp", "", 0, "autotuninglevel", current ?? "", DateTime.UtcNow));
        var r = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "netsh.exe"), "interface tcp set global autotuninglevel=normal", TimeSpan.FromSeconds(20));
        return r.ExitCode == 0 ? "Ajuste automático do TCP de volta ao padrão (Normal)." : "Falha: " + r.StdOut.Trim();
    }

    public static string FlushDns()
    {
        var r = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), "/flushdns", TimeSpan.FromSeconds(20));
        return r.ExitCode == 0 ? "Cache de DNS do Windows limpo." : "Falha ao limpar o cache de DNS.";
    }

    /// <summary>
    /// Confere no Windows, agora, se cada alteração do Snow continua valendo. Retorna (alteração, confirmado?, valor atual).
    /// null = não deu para ler.
    /// </summary>
    public static List<(NetChange change, bool? ok, string now)> VerifyAll()
    {
        var list = new List<(NetChange, bool?, string)>();
        foreach (var c in Changes())
        {
            try
            {
                switch (c.Kind)
                {
                    case "dns":
                    {
                        var now = Ps($"((Get-DnsClientServerAddress -InterfaceIndex {c.IfIndex} -AddressFamily IPv4).ServerAddresses) -join ','").Replace("SNOW_OK", "").Trim();
                        var provider = NetworkCatalog.Providers.FirstOrDefault(p => now.StartsWith(p.Primary));
                        list.Add((c, provider is not null, now.Length == 0 ? "vazio" : now + (provider is null ? "" : $" ({provider.Name})")));
                        break;
                    }
                    case "adv":
                    {
                        var now = Ps($"(Get-NetAdapterAdvancedProperty -Name {Q(c.Adapter)} -RegistryKeyword {Q(c.Key)}).RegistryValue -join ','").Replace("SNOW_OK", "").Trim();
                        list.Add((c, now == "0", now == "0" ? "desligado (0)" : $"valor {now}"));
                        break;
                    }
                    case "pnp":
                    {
                        var now = Ps($"(Get-ItemProperty -Path {Q(c.Key)} -Name PnPCapabilities -ErrorAction SilentlyContinue).PnPCapabilities").Replace("SNOW_OK", "").Trim();
                        var ok = int.TryParse(now, out var v) && (v & 0x10) != 0;
                        list.Add((c, ok, ok ? "não permitido (PnPCapabilities 24)" : $"PnPCapabilities {(now.Length == 0 ? "ausente" : now)}"));
                        break;
                    }
                    case "tcp":
                    {
                        var now = Ps("(Get-NetTCPSetting -SettingName Internet).AutoTuningLevelLocal").Replace("SNOW_OK", "").Trim();
                        list.Add((c, now.Equals("Normal", StringComparison.OrdinalIgnoreCase), now));
                        break;
                    }
                    default: list.Add((c, null, "?")); break;
                }
            }
            catch (Exception e) { list.Add((c, null, e.Message)); }
        }
        return list;
    }

    /// <summary>Desfaz tudo o que o Snow mudou na rede, na ordem inversa.</summary>
    public static string UndoAll()
    {
        var all = Changes();
        if (all.Count == 0) return "Nenhuma alteração de rede para desfazer.";
        var errors = new List<string>();
        var restartAdapters = new HashSet<string>();
        foreach (var c in Enumerable.Reverse(all))
        {
            try
            {
                switch (c.Kind)
                {
                    case "dns" when c.OldValue == "DHCP":
                        Ps($"Set-DnsClientServerAddress -InterfaceIndex {c.IfIndex} -ResetServerAddresses"); break;
                    case "dns":
                        Ps($"Set-DnsClientServerAddress -InterfaceIndex {c.IfIndex} -ServerAddresses ({string.Join(",", c.OldValue.Split(',').Select(Q))})"); break;
                    case "adv":
                        Ps($"Set-NetAdapterAdvancedProperty -Name {Q(c.Adapter)} -RegistryKeyword {Q(c.Key)} -RegistryValue {Q(c.OldValue)} -NoRestart");
                        restartAdapters.Add(c.Adapter); break;
                    case "pnp" when c.OldValue == "ausente":
                        Ps($"Remove-ItemProperty -Path {Q(c.Key)} -Name PnPCapabilities -ErrorAction SilentlyContinue"); break;
                    case "pnp":
                        Ps($"Set-ItemProperty -Path {Q(c.Key)} -Name PnPCapabilities -Value {int.Parse(c.OldValue)} -Type DWord"); break;
                    case "tcp" when c.OldValue.Length > 0:
                        var level = c.OldValue.ToLowerInvariant() switch { "highlyrestricted" => "highlyrestricted", "restricted" => "restricted", "disabled" => "disabled", "experimental" => "experimental", _ => "normal" };
                        ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "netsh.exe"), $"interface tcp set global autotuninglevel={level}", TimeSpan.FromSeconds(20)); break;
                }
            }
            catch (Exception e) { errors.Add($"{c.Kind} {c.Key}: {e.Message}"); }
        }
        foreach (var name in restartAdapters) try { Ps($"Restart-NetAdapter -Name {Q(name)}"); } catch { }
        FlushDns();
        if (errors.Count == 0) { Save([]); return $"{all.Count} alteração(ões) de rede desfeitas."; }
        return "Algumas não voltaram: " + string.Join("; ", errors);
    }
}
