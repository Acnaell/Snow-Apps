using System.Collections.ObjectModel;
using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Snow.App.Infrastructure;
using Snow.Core.Hardware;
using Snow.Core.Recommendation;
using Snow.Core.Tweaks;
using Snow.Platform;
using Snow.Platform.Executors;
using Snow.Platform.Profiling;
using Snow.Platform.Services;

namespace Snow.App.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly OptimizationService _service;
    private readonly ILog _log = FileLog.Instance;
    private readonly StartupManager _startup = new(new WindowsRegistryStore());
    private HardwareProfile? _hw;

    public MainViewModel()
    {
        _service = OptimizationService.CreateDefault(_log);
        _log.Written += line => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            LogLines.Add(line);
            while (LogLines.Count > 2000) LogLines.RemoveAt(0);
            OnPropertyChanged(nameof(LogText));
        });

        RefreshCommand = new RelayCommand(async () => await RefreshAsync(), () => !IsBusy);
        ApplyCommand = new RelayCommand(async () => await ApplyAsync(), () => !IsBusy && _hw is not null && Tweaks.Any(t => t.IsSelected));
        CopyReportCommand = new RelayCommand(() => { if (_hw is not null) Clipboard.SetText(Report.ToText(_hw)); });
        RestoreCommand = new RelayCommand(async p => await RestoreAsync(p as BackupViewModel), p => !IsBusy && p is BackupViewModel { CanRestore: true });
        RestoreAllCommand = new RelayCommand(async () => await RestoreAsync(null), () => !IsBusy && Backups.Any(b => b.CanRestore));
        PurgeStandbyCommand = new RelayCommand(async () => await RunBusy("Esvaziando lista Standby…", () => { CleanupExecutor.PurgeStandbyList(); _log.Info("Lista Standby esvaziada manualmente."); }), () => !IsBusy);
        OpenSystemRestoreCommand = new RelayCommand(() => Start(Path.Combine(Environment.SystemDirectory, "rstrui.exe")));
        OpenDataFolderCommand = new RelayCommand(() => Start("explorer.exe", AppPaths.DataDir));
        RefreshStartupCommand = new RelayCommand(LoadStartup);
        ToggleThemeCommand = new RelayCommand(() => { ThemeManager.Toggle(); OnPropertyChanged(nameof(ThemeLabel)); OnPropertyChanged(nameof(ThemeIcon)); });
        SelectAllRecommendedCommand = new RelayCommand(() => BuildPlan(SelectedProfile?.Profile ?? OptimizationProfile.Desempenho));

        Games = new GamesViewModel(_service, _log, LoadBackups);
        Health = new HealthViewModel(_log);
        Maintenance = new MaintenanceViewModel(_log);
        Maintenance.Cleaned += () => Feedback.MarkUsed("Limpeza e manutenção");
        Feedback = new FeedbackViewModel(_log, SystemSummary);
        Network = new NetworkViewModel(_log);
        OpenFeedbackCommand = new RelayCommand(() => { Work.Hide(); Maintenance.Work.Hide(); NavigateRequested?.Invoke("feedback"); });
        Processes = new ProcessesViewModel(_log, _startup, LoadStartup);
        Monitor = new MonitorViewModel(_log);
        Bench = new BenchViewModel(_log);
        CanRun = new CanRunViewModel();
        Monitor.DiskHealth = () => Health.LastReport?.Data.Disks;
        Games.DiskHealth = () => Health.LastReport?.Data.Disks;
        Health.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(HealthViewModel.HasReport)) Monitor.RefreshUpgrades(); };
        _updater = new Snow.Platform.Updates.UpdateService(_log);
        _updater.CleanupOldFiles();
        UpdateCommand = new RelayCommand(async () => await InstallUpdateAsync(), () => UpdateAvailable && !IsBusy);
        CheckUpdatesCommand = new RelayCommand(async () => await CheckUpdatesAsync(manual: true), () => !IsBusy);
        if (AutoCheckUpdates) _ = CheckUpdatesAsync(manual: false);
        Profiles = new ObservableCollection<ProfileCardViewModel>(ProfileCardViewModel.All());
        LastResult.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasResult));
        IsAdmin = Elevation.IsAdministrator();
        LoadBackups();
        LoadStartup();
    }

    // ───────────── Estado geral ─────────────
    public bool IsAdmin { get; }
    public string Version => $"v{typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)}";
    public string ThemeLabel => ThemeManager.Current == AppTheme.Dark ? "Modo claro" : "Modo escuro";
    public string ThemeIcon => ThemeManager.Current == AppTheme.Dark ? "" : "";

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            Set(ref _isBusy, value);
            CommandManager.InvalidateRequerySuggested();
            if (value && !Work.Visible) Work.Start(BusyText, known: false);
            else if (!value && !Work.Done) Work.Hide();
        }
    }

    /// <summary>Painel de progresso grande no centro da janela.</summary>
    public WorkProgress Work { get; } = new();
    private string _busyText = "";
    public string BusyText { get => _busyText; set { Set(ref _busyText, value); if (!string.IsNullOrEmpty(value) && !Work.Done) Work.Title = value; } }
    private double _progress;
    public double Progress { get => _progress; set => Set(ref _progress, value); }

    // ───────────── Snow Gaming: jogos ─────────────
    public GamesViewModel Games { get; }
    public HealthViewModel Health { get; }
    public MaintenanceViewModel Maintenance { get; }
    public FeedbackViewModel Feedback { get; }
    public NetworkViewModel Network { get; }
    public ICommand OpenFeedbackCommand { get; }
    /// <summary>Pede à janela para trocar de página (ex.: "feedback").</summary>
    public event Action<string>? NavigateRequested;

    /// <summary>Versão do Snow, Windows e peças principais (sem nome de usuário, e-mail ou caminhos).</summary>
    private string SystemSummary()
    {
        var v = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "?";
        if (_hw is null) return $"Snow {v}";
        return $"Snow {v} · {_hw.Os.ProductName} build {_hw.Os.Build} · {_hw.Cpu.Name} · {_hw.PrimaryGpu?.Name ?? "sem GPU"} · {_hw.Memory.TotalGb:0} GB RAM";
    }
    public ProcessesViewModel Processes { get; }
    public MonitorViewModel Monitor { get; }
    public BenchViewModel Bench { get; }
    public CanRunViewModel CanRun { get; }

    // ───────────── Atualizações ─────────────
    private readonly Snow.Platform.Updates.UpdateService _updater;
    private Snow.Platform.Updates.UpdateCheck? _update;
    public ICommand UpdateCommand { get; }
    public ICommand CheckUpdatesCommand { get; }
    public bool UpdateAvailable => _update?.Available == true;
    public string UpdateText => _update?.Latest is { } l ? $"Snow {l.Tag} disponível" : "";

    private static readonly Snow.Platform.Executors.JsonStateStore Prefs = new();

    /// <summary>
    /// Verificar atualizações ao abrir (padrão: sim). É o único acesso automático à rede do Snow
    /// (uma consulta à API pública de releases do GitHub, sem dados do PC); a política de privacidade exige poder desligar.
    /// </summary>
    public bool AutoCheckUpdates
    {
        get => Prefs.Get("autoUpdateCheck") != "false";
        set { Prefs.Set("autoUpdateCheck", value ? "true" : "false"); OnPropertyChanged(); _log.Info($"Verificar atualizações ao abrir: {(value ? "ligado" : "desligado")}"); }
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (App.Options.ScreenshotDir is not null && !manual) return; // capturas do CI não dependem da rede
        _update = await _updater.CheckAsync();
        OnPropertyChanged(nameof(UpdateAvailable));
        OnPropertyChanged(nameof(UpdateText));
        CommandManager.InvalidateRequerySuggested();
        if (!manual) return;
        if (_update.Error is not null)
            MessageBox.Show($"Não foi possível verificar agora: {_update.Error}", "Snow", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (!_update.Available)
            MessageBox.Show($"Você já está na versão mais recente ({Version}).", "Snow", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task InstallUpdateAsync()
    {
        if (_update is not { Available: true, Latest: { } latest }) return;
        var notes = latest.Notes.Length > 600 ? latest.Notes[..600] + "…" : latest.Notes;
        if (MessageBox.Show($"Atualizar de {Version} para {latest.Tag}?\n\n{notes}\n\nO Snow baixa o pacote oficial do GitHub, confere o SHA-256 e reabre sozinho. Seus backups e configurações são mantidos.",
                "Snow — atualização", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        IsBusy = true; Progress = 0;
        try
        {
            var progress = new Progress<string>(t => BusyText = t);
            var exe = await _updater.InstallAsync(_update, progress);
            BusyText = "Reabrindo o Snow…";
            Snow.Platform.Updates.UpdateService.Relaunch(exe);
            Application.Current.Shutdown();
        }
        catch (Exception e)
        {
            _log.Error("Atualização falhou: " + e);
            MessageBox.Show($"A atualização não foi concluída e nada foi alterado:\n{e.Message}", "Snow", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsBusy = false; BusyText = ""; }
    }

    // ───────────── Diagnóstico ─────────────
    public ObservableCollection<SpecCard> Specs { get; } = [];
    public ObservableCollection<StatusRow> StatusRows { get; } = [];
    public ObservableCollection<InsightViewModel> InsightItems { get; } = [];
    private string _headline = "Analisando seu PC…";
    public string Headline { get => _headline; set => Set(ref _headline, value); }
    private string _recommendationText = "";
    public string RecommendationText { get => _recommendationText; set => Set(ref _recommendationText, value); }

    // ───────────── Otimização ─────────────
    public ObservableCollection<ProfileCardViewModel> Profiles { get; }
    public ObservableCollection<TweakItemViewModel> Tweaks { get; } = [];
    private ProfileCardViewModel? _selectedProfile;
    public ProfileCardViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set { if (Set(ref _selectedProfile, value) && value is not null) BuildPlan(value.Profile); }
    }
    private bool _createRestorePoint = true;
    public bool CreateRestorePoint { get => _createRestorePoint; set => Set(ref _createRestorePoint, value); }
    public string SelectionSummary
    {
        get
        {
            var sel = Tweaks.Where(t => t.IsSelected).ToList();
            var done = Tweaks.Count(t => t.IsAlreadyApplied && t.Definition.Profiles.Contains(SelectedProfile?.Profile ?? OptimizationProfile.Desempenho));
            var undone = Tweaks.Count(t => t.WasUndone);
            return $"{sel.Count} ajuste(s) selecionado(s)" +
                   (done > 0 ? $" · {done} já aplicado(s)" : "") +
                   (undone > 0 ? $" · {undone} desfeito(s) pelo Windows" : "") +
                   (sel.Any(t => t.RequiresReboot) ? " · requer reiniciar" : "") +
                   (sel.Any(t => t.Irreversible) ? " · inclui limpeza (irreversível)" : "");
        }
    }
    public ObservableCollection<ResultLine> LastResult { get; } = [];
    public bool HasResult => LastResult.Count > 0;

    // ───────────── Inicialização / Restaurar / Log ─────────────
    public ObservableCollection<StartupItemViewModel> StartupItems { get; } = [];
    public ObservableCollection<BackupViewModel> Backups { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];
    public string LogText => string.Join(Environment.NewLine, LogLines);

    public ICommand RefreshCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand CopyReportCommand { get; }
    public ICommand RestoreCommand { get; }
    public ICommand RestoreAllCommand { get; }
    public ICommand PurgeStandbyCommand { get; }
    public ICommand OpenSystemRestoreCommand { get; }
    public ICommand OpenDataFolderCommand { get; }
    public ICommand RefreshStartupCommand { get; }
    public ICommand ToggleThemeCommand { get; }
    public ICommand SelectAllRecommendedCommand { get; }

    // ───────────── Lógica ─────────────
    public async Task RefreshAsync()
    {
        IsBusy = true; BusyText = "Lendo hardware (CPU, GPU, RAM, discos, Windows)…";
        try
        {
            _hw = await Task.Run(HardwareProfiler.Collect);
            FillDiagnostics(_hw);
            Monitor.Hardware = _hw;
            var rec = RecommendationEngine.Recommend(_hw);
            foreach (var p in Profiles) p.IsRecommended = p.Profile == rec.Profile;
            SelectedProfile = Profiles.First(p => p.Profile == rec.Profile);
            BuildPlan(rec.Profile);
            _log.Info($"Diagnóstico concluído: {_hw.Cpu.Name} · {_hw.PrimaryGpu?.Name} ({Report.Gb(_hw.PrimaryGpu?.VramBytes ?? 0)}) · {_hw.Os.FriendlyName}");
            foreach (var w in _hw.CollectionWarnings) _log.Info("Aviso de coleta: " + w);
            BusyText = "Snow Health: lendo discos e registros de eventos…";
            await Health.LoadAsync();
            Maintenance.Drives = Health.LastReport?.Data.DriveCare;
            if (App.Options.ScreenshotDir is null) _ = Maintenance.ScanAsync();
            BusyText = "Procurando jogos instalados…";
            await Games.LoadAsync(_hw);
            Bench.Init(_hw, Health.LastReport?.Data.Disks);
            CanRun.Load(_hw, Games.Games.Select(g => g.Report.Game.Id));
            Monitor.RefreshUpgrades();
        }
        catch (Exception e)
        {
            _log.Error("Diagnóstico falhou: " + e);
            Headline = "Não foi possível concluir o diagnóstico. Veja o Log.";
        }
        finally { IsBusy = false; BusyText = ""; }
    }

    private void FillDiagnostics(HardwareProfile hw)
    {
        Headline = $"{(hw.State.IsLaptop ? "Notebook" : "Desktop")} · {hw.Os.FriendlyName}";
        Specs.Clear();
        var c = hw.Cpu; var m = hw.Memory; var g = hw.PrimaryGpu;
        Specs.Add(new("", "Processador", c.Name, $"{Report.CpuArch(c)}\n{c.PhysicalCores} núcleos · {c.LogicalProcessors} threads · virtualização {(c.VirtualizationFirmwareEnabled || c.HypervisorPresent ? "ativa" : "desativada")}"));
        Specs.Add(new("", "Placa de vídeo", g?.Name ?? "Não detectada",
            g is null ? "" : $"{Report.Gb(g.VramBytes)} VRAM · driver {g.DriverVersionFriendly}\n{(g.IsDiscrete ? "Dedicada" : g.IsVirtual ? "Adaptador virtual" : "Integrada")}{(g.SupportsHags ? " · suporta HAGS" : "")}" +
                        (hw.Gpus.Count > 1 ? $"\n+ {string.Join(", ", hw.Gpus.Where(x => x != g).Select(x => x.Name))}" : "")));
        Specs.Add(new("", "Memória RAM", $"{Report.Gb(m.TotalBytes)} {(m.Type == "Desconhecido" ? "" : m.Type)}".Trim(),
            $"{Report.Speed(m)} · {ChannelText(m)} · {m.Modules.Count} módulo(s)\n{m.UsedPercent:0}% em uso agora"));
        var sys = hw.Storage.SystemDisk;
        Specs.Add(new("", "Armazenamento", sys is null ? "Desconhecido" : $"{sys.Kind.Label()} (Windows)",
            string.Join("\n", hw.Storage.Disks.Select(d => $"{string.Join(",", d.DriveLetters.Select(l => l + ":"))} {d.Kind.Label()} · {Report.Gb(d.SizeBytes)} · {d.Model}"))
            + (hw.Storage.GameLibraries.Count > 0 ? $"\nJogos: {string.Join(" | ", hw.Storage.GameLibraries)}" : "")));

        StatusRows.Clear();
        var s = hw.State;
        StatusRows.Add(new("Plano de energia", s.ActivePowerPlanName, !s.ActivePowerPlanGuid.StartsWith("a1841308", StringComparison.OrdinalIgnoreCase)));
        StatusRows.Add(new("Modo de Jogo", s.GameMode.Label(), s.GameMode != TriState.Off));
        StatusRows.Add(new("HAGS (agendamento de GPU)", s.Hags.Label(), s.Hags == TriState.On || g is not { SupportsHags: true }));
        if (hw.Os.IsWindows11) StatusRows.Add(new("Otimizações para jogos em janela", s.WindowedGameOptimizations.Label(), s.WindowedGameOptimizations != TriState.Off));
        StatusRows.Add(new("Gravação em 2º plano (Game DVR)", s.GameDvrBackgroundRecording.Label(), s.GameDvrBackgroundRecording != TriState.On));
        StatusRows.Add(new("Integridade de memória (HVCI)", s.MemoryIntegrity.Label(), true));
        StatusRows.Add(new("SysMain / Telemetria", $"{s.SysMainStart} / {s.DiagTrackStart}", true));

        InsightItems.Clear();
        foreach (var i in Insights.Analyze(hw)) InsightItems.Add(new InsightViewModel(i));

        var rec = RecommendationEngine.Recommend(hw);
        RecommendationText = $"Recomendado: {rec.Profile.Label()}\n" + string.Join("\n", rec.Reasons.Select(r => "• " + r));
    }

    private static string ChannelText(MemoryInfo m) => m.Channels switch
    {
        MemoryChannelMode.Single => "single channel",
        MemoryChannelMode.Dual => "dual channel",
        MemoryChannelMode.Quad => "quad channel",
        _ => "canais desconhecidos",
    } + (m.ChannelsEstimated && m.Channels != MemoryChannelMode.Unknown ? " (estimado)" : "");

    private void BuildPlan(OptimizationProfile profile)
    {
        if (_hw is null) return;
        var plan = RecommendationEngine.BuildPlan(_hw, profile);
        Dictionary<string, TweakState> states = [];
        try { states = _service.States(plan.Items.Select(i => i.Definition)); } catch (Exception e) { _log.Error("Estado dos ajustes: " + e.Message); }
        Tweaks.Clear();
        foreach (var p in plan.Items) Tweaks.Add(new TweakItemViewModel(p, OnTweakChanged, states.GetValueOrDefault(p.Definition.Id)));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private void OnTweakChanged(TweakItemViewModel changed)
    {
        // Ajustes do mesmo grupo (ex.: planos de energia) são mutuamente exclusivos.
        if (changed.IsSelected && changed.Definition.Group is { } g)
            foreach (var other in Tweaks.Where(t => t != changed && t.Definition.Group == g && t.IsSelected))
                other.SetSelectedSilently(false);
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private async Task ApplyAsync()
    {
        if (_hw is null || SelectedProfile is null) return;
        var plan = RecommendationEngine.BuildPlan(_hw, SelectedProfile.Profile)
            .WithSelection(Tweaks.Where(t => t.IsSelected).Select(t => t.Id));
        var list = string.Join("\n", plan.Selected.Select(t => "• " + t.Definition.Title));
        var msg = $"Aplicar {plan.Selected.Count()} ajuste(s) do perfil {SelectedProfile.Title}?\n\n{list}\n\n" +
                  "Um backup de cada valor original será salvo e você pode reverter tudo na aba Restaurar." +
                  (CreateRestorePoint ? "\nUm ponto de restauração do Windows também será criado." : "");
        if (MessageBox.Show(msg, "Snow — confirmar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        Work.Start($"Aplicando {plan.Selected.Count()} melhoria(s)", known: true, step: "Preparando backup dos valores originais…");
        IsBusy = true; Progress = 0; LastResult.Clear();
        var finished = false;
        try
        {
            var progress = new Progress<ProgressInfo>(p =>
            {
                Progress = p.Total == 0 ? 100 : 100.0 * p.Done / p.Total;
                Work.Report(p.Done, p.Total, p.Message, "melhorias");
            });
            var rp = CreateRestorePoint;
            var session = await Task.Run(() => _service.Apply(plan, new ApplyOptions(rp), progress));
            ShowResult(session);
            Feedback.MarkUsed("Otimizar o Windows");
            var ok = session.Tweaks.Count(t => t.Status is TweakStatus.Applied or TweakStatus.PartiallyApplied);
            var bad = session.Tweaks.Count(t => t.Status == TweakStatus.Failed);
            _ = Work.FinishAsync($"{ok} melhoria(s) aplicada(s)" + (bad > 0 ? $", {bad} com falha (veja o resultado)" : "") + ". Dá para desfazer em Restaurar.");
            finished = true;
            LoadBackups();
            LoadStartup();
            await RefreshDiagnosticsOnlyAsync();
            BuildPlan(SelectedProfile.Profile);
            if (plan.RequiresReboot &&
                MessageBox.Show("Alguns ajustes (HAGS) só valem após reiniciar. Reiniciar agora?", "Snow", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                Start("shutdown.exe", "/r /t 5 /c \"Snow: concluindo otimizações\"");
        }
        catch (Exception e)
        {
            _log.Error("Aplicação falhou: " + e);
            Work.Hide();
            MessageBox.Show(e.Message, "Snow — erro", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsBusy = false; BusyText = ""; if (!finished) Work.Hide(); }
    }

    private async Task RefreshDiagnosticsOnlyAsync()
    {
        try
        {
            var hw = await Task.Run(HardwareProfiler.Collect);
            _hw = hw;
            FillDiagnostics(hw);
            Monitor.Hardware = hw;
        }
        catch (Exception e) { _log.Error(e.Message); }
    }

    private void ShowResult(BackupSession s)
    {
        Brush B(string key) => (Brush)Application.Current.FindResource(key);
        LastResult.Clear();
        LastResult.Add(new($"Backup {s.Id} · ponto de restauração: {s.RestorePoint ?? "não solicitado"}", B("MutedBrush")));
        foreach (var t in s.Tweaks)
        {
            var (icon, brush) = t.Status switch
            {
                TweakStatus.Applied => ("✔", B("GoodBrush")),
                TweakStatus.PartiallyApplied => ("◐", B("GoodBrush")),
                TweakStatus.Skipped => ("↷", B("MutedBrush")),
                _ => ("✖", B("BadBrush")),
            };
            LastResult.Add(new($"{icon} {t.Title}" + (t.Status is TweakStatus.Skipped or TweakStatus.Failed ? $" — {t.Messages.LastOrDefault()?.Split('—').Last().Trim()}" : ""), brush));
        }
    }

    private async Task RestoreAsync(BackupViewModel? b)
    {
        var what = b is null ? "TODAS as otimizações ativas" : $"o backup {b.Title}";
        if (MessageBox.Show($"Reverter {what} para os valores originais?", "Snow — restaurar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var n = 0;
        await RunBusy("Restaurando valores originais…", () =>
        {
            n = b is null ? _service.RestoreAll() : _service.Restore(b.Session);
            _log.Info($"{n} alteração(ões) revertida(s).");
        });
        _ = Work.FinishAsync($"{n} valor(es) voltaram ao original.");
        LoadBackups();
        LoadStartup();
        await RefreshDiagnosticsOnlyAsync();
        BuildPlan(SelectedProfile?.Profile ?? OptimizationProfile.Desempenho);
    }

    private async Task RunBusy(string text, Action work)
    {
        Work.Start(text, known: false);
        IsBusy = true; BusyText = text;
        try { await Task.Run(work); }
        catch (Exception e)
        {
            _log.Error(e.ToString());
            MessageBox.Show(e.Message, "Snow — erro", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsBusy = false; BusyText = ""; }
    }

    private void LoadBackups()
    {
        Backups.Clear();
        foreach (var s in _service.Backups.List()) Backups.Add(new BackupViewModel(s));
    }

    private void LoadStartup()
    {
        StartupItems.Clear();
        try
        {
            foreach (var i in _startup.List().OrderByDescending(i => TweakCatalog.KnownHeavyStartup.Any(p => i.Name.Contains(p, StringComparison.OrdinalIgnoreCase))).ThenBy(i => i.Name))
                StartupItems.Add(new StartupItemViewModel(i, _startup, _log));
        }
        catch (Exception e) { _log.Error("Inicialização: " + e.Message); }
    }

    private static void Start(string file, string? args = null)
    {
        try { Process.Start(new ProcessStartInfo(file, args ?? "") { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show(e.Message, "Snow", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}
