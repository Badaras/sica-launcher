using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using SicaLauncher.Dialogs;
using SicaLauncher.Models;
using SicaLauncher.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;

namespace SicaLauncher;

public partial class MainWindow : Window
{
    private LauncherConfig _config = new();
    private EnvironmentReport _report = new();
    private readonly ProcessRunner _runner = new();
    private readonly DispatcherTimer _liveTimer;
    private List<DbProfile> _savedProfiles = new();

    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _tailCts;
    private bool _isBusy;
    private bool _suppressPathEvents = true;
    private bool _promptedMissingOnStartup;

    private static readonly Brush BrushOk = new SolidColorBrush(Color.FromRgb(16, 185, 129));
    private static readonly Brush BrushOkText = new SolidColorBrush(Color.FromRgb(52, 211, 153));
    private static readonly Brush BrushOkBg = new SolidColorBrush(Color.FromRgb(11, 38, 29));
    private static readonly Brush BrushOkBorder = new SolidColorBrush(Color.FromArgb(90, 16, 185, 129));

    private static readonly Brush BrushWarn = new SolidColorBrush(Color.FromRgb(245, 158, 11));
    private static readonly Brush BrushWarnText = new SolidColorBrush(Color.FromRgb(251, 191, 36));
    private static readonly Brush BrushWarnBg = new SolidColorBrush(Color.FromRgb(43, 30, 10));
    private static readonly Brush BrushWarnBorder = new SolidColorBrush(Color.FromArgb(95, 245, 158, 11));

    private static readonly Brush BrushErr = new SolidColorBrush(Color.FromRgb(239, 68, 68));
    private static readonly Brush BrushErrText = new SolidColorBrush(Color.FromRgb(248, 113, 113));
    private static readonly Brush BrushErrBg = new SolidColorBrush(Color.FromRgb(45, 16, 21));
    private static readonly Brush BrushErrBorder = new SolidColorBrush(Color.FromArgb(100, 239, 68, 68));

    private static readonly Brush BrushInfo = new SolidColorBrush(Color.FromRgb(56, 189, 248));
    private static readonly Brush BrushInfoBg = new SolidColorBrush(Color.FromRgb(13, 34, 52));
    private static readonly Brush BrushInfoBorder = new SolidColorBrush(Color.FromArgb(90, 56, 189, 248));

    private static readonly Brush BrushMuted = new SolidColorBrush(Color.FromRgb(100, 116, 139));
    private static readonly Brush BrushRaw = new SolidColorBrush(Color.FromRgb(203, 213, 225));
    private static readonly Brush BrushSync = new SolidColorBrush(Color.FromRgb(34, 211, 238));
    private static readonly Brush BrushPillNeutralBorder = new SolidColorBrush(Color.FromRgb(38, 52, 73));
    private static readonly Brush BrushButtonNeutralBorder = new SolidColorBrush(Color.FromRgb(36, 50, 71));

    public MainWindow()
    {
        InitializeComponent();
        WindowThemeHelper.ApplyDarkTitleBar(this);

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _liveTimer.Tick += (_, _) => UpdateLiveStatusOnly();

        Loaded += async (_, _) =>
        {
            _config = LauncherConfig.Load();
            _suppressPathEvents = true;
            ChkVsCodeTerminal.IsChecked = _config.RunWildFlyInVsCodeTerminal;
            _suppressPathEvents = false;

            var exeDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (EnvironmentDetector.TryResolveSicaProject(exeDir, out var localWs, out _))
                _config.WorkspaceRoot = localWs;

            Log("INFO", $"SICA Launcher v2.3 iniciado em: {exeDir}");
            await RescanAsync();
            _liveTimer.Start();

            // Se o colega já usa o Painel VS Code numa versão anterior, atualiza automaticamente na abertura!
            if (!string.IsNullOrWhiteSpace(_report.VsCodeCmdPath) && VsCodeBridgeInstaller.HasOlderVersionInstalled())
            {
                Log("INFO", $"Versão antiga do Painel VS Code detectada — atualizando automaticamente para v{VsCodeBridgeInstaller.ExtensionVersion}...");
                bool upgraded = false;
                await RunManagedTaskAsync($"Atualizando Painel VS Code para v{VsCodeBridgeInstaller.ExtensionVersion}...", async ct =>
                {
                    upgraded = await VsCodeBridgeInstaller.EnsureInstalledAsync(_report.VsCodeCmdPath, _runner, Log, ct, forceReinstall: true);
                });
                if (upgraded)
                {
                    Log("OK", $"Painel VS Code atualizado para v{VsCodeBridgeInstaller.ExtensionVersion}! Se o VS Code já estiver aberto, aperte Ctrl+Shift+P → Developer: Reload Window.");
                }
            }

            if (!_promptedMissingOnStartup)
            {
                _promptedMissingOnStartup = true;
                var missing = GetMissingOfficialTools();
                if (missing.Count > 0)
                    await PromptAndDownloadToolsAsync(missing);
            }
        };

        Closing += (_, _) =>
        {
            _liveTimer.Stop();
            _tailCts?.Cancel();
            _activeCts?.Cancel();
            _runner.StopAutoSync();
        };
    }

    // ==================== LOGGING & PROGRESS ====================

    private void Log(string level, string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var color = level switch
            {
                "OK" => BrushOkText,
                "WARN" => BrushWarnText,
                "ERR" => BrushErrText,
                "INFO" => BrushInfo,
                "SYNC" => BrushSync,
                _ => BrushRaw
            };

            var prefix = level == "RAW" ? "" : $"[{DateTime.Now:HH:mm:ss}] [{level}] ";
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 1) };
            if (!string.IsNullOrEmpty(prefix))
                p.Inlines.Add(new Run(prefix) { Foreground = color, FontWeight = FontWeights.SemiBold });
            p.Inlines.Add(new Run(message) { Foreground = level == "RAW" ? BrushRaw : color });

            ConsoleDoc.Blocks.Add(p);

            while (ConsoleDoc.Blocks.Count > 1200)
                ConsoleDoc.Blocks.Remove(ConsoleDoc.Blocks.FirstBlock);

            ConsoleBox.ScrollToEnd();
        });
    }

    private void SetDownloadProgress(bool visible, int percent = 0, string text = "")
    {
        Dispatcher.BeginInvoke(() =>
        {
            DownloadProgressBarPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            PrgDownload.Value = percent;
            TxtDownloadProgress.Text = text;
        });
    }

    // ==================== DETECTION & UI UPDATE ====================

    private async Task RescanAsync()
    {
        SetBusy(true, "Escaneando ambiente...");
        try
        {
            _report = await EnvironmentDetector.DetectAllAsync(_config);

            if (!string.IsNullOrWhiteSpace(_report.WorkspaceRoot)) _config.WorkspaceRoot = _report.WorkspaceRoot;
            if (!string.IsNullOrWhiteSpace(_report.Jdk8Path)) _config.Jdk8Path = _report.Jdk8Path;
            if (!string.IsNullOrWhiteSpace(_report.MavenPath)) _config.MavenPath = _report.MavenPath;
            if (!string.IsNullOrWhiteSpace(_report.WildFlyPath)) _config.WildFlyPath = _report.WildFlyPath;
            if (!string.IsNullOrWhiteSpace(_report.VsCodeCmdPath)) _config.VsCodePath = _report.VsCodeCmdPath;
            _config.Save();

            ApplyReportToUi();
            Log("INFO", $"Diagnóstico concluído — Projeto: {(_report.ProjectCheck.Level == CheckLevel.Ok ? "OK" : "Pendente")} | JDK 8: {(string.IsNullOrEmpty(_report.Jdk8Version) ? "Ausente" : _report.Jdk8Version)} | Maven: {(string.IsNullOrEmpty(_report.MavenVersion) ? "Ausente" : _report.MavenVersion)} | WildFly: {(string.IsNullOrEmpty(_report.WildFlyPath) ? "Ausente" : $"HTTP :{_report.HttpPort}")}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ApplyReportToUi()
    {
        _suppressPathEvents = true;
        try
        {
            TxtExeDir.Text = $"Launcher: {_report.ExeDirectory}";

            TxtProjectPath.Text = _report.WorkspaceRoot;
            ApplyCard(AccentProject, BadgeProject, SummaryProject, DetailProject, _report.ProjectCheck);

            TxtJdk8Path.Text = _report.Jdk8Path;
            ApplyCard(AccentJdk8, BadgeJdk8, SummaryJdk8, DetailJdk8, _report.Jdk8Check);
            BtnDownloadJdk8.Visibility = _report.Jdk8Check.Level == CheckLevel.Error ? Visibility.Visible : Visibility.Collapsed;

            TxtMavenPath.Text = _report.MavenPath;
            ApplyCard(AccentMaven, BadgeMaven, SummaryMaven, DetailMaven, _report.MavenCheck);
            BtnDownloadMaven.Visibility = _report.MavenCheck.Level == CheckLevel.Error ? Visibility.Visible : Visibility.Collapsed;

            TxtWildFlyPath.Text = _report.WildFlyPath;
            ApplyCard(AccentWildFly, BadgeWildFly, SummaryWildFly, DetailWildFly, _report.WildFlyCheck);
            BtnDownloadWildFly.Visibility = _report.WildFlyCheck.Level == CheckLevel.Error ? Visibility.Visible : Visibility.Collapsed;
            BtnConfigSicaDS.Visibility = !string.IsNullOrWhiteSpace(_report.WildFlyPath) ? Visibility.Visible : Visibility.Collapsed;
            BtnConfigSicaDS.BorderBrush = _report.HasSicaDS ? new SolidColorBrush(Color.FromRgb(99, 102, 241)) : BrushWarn;
            TxtConfigSicaDS.Text = _report.HasSicaDS ? "Editar Banco" : "Configurar SicaDS";

            TxtDbPill.Text = string.IsNullOrWhiteSpace(_report.CurrentDbName)
                ? (_report.HasSicaDS ? "SicaDS OK" : "Banco: Pendente")
                : _report.CurrentDbName;
            BtnDbPill.Visibility = !string.IsNullOrWhiteSpace(_report.WildFlyPath) ? Visibility.Visible : Visibility.Collapsed;

            ApplyCard(AccentVsCode, BadgeVsCode, SummaryVsCode, DetailVsCode, _report.VsCodeCheck);
            BtnDownloadVsCode.Visibility = string.IsNullOrWhiteSpace(_report.VsCodeCmdPath) ? Visibility.Visible : Visibility.Collapsed;
            BtnInstallPanel.Visibility = !string.IsNullOrWhiteSpace(_report.VsCodeCmdPath) ? Visibility.Visible : Visibility.Collapsed;

            bool panelInstalled = VsCodeBridgeInstaller.IsInstalled();
            bool panelOutdated = VsCodeBridgeInstaller.HasOlderVersionInstalled();
            TxtInstallPanel.Text = panelInstalled ? "Painel v2.3 OK" : (panelOutdated ? "Atualizar v2.3" : "Instalar Painel");
            TxtBadgeVsCodePanel.Text = panelInstalled ? "v2.3 OK" : (panelOutdated ? "Atualizar → v2.3" : "v2.3");

            ApplyCard(AccentSetup, BadgeSetup, SummarySetup, DetailSetup, _report.WorkspaceSetupCheck);

            RefreshQuickDbCard();
            UpdateLivePills();
        }
        finally
        {
            _suppressPathEvents = false;
        }
    }

    private void RefreshQuickDbCard()
    {
        bool hasWf = !string.IsNullOrWhiteSpace(_report.WildFlyPath);
        CardQuickDb.Visibility = hasWf ? Visibility.Visible : Visibility.Collapsed;
        if (!hasWf) return;

        TxtQuickDbActive.Text = string.IsNullOrWhiteSpace(_report.CurrentDbName)
            ? (_report.HasSicaDS ? "Ativo: SicaDS configurado" : "Ativo: SicaDS não configurado")
            : $"Ativo: {_report.CurrentDbName}";

        _savedProfiles = DbProfileStore.LoadAll();
        CmbDbProfiles.Items.Clear();

        if (_savedProfiles.Count == 0)
        {
            CmbDbProfiles.Items.Add("Nenhum perfil salvo — clique em Configurar");
            CmbDbProfiles.SelectedIndex = 0;
            CmbDbProfiles.IsEnabled = false;
            return;
        }

        CmbDbProfiles.IsEnabled = true;
        int activeIdx = 0;
        for (int i = 0; i < _savedProfiles.Count; i++)
        {
            var p = _savedProfiles[i];
            bool isCurrent =
                !string.IsNullOrWhiteSpace(_report.CurrentDbUrl) &&
                string.Equals(p.Settings.ConnectionUrl, _report.CurrentDbUrl, StringComparison.OrdinalIgnoreCase);

            var label = string.IsNullOrWhiteSpace(p.Settings.DatabaseName) ||
                        string.Equals(p.Name, p.Settings.DatabaseName, StringComparison.OrdinalIgnoreCase)
                ? p.Name
                : $"{p.Name} ({p.Settings.DatabaseName})";

            CmbDbProfiles.Items.Add(isCurrent ? $"● {label}" : label);
            if (isCurrent) activeIdx = i;
        }

        CmbDbProfiles.SelectedIndex = activeIdx;
    }

    private static void ApplyCard(Border accent, Border badge, TextBlock summary, TextBlock detail, CheckItem item)
    {
        var (accentBrush, textBrush, bgBrush, borderBrush) = item.Level switch
        {
            CheckLevel.Ok => (BrushOk, BrushOkText, BrushOkBg, BrushOkBorder),
            CheckLevel.Warning => (BrushWarn, BrushWarnText, BrushWarnBg, BrushWarnBorder),
            CheckLevel.Error => (BrushErr, BrushErrText, BrushErrBg, BrushErrBorder),
            _ => (BrushInfo, BrushInfo, BrushInfoBg, BrushInfoBorder)
        };

        accent.Background = accentBrush;
        badge.Background = bgBrush;
        badge.BorderBrush = borderBrush;
        summary.Text = string.IsNullOrWhiteSpace(item.Summary)
            ? (item.Level == CheckLevel.Ok ? "Pronto" : item.Level == CheckLevel.Warning ? "Atenção" : "Pendente")
            : item.Summary;
        summary.Foreground = textBrush;
        detail.Text = item.Detail;
    }

    private void UpdateLiveStatusOnly()
    {
        if (string.IsNullOrWhiteSpace(_report.WildFlyPath)) return;
        Task.Run(() =>
        {
            EnvironmentDetector.RefreshLiveStatus(_report);
            Dispatcher.BeginInvoke(UpdateLivePills);
        });
    }

    private void UpdateLivePills()
    {
        if (_report.IsWildFlyRunning)
        {
            DotWildFly.Fill = BrushOk;
            TxtWildFlyStatus.Text = "WildFly: Rodando";
            TxtWildFlyStatus.Foreground = BrushOkText;
            PillWildFly.Background = BrushOkBg;
            PillWildFly.BorderBrush = BrushOkBorder;
        }
        else
        {
            DotWildFly.Fill = BrushMuted;
            TxtWildFlyStatus.Text = "WildFly: Parado";
            TxtWildFlyStatus.Foreground = BrushRaw;
            PillWildFly.Background = new SolidColorBrush(Color.FromRgb(19, 27, 42));
            PillWildFly.BorderBrush = BrushPillNeutralBorder;
        }

        TxtDebugStatus.Text = $"Debug :{_report.DebugPort}";
        TxtDebugStatus.Foreground = _report.IsDebugPortListening ? BrushWarnText : BrushMuted;
        PillDebug.Background = _report.IsDebugPortListening ? BrushWarnBg : new SolidColorBrush(Color.FromRgb(19, 27, 42));
        PillDebug.BorderBrush = _report.IsDebugPortListening ? BrushWarnBorder : BrushPillNeutralBorder;

        TxtHttpPill.Text = $"HTTP :{_report.HttpPort}";
        TxtDeployStatus.Text = $"Deploy: {_report.DeployMarkerState}";
        TxtDeployStatus.Foreground = _report.DeployMarkerState.Contains(".deployed")
            ? BrushOkText
            : (_report.DeployMarkerState.Contains(".failed") ? BrushErrText : BrushMuted);

        TxtAutoSync.Text = _runner.IsAutoSyncRunning ? "Auto-Sync: ON" : "Auto-Sync: OFF";
        BtnAutoSync.BorderBrush = _runner.IsAutoSyncRunning ? BrushOk : BrushButtonNeutralBorder;
        IconAutoSyncPath.Stroke = _runner.IsAutoSyncRunning ? BrushOkText : new SolidColorBrush(Color.FromRgb(148, 163, 184));

        UpdateButtonsEnabled();
    }

    private void SetBusy(bool busy, string? taskLabel = null)
    {
        _isBusy = busy;
        TxtRunningTask.Text = busy ? (taskLabel ?? "Executando...") : "";
        PillRunningTask.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BtnCancelTask.IsEnabled = busy && _activeCts != null;
        UpdateButtonsEnabled();
    }

    private void UpdateButtonsEnabled()
    {
        bool ready = _report.CoreToolsReady;
        bool hasWf = !string.IsNullOrWhiteSpace(_report.WildFlyPath);

        BtnRescan.IsEnabled = !_isBusy;
        BtnDownloadMenu.IsEnabled = !_isBusy;
        BtnAutoSetup.IsEnabled = !_isBusy;
        BtnLaunchAll.IsEnabled = !_isBusy && ready;

        BtnStartWildFly.IsEnabled = !_isBusy && ready && !_report.IsWildFlyRunning;
        BtnStopWildFly.IsEnabled = !_isBusy && ready && _report.IsWildFlyRunning;
        BtnBuild.IsEnabled = !_isBusy && ready;
        BtnDeploy.IsEnabled = !_isBusy && ready;
        BtnRedeploy.IsEnabled = !_isBusy && ready;
        BtnAutoSync.IsEnabled = ready;
        BtnTestDS.IsEnabled = !_isBusy && ready && _report.IsWildFlyRunning;
        BtnCleanServer.IsEnabled = !_isBusy && ready && !_report.IsWildFlyRunning;
        BtnMetamodelo.IsEnabled = !_isBusy && ready;

        BtnOpenVsCode.IsEnabled = !string.IsNullOrWhiteSpace(_report.WorkspaceRoot) && !string.IsNullOrWhiteSpace(_report.VsCodeCmdPath);
        BtnInstallPanel.IsEnabled = !_isBusy && !string.IsNullOrWhiteSpace(_report.VsCodeCmdPath);
        BtnExportToVsCode.IsEnabled = !_isBusy && !string.IsNullOrWhiteSpace(_report.VsCodeCmdPath);
        BtnOpenBrowser.IsEnabled = hasWf;
        BtnOpenLogs.IsEnabled = hasWf;
        BtnDbPill.IsEnabled = !_isBusy && hasWf;
        BtnQuickSwitchDb.IsEnabled = !_isBusy && hasWf && _savedProfiles.Count > 0;
        BtnQuickConfigDb.IsEnabled = !_isBusy && hasWf;
    }

    private async Task RunManagedTaskAsync(string title, Func<CancellationToken, Task> action)
    {
        if (_isBusy) return;
        _activeCts = new CancellationTokenSource();
        SetBusy(true, title);
        try
        {
            await action(_activeCts.Token);
        }
        catch (OperationCanceledException)
        {
            Log("WARN", $"{title} cancelado.");
        }
        catch (Exception ex)
        {
            Log("ERR", $"Erro em {title}: {ex.Message}");
        }
        finally
        {
            SetDownloadProgress(false);
            _activeCts?.Dispose();
            _activeCts = null;
            SetBusy(false);
            await RescanAsync();
        }
    }

    // ==================== OFFICIAL DOWNLOAD FLOW ====================

    private List<OfficialToolInfo> GetMissingOfficialTools()
    {
        var list = new List<OfficialToolInfo>();
        if (_report.Jdk8Check.Level == CheckLevel.Error) list.Add(OfficialDownloader.Jdk8Tool);
        if (_report.MavenCheck.Level == CheckLevel.Error) list.Add(OfficialDownloader.MavenTool);
        if (_report.WildFlyCheck.Level == CheckLevel.Error) list.Add(OfficialDownloader.WildFlyTool);
        if (string.IsNullOrWhiteSpace(_report.VsCodeCmdPath)) list.Add(OfficialDownloader.VsCodeTool);
        return list;
    }

    private async Task PromptAndDownloadToolsAsync(List<OfficialToolInfo> toolsToOffer)
    {
        if (toolsToOffer.Count == 0) return;

        var dlg = new MissingToolsDialog(toolsToOffer) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var selected = dlg.SelectedTools;
        if (selected.Count == 0) return;

        if (dlg.ChosenAction == MissingToolsAction.OpenOfficialPages)
        {
            foreach (var tool in selected)
                OfficialDownloader.OpenOfficialPage(tool, Log);
            return;
        }

        if (dlg.ChosenAction == MissingToolsAction.DownloadAutomatic)
        {
            bool installedFreshWildFly = false;
            await RunManagedTaskAsync("Baixando ferramentas oficiais...", async ct =>
            {
                SetDownloadProgress(true, 0, "Preparando download...");
                foreach (var tool in selected)
                {
                    ct.ThrowIfCancellationRequested();
                    switch (tool.Key)
                    {
                        case "jdk8":
                            var jdk = await OfficialDownloader.InstallJdk8Async(Log, (p, t) => SetDownloadProgress(true, p, t), ct);
                            _config.Jdk8Path = jdk;
                            break;
                        case "maven":
                            var mvn = await OfficialDownloader.InstallMavenAsync(Log, (p, t) => SetDownloadProgress(true, p, t), ct);
                            _config.MavenPath = mvn;
                            break;
                        case "wildfly":
                            var wf = await OfficialDownloader.InstallWildFlyAsync(Log, (p, t) => SetDownloadProgress(true, p, t), ct);
                            _config.WildFlyPath = wf;
                            installedFreshWildFly = true;
                            break;
                        case "vscode":
                            var code = await OfficialDownloader.InstallVsCodeAsync(Log, (p, t) => SetDownloadProgress(true, p, t), ct);
                            if (!string.IsNullOrWhiteSpace(code)) _config.VsCodePath = code;
                            break;
                    }
                    _config.Save();
                }
            });

            if (installedFreshWildFly && !_report.HasSicaDS)
                await OpenSicaDsDialogAsync();
        }
    }

    private void ChkVsCodeTerminal_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressPathEvents) return;
        _config.RunWildFlyInVsCodeTerminal = ChkVsCodeTerminal.IsChecked == true;
        _config.Save();
    }

    private async void BtnQuickSwitchDb_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(_report.WildFlyPath)) return;
        if (_savedProfiles.Count == 0 || CmbDbProfiles.SelectedIndex < 0 || CmbDbProfiles.SelectedIndex >= _savedProfiles.Count)
        {
            await OpenSicaDsDialogAsync();
            return;
        }

        var chosen = _savedProfiles[CmbDbProfiles.SelectedIndex];
        await RunManagedTaskAsync($"Trocando banco para {chosen.Name}...", async ct =>
        {
            await _runner.SwitchDatabaseAndRestartAsync(
                _report,
                chosen.Settings,
                chosen.Name,
                _config.RunWildFlyInVsCodeTerminal,
                Log,
                ct);
        });
    }

    private async void BtnDbPill_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(_report.WildFlyPath)) return;

        var profiles = DbProfileStore.LoadAll();
        if (profiles.Count == 0)
        {
            await OpenSicaDsDialogAsync();
            return;
        }

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenuStyle"),
            PlacementTarget = BtnDbPill,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var itemStyle = (Style)FindResource("DarkMenuItemStyle");

        foreach (var prof in profiles)
        {
            bool isCurrent =
                !string.IsNullOrWhiteSpace(_report.CurrentDbUrl) &&
                string.Equals(prof.Settings.ConnectionUrl, _report.CurrentDbUrl, StringComparison.OrdinalIgnoreCase);

            var mi = new MenuItem
            {
                Style = itemStyle,
                Header = isCurrent
                    ? $"●  {prof.Name}  ({prof.Settings.DatabaseName})  [ativo]"
                    : $"○  {prof.Name}  ({prof.Settings.DatabaseName})",
                FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Normal,
                Foreground = isCurrent ? BrushOkText : BrushRaw
            };

            var captured = prof;
            mi.Click += async (_, _) =>
            {
                await RunManagedTaskAsync($"Trocando banco para {captured.Name}...", async ct =>
                {
                    await _runner.SwitchDatabaseAndRestartAsync(
                        _report,
                        captured.Settings,
                        captured.Name,
                        _config.RunWildFlyInVsCodeTerminal,
                        Log,
                        ct);
                });
            };
            menu.Items.Add(mi);
        }

        menu.Items.Add(new Separator { Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)), Margin = new Thickness(6, 4, 6, 4) });

        var manageItem = new MenuItem
        {
            Style = itemStyle,
            Header = "Gerenciar / Editar Perfis...",
            Foreground = BrushInfo
        };
        manageItem.Click += async (_, _) => await OpenSicaDsDialogAsync();
        menu.Items.Add(manageItem);

        menu.IsOpen = true;
    }

    private async Task OpenSicaDsDialogAsync()
    {
        if (string.IsNullOrWhiteSpace(_report.WildFlyPath)) return;
        EnvironmentDetector.RefreshLiveStatus(_report);

        var dlg = new SicaDsDialog(_report.WildFlyPath, _report.IsWildFlyRunning) { Owner = this };
        if (dlg.ShowDialog() != true)
        {
            RefreshQuickDbCard();
            UpdateButtonsEnabled();
            return;
        }

        var settings = dlg.ResultSettings;
        if (_report.IsWildFlyRunning)
        {
            await RunManagedTaskAsync("Parando WildFly, gravando SicaDS e reiniciando...", async ct =>
            {
                await _runner.SwitchDatabaseAndRestartAsync(
                    _report,
                    settings,
                    null,
                    _config.RunWildFlyInVsCodeTerminal,
                    Log,
                    ct);
            });
        }
        else
        {
            try
            {
                OfficialDownloader.ConfigureSicaDS(_report.WildFlyPath, settings, Log);
                await RescanAsync();
            }
            catch (Exception ex)
            {
                Log("ERR", $"Falha ao gravar SicaDS: {ex.Message}");
            }
        }
    }

    private async void BtnDownloadMenu_Click(object sender, RoutedEventArgs e)
    {
        var missing = GetMissingOfficialTools();
        var toShow = missing.Count > 0
            ? missing
            : new List<OfficialToolInfo>
            {
                OfficialDownloader.Jdk8Tool,
                OfficialDownloader.MavenTool,
                OfficialDownloader.WildFlyTool,
                OfficialDownloader.VsCodeTool
            };
        await PromptAndDownloadToolsAsync(toShow);
    }

    private async void BtnDownloadJdk8_Click(object sender, RoutedEventArgs e)
        => await PromptAndDownloadToolsAsync(new List<OfficialToolInfo> { OfficialDownloader.Jdk8Tool });

    private async void BtnDownloadMaven_Click(object sender, RoutedEventArgs e)
        => await PromptAndDownloadToolsAsync(new List<OfficialToolInfo> { OfficialDownloader.MavenTool });

    private async void BtnDownloadWildFly_Click(object sender, RoutedEventArgs e)
        => await PromptAndDownloadToolsAsync(new List<OfficialToolInfo> { OfficialDownloader.WildFlyTool });

    private async void BtnDownloadVsCode_Click(object sender, RoutedEventArgs e)
        => await PromptAndDownloadToolsAsync(new List<OfficialToolInfo> { OfficialDownloader.VsCodeTool });

    private async void BtnInstallPanel_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_report.VsCodeCmdPath))
        {
            MessageBox.Show("VS Code não encontrado nesta máquina.", "Importar para o VS Code", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool installed = false;
        await RunManagedTaskAsync("Importando Painel SICA e botões para o VS Code...", async ct =>
        {
            installed = await VsCodeBridgeInstaller.EnsureInstalledAsync(_report.VsCodeCmdPath, _runner, Log, ct, forceReinstall: true);
            if (installed)
            {
                if (!string.IsNullOrWhiteSpace(_report.WorkspaceRoot) && Directory.Exists(_report.WorkspaceRoot))
                    ProcessRunner.OpenVsCode(_report, Log);
                Log("OK", "Painel SICA importado para o VS Code! Se a janela já estava aberta, use Ctrl+Shift+P > Developer: Reload Window.");
            }
        });

        if (installed)
        {
            MessageBox.Show(
                "Painel SICA (botões + Update Maven Alt+F5 + Clean Java WS + troca de banco SicaDS) importado para o VS Code com sucesso!\n\n" +
                "• Clique no ícone SICA Dev na barra lateral esquerda do VS Code.\n" +
                "• Se o VS Code já estava aberto, aperte Ctrl+Shift+P → Developer: Reload Window para atualizar.",
                "Importado para o VS Code",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async void BtnConfigSicaDS_Click(object sender, RoutedEventArgs e)
        => await OpenSicaDsDialogAsync();

    // ==================== FOLDER BROWSERS ====================

    private string? PickFolder(string description, string current)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = description,
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(current) ? current : ""
        };
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
    }

    private async void BrowseProject_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("Selecione a pasta do projeto SICA (raiz com pom.xml ou pasta pai com sica-web)", _config.WorkspaceRoot);
        if (path != null) { _config.WorkspaceRoot = path; _config.Save(); await RescanAsync(); }
    }

    private async void BrowseJdk8_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("Selecione a pasta do JDK 8 (ex.: C:\\Program Files\\Java\\jdk1.8.0_162)", _config.Jdk8Path);
        if (path != null) { _config.Jdk8Path = path; _config.Save(); await RescanAsync(); }
    }

    private async void BrowseMaven_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("Selecione a pasta do Apache Maven (que contém bin\\mvn.cmd)", _config.MavenPath);
        if (path != null) { _config.MavenPath = path; _config.Save(); await RescanAsync(); }
    }

    private async void BrowseWildFly_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("Selecione a pasta do WildFly 18 (que contém bin\\standalone.bat)", _config.WildFlyPath);
        if (path != null) { _config.WildFlyPath = path; _config.Save(); await RescanAsync(); }
    }

    private async void PathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressPathEvents || _isBusy) return;
        bool changed =
            TxtProjectPath.Text.Trim() != _config.WorkspaceRoot ||
            TxtJdk8Path.Text.Trim() != _config.Jdk8Path ||
            TxtMavenPath.Text.Trim() != _config.MavenPath ||
            TxtWildFlyPath.Text.Trim() != _config.WildFlyPath;

        if (!changed) return;
        _config.WorkspaceRoot = TxtProjectPath.Text.Trim();
        _config.Jdk8Path = TxtJdk8Path.Text.Trim();
        _config.MavenPath = TxtMavenPath.Text.Trim();
        _config.WildFlyPath = TxtWildFlyPath.Text.Trim();
        _config.Save();
        await RescanAsync();
    }

    // ==================== MAIN BUTTONS ====================

    private async void BtnRescan_Click(object sender, RoutedEventArgs e) => await RescanAsync();

    private async void BtnAutoSetup_Click(object sender, RoutedEventArgs e)
    {
        var missing = GetMissingOfficialTools();
        if (missing.Count > 0)
        {
            await PromptAndDownloadToolsAsync(missing);
            if (!_report.CoreToolsReady) return;
        }

        if (!_report.CoreToolsReady)
        {
            MessageBox.Show("Selecione primeiro a pasta do Projeto SICA (e as ferramentas obrigatórias) antes de configurar.", "Itens pendentes", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await RunManagedTaskAsync("Configurando ambiente completo...", async ct =>
        {
            Log("INFO", "=== INICIANDO CONFIGURAÇÃO AUTOMÁTICA (1-CLIQUE) ===");
            VsCodeConfigGenerator.GenerateAll(_report, Log);

            if (!_report.HasIgnorarTarefasPeriodicas)
            {
                if (_report.IsWildFlyRunning)
                    Log("WARN", "WildFly está rodando — pare o servidor e clique novamente para gravar IGNORAR_TAREFAS_PERIODICAS=true no standalone.xml.");
                else
                    VsCodeConfigGenerator.EnsureIgnorarTarefasPeriodicasInXml(_report, Log);
            }

            if (!string.IsNullOrWhiteSpace(_report.VsCodeCmdPath))
            {
                if (!_report.HasJavaPack || !_report.HasRedhatJava || !_report.HasXmlExtension || _report.HasOracleJavaConflict)
                    await _runner.FixVsCodeExtensionsAsync(_report, Log, ct);
                else
                    await VsCodeBridgeInstaller.EnsureInstalledAsync(_report.VsCodeCmdPath, _runner, Log, ct);
            }

            Log("OK", "=== CONFIGURAÇÃO AUTOMÁTICA CONCLUÍDA! ===");
        });
    }

    private async void BtnLaunchAll_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Iniciando SICA completo...", async ct =>
        {
            Log("INFO", "=== INICIAR SICA COMPLETO ===");

            if (!_report.HasVsCodeFolder || !_report.VsCodePathsUpToDate || !_report.HasDeseApkDir || !_report.HasDeseSiscomexLogDir)
            {
                Log("INFO", "Passo 1/4: Configurando .vscode e pastas auxiliares...");
                VsCodeConfigGenerator.GenerateAll(_report, Log);
                if (!_report.HasIgnorarTarefasPeriodicas && !_report.IsWildFlyRunning)
                    VsCodeConfigGenerator.EnsureIgnorarTarefasPeriodicasInXml(_report, Log);
            }

            if (string.IsNullOrEmpty(_report.LatestEarPath))
            {
                Log("INFO", "Passo 2/4: EAR não encontrado — executando Build Maven (JDK 8)...");
                if (!await _runner.BuildMavenAsync(_report, Log, ct)) return;
            }
            else
            {
                Log("INFO", $"Passo 2/4: EAR já encontrado ({Path.GetFileName(_report.LatestEarPath)}).");
            }

            EnvironmentDetector.RefreshLiveStatus(_report);
            if (!_report.HasExplodedDeploy)
            {
                Log("INFO", "Passo 3/4: Preparando Deploy Exploded...");
                if (!await _runner.RunDeployScriptAsync(_report, "Completo", Log, ct)) return;
            }
            else
            {
                Log("INFO", "Passo 3/4: Deploy exploded já existe.");
            }

            if (!_report.IsWildFlyRunning)
            {
                Log("INFO", "Passo 4/4: Subindo WildFly em modo debug (8787)...");
                await _runner.StartWildFlyAsync(_report, waitForDeploy: true, _config.RunWildFlyInVsCodeTerminal, Log, ct);
            }
            else
            {
                Log("OK", $"WildFly já está rodando em http://localhost:{_report.HttpPort}/");
                if (!string.IsNullOrWhiteSpace(_report.VsCodeCmdPath))
                    ProcessRunner.OpenVsCode(_report, Log);
            }

            if (!_config.RunWildFlyInVsCodeTerminal && !string.IsNullOrWhiteSpace(_report.VsCodeCmdPath))
                ProcessRunner.OpenVsCode(_report, Log);

            Log("OK", $"Pronto! SICA em http://localhost:{_report.HttpPort}/ • No VS Code aperte F5 (WildFly: anexar debug + auto-sync).");
        });
    }

    private async void BtnStartWildFly_Click(object sender, RoutedEventArgs e)
        => await RunManagedTaskAsync("Iniciando WildFly 18...", ct => _runner.StartWildFlyAsync(_report, waitForDeploy: true, _config.RunWildFlyInVsCodeTerminal, Log, ct));

    private async void BtnStopWildFly_Click(object sender, RoutedEventArgs e)
        => await RunManagedTaskAsync("Parando WildFly 18...", ct => _runner.StopWildFlyAsync(_report, Log, ct));

    private async void BtnBuild_Click(object sender, RoutedEventArgs e)
        => await RunManagedTaskAsync("Build Maven (clean install)...", ct => _runner.BuildMavenAsync(_report, Log, ct));

    private async void BtnDeploy_Click(object sender, RoutedEventArgs e)
        => await RunManagedTaskAsync("Deploy Exploded...", ct => _runner.RunDeployScriptAsync(_report, "Completo", Log, ct));

    private async void BtnRedeploy_Click(object sender, RoutedEventArgs e)
        => await RunManagedTaskAsync("Redeploy Rápido...", ct => _runner.RunDeployScriptAsync(_report, "Redeploy", Log, ct));

    private void BtnAutoSync_Click(object sender, RoutedEventArgs e)
        => _runner.ToggleAutoSync(_report, Log, () => Dispatcher.BeginInvoke(UpdateLivePills));

    private async void BtnTestDS_Click(object sender, RoutedEventArgs e)
        => await RunManagedTaskAsync("Testando SicaDS...", ct => _runner.TestSicaDSAsync(_report, Log, ct));

    private async void BtnCleanServer_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Apagar deployments, log, tmp, timer-service-data e wsdl do WildFly?\n\nO standalone.xml e os módulos NÃO serão alterados.",
            "Limpar Servidor WildFly",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;
        await RunManagedTaskAsync("Limpando servidor WildFly...", ct => _runner.CleanServerAsync(_report, Log, ct));
    }

    private async void BtnMetamodelo_Click(object sender, RoutedEventArgs e)
        => await RunManagedTaskAsync("Gerando Metamodelo JPA...", ct => _runner.GenerateMetamodeloAsync(_report, Log, ct));

    private void BtnOpenVsCode_Click(object sender, RoutedEventArgs e) => ProcessRunner.OpenVsCode(_report, Log);
    private void BtnOpenBrowser_Click(object sender, RoutedEventArgs e) => ProcessRunner.OpenBrowser(_report, Log);

    private void BtnOpenLogs_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_report.WildFlyPath)) return;
        ProcessRunner.OpenFolder(Path.Combine(_report.WildFlyPath, "standalone", "log"), Log);
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => ConsoleDoc.Blocks.Clear();
    private void BtnCancelTask_Click(object sender, RoutedEventArgs e) => _activeCts?.Cancel();

    // ==================== LIVE SERVER.LOG TAIL ====================

    private void BtnTailLog_Click(object sender, RoutedEventArgs e)
    {
        if (_tailCts != null)
        {
            _tailCts.Cancel();
            _tailCts = null;
            TxtTailLog.Text = "Acompanhar server.log";
            Log("INFO", "Acompanhamento de server.log encerrado.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_report.WildFlyPath)) return;
        var logFile = Path.Combine(_report.WildFlyPath, "standalone", "log", "server.log");
        if (!File.Exists(logFile))
        {
            Log("WARN", $"Arquivo ainda não existe: {logFile}. Inicie o WildFly primeiro.");
            return;
        }

        _tailCts = new CancellationTokenSource();
        var ct = _tailCts.Token;
        TxtTailLog.Text = "Parar server.log";
        Log("INFO", $"Acompanhando {logFile}...");

        _ = Task.Run(async () =>
        {
            try
            {
                using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);

                if (fs.Length > 16384)
                {
                    fs.Seek(-16384, SeekOrigin.End);
                    await sr.ReadLineAsync();
                }

                while (!ct.IsCancellationRequested)
                {
                    var line = await sr.ReadLineAsync();
                    if (line != null)
                    {
                        var lvl = line.Contains(" ERROR ") ? "ERR" : (line.Contains(" WARN ") ? "WARN" : "RAW");
                        Log(lvl, line);
                    }
                    else
                    {
                        await Task.Delay(400, ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log("WARN", $"Tail server.log interrompido: {ex.Message}");
            }
        }, ct);
    }
}
