using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Snow.App.Infrastructure;
using Snow.Core.Network;
using Snow.Platform.Network;
using Snow.Platform.Services;

namespace Snow.App.ViewModels;

public sealed record NetFindingRow(NetworkFinding F)
{
    public string Title => F.Title;
    public string Detail => F.Detail;
    public string? Action => F.Action;
    public bool HasAction => !string.IsNullOrEmpty(F.Action);
    public string Level => F.Level.ToString();
    public string? FixId => F.FixId;
    public bool CanFix => F.FixId is not null;
    public string FixLabel => F.FixId switch { { } id when id.StartsWith("dns:") => "Usar este DNS", "eee" => "Desligar economia", "powermgmt" => "Não permitir", "autotuning" => "Voltar ao padrão", _ => "Corrigir" };
}

public sealed record DnsRow(DnsResult R, bool Best)
{
    public string Name => R.Provider.Name;
    public string Servers => string.IsNullOrEmpty(R.Provider.Secondary) ? R.Provider.Primary : $"{R.Provider.Primary} · {R.Provider.Secondary}";
    public string Time => R.MedianMs > 0 ? $"{R.MedianMs:0} ms" : "sem resposta";
    public string Fails => R.Failures == 0 ? "sem falhas" : $"{R.Failures} falha(s) em {R.Queries}";
    public string Note => R.Current ? "Em uso agora" : R.Provider.Note;
    public bool CanUse => !R.Current && R.Provider.Id != "atual";
    public bool IsCurrent => R.Current;
    public double Bar => R.MedianMs <= 0 ? 0 : Math.Clamp(R.MedianMs, 1, 150);
}

public sealed class NetworkViewModel : ObservableObject
{
    private readonly ILog _log;
    private NetworkSnapshot? _snap;

    public NetworkViewModel(ILog log)
    {
        _log = log;
        AnalyzeCommand = new RelayCommand(async () => await AnalyzeAsync(), () => !IsBusy);
        FixCommand = new RelayCommand(async p => { if (p is NetFindingRow r && r.FixId is { } id) await FixAsync(id); }, _ => !IsBusy);
        UseDnsCommand = new RelayCommand(async p => { if (p is DnsRow d) await FixAsync("dns:" + d.R.Provider.Id); }, _ => !IsBusy);
        UndoCommand = new RelayCommand(async () =>
        {
            if (MessageBox.Show("Voltar a rede para como estava antes do Snow (DNS, economia de energia do adaptador, ajuste do TCP)?",
                    "Snow — Rede", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await RunAsync("Desfazendo alterações de rede", NetworkService.UndoAll);
        }, () => !IsBusy && HasChanges);
        FlushCommand = new RelayCommand(async () => await RunAsync("Limpando cache de DNS", NetworkService.FlushDns, reanalyze: false), () => !IsBusy);
        SpeedCommand = new RelayCommand(async () => await SpeedAsync(), () => !IsBusy);
        RefreshChanges();
    }

    public ICommand SpeedCommand { get; }
    public ObservableCollection<string> SpeedNotes { get; } = [];
    private SpeedResult? _speed;
    public bool HasSpeed => _speed is not null;
    public string DownText => _speed is null ? "–" : $"{_speed.DownloadMbps:0}";
    public string UpText => _speed is null ? "–" : $"{_speed.UploadMbps:0}";
    public string PingText => _speed is null ? "–" : $"{_speed.IdleMs:0}";
    public string LoadedText => _speed is null ? "" : $"Com download: {_speed.LoadedDownMs:0} ms · com upload: {_speed.LoadedUpMs:0} ms · variação parado {_speed.JitterMs:0.#} ms";
    public string Grade => _speed is null ? "–" : SpeedVerdict.Grade(_speed.BloatMs);
    public string SpeedInfo => _speed is null
        ? "Mede download, upload e ping nos servidores da Cloudflare (~25 s). Gasta dados conforme a velocidade do plano: cerca de 1 GB num plano de 1 Giga, 100 MB num de 100 Mega."
        : $"Servidor: {_speed.Server} · {_speed.BytesUsed / 1e6:0} MB usados · {DateTime.Now:HH:mm}";

    private async Task SpeedAsync()
    {
        IsBusy = true;
        Work.Start("Teste de velocidade", known: true);
        try
        {
            var progress = new Progress<(int step, string text, double mbps)>(p => Work.Report(p.step, 4, p.text, "etapas"));
            _speed = await SpeedTestService.RunAsync(progress);
            SpeedNotes.Clear();
            foreach (var l in SpeedVerdict.Explain(_speed)) SpeedNotes.Add(l);
            foreach (var n in new[] { nameof(HasSpeed), nameof(DownText), nameof(UpText), nameof(PingText), nameof(LoadedText), nameof(Grade), nameof(SpeedInfo) }) OnPropertyChanged(n);
            _log.Info($"Velocidade: {_speed.DownloadMbps:0} ↓ / {_speed.UploadMbps:0} ↑ Mbps, ping {_speed.IdleMs:0} ms, bufferbloat {Grade} (+{_speed.BloatMs:0} ms)");
            await Work.FinishAsync($"{_speed.DownloadMbps:0} Mbps de download, {_speed.UploadMbps:0} de upload, ping {_speed.IdleMs:0} ms.", 2000);
        }
        catch (Exception e) { Status = "Teste de velocidade falhou: " + e.Message; _log.Error("Velocidade: " + e.Message); Work.Hide(); }
        finally { IsBusy = false; }
    }

    public ICommand AnalyzeCommand { get; }
    public ICommand FixCommand { get; }
    public ICommand UseDnsCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand FlushCommand { get; }
    public ObservableCollection<NetFindingRow> Findings { get; } = [];
    public ObservableCollection<DnsRow> Dns { get; } = [];
    public WorkProgress Work { get; } = new();

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set { Set(ref _isBusy, value); CommandManager.InvalidateRequerySuggested(); } }

    private string _summary = "Clique em \"Analisar rede\". Em uns 20 segundos o Snow mede o adaptador, o Wi-Fi, o ping até o roteador e até a internet e a velocidade de 4 servidores DNS.";
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    private string _adapterText = "";
    public string AdapterText { get => _adapterText; set => Set(ref _adapterText, value); }
    private string _status = "";
    public string Status { get => _status; set => Set(ref _status, value); }
    private bool _hasChanges;
    public bool HasChanges { get => _hasChanges; set { Set(ref _hasChanges, value); OnPropertyChanged(nameof(ChangesText)); } }
    public string ChangesText => HasChanges
        ? $"{ChangeList.Count} alteração(ões) feitas pelo Snow. \"Desfazer\" volta todas ao valor anterior."
        : "Nenhuma alteração do Snow na rede. Tudo está como o Windows e o fabricante deixaram.";
    public bool HasResult => _snap is not null;

    public ObservableCollection<string> ChangeList { get; } = [];

    /// <summary>Lista as alterações e confere no Windows se cada uma continua valendo.</summary>
    private async void RefreshChanges()
    {
        List<(NetworkService.NetChange change, bool? ok, string now)> items;
        try { items = await Task.Run(NetworkService.VerifyAll); } catch { items = []; }
        ChangeList.Clear();
        foreach (var (c, ok, now) in items)
        {
            var mark = ok switch { true => "✓ Confirmado", false => "✗ Não está valendo", _ => "? Não deu para conferir" };
            ChangeList.Add($"{mark}: {NetworkChangeText.Describe(c.Kind, c.Adapter, c.Key, c.OldValue)}. Agora: {now} · aplicado em {c.AppliedUtc.ToLocalTime():dd/MM HH:mm}");
        }
        HasChanges = ChangeList.Count > 0;
        OnPropertyChanged(nameof(ChangesText));
    }

    public async Task AnalyzeAsync()
    {
        IsBusy = true;
        Work.Start("Analisando a rede", known: true);
        try
        {
            var progress = new Progress<(int done, int total, string step)>(p => Work.Report(p.done, p.total, p.step, "etapas"));
            _snap = await Task.Run(() => NetworkService.Collect(progress));
            var r = NetworkAnalyzer.Analyze(_snap);
            Findings.Clear();
            foreach (var f in r.Findings.OrderByDescending(f => f.Level)) Findings.Add(new NetFindingRow(f));
            Dns.Clear();
            foreach (var d in _snap.Dns.OrderBy(d => d.MedianMs <= 0 ? double.MaxValue : d.MedianMs)) Dns.Add(new DnsRow(d, r.BestDns?.Provider.Id == d.Provider.Id));
            var a = _snap.Adapter;
            AdapterText = a is null ? "Sem conexão." :
                $"{a.Name} · {a.Description} · {(a.Kind == LinkKind.Cabo ? "cabo" : a.Kind == LinkKind.WiFi ? "Wi-Fi" : "outro")} · DNS {string.Join(", ", a.Dns)}{(a.DnsFromDhcp ? " (do roteador)" : " (configurado)")}";
            Summary = r.Summary;
            OnPropertyChanged(nameof(HasResult));
            _log.Info($"Rede: {r.Summary}");
            Work.Hide();
        }
        catch (Exception e) { Summary = "Não foi possível analisar: " + e.Message; _log.Error("Rede: " + e); Work.Hide(); }
        finally { IsBusy = false; RefreshChanges(); }
    }

    private async Task FixAsync(string id)
    {
        var a = _snap?.Adapter;
        if (a is null) return;
        Func<string> work;
        string title;
        if (id.StartsWith("dns:") && NetworkCatalog.Get(id[4..]) is { } p)
        {
            if (MessageBox.Show($"Usar o DNS {p.Name} ({p.Primary} e {p.Secondary}) em {a.Name}?\n\nDá para voltar ao DNS anterior em \"Desfazer alterações de rede\".",
                    "Snow — Rede", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            title = $"Aplicando DNS {p.Name}"; work = () => NetworkService.ApplyDns(a, p);
        }
        else if (id == "eee")
        {
            if (MessageBox.Show("Desligar a economia de energia do adaptador?\n\nA conexão cai por 2 a 5 segundos enquanto o adaptador reinicia. Não faça isso no meio de uma partida.",
                    "Snow — Rede", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            title = "Desligando economia de energia do adaptador"; work = () => NetworkService.DisablePowerSaving(a);
        }
        else if (id == "powermgmt") { title = "Ajustando energia do adaptador"; work = () => NetworkService.DisableAdapterSleep(a); }
        else if (id == "autotuning") { title = "Voltando o TCP ao padrão"; work = () => NetworkService.ResetAutoTuning(_snap!.AutoTuning); }
        else return;
        await RunAsync(title, work);
    }

    private async Task RunAsync(string title, Func<string> work, bool reanalyze = true)
    {
        IsBusy = true;
        Work.Start(title, known: false);
        try
        {
            var msg = await Task.Run(work);
            Status = msg;
            _log.Info("Rede: " + msg);
            await Work.FinishAsync(msg, 1800);
        }
        catch (Exception e) { Status = "Falhou: " + e.Message; _log.Error("Rede: " + e.Message); Work.Hide(); }
        finally { IsBusy = false; RefreshChanges(); }
        if (reanalyze && _snap is not null) await AnalyzeAsync();
    }
}
