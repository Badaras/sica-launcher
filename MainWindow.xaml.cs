using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using SicaLauncher.Models;
using SicaLauncher.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using MessageBox = System.Windows.MessageBox;

namespace SicaLauncher;

public partial class MainWindow : Window
{
    private LauncherConfig _config = new();
    private EnvironmentReport _report = new();
    private readonly ProcessRunner _runner = new();
    private readonly DispatcherTimer _liveTimer;

    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _tailCts;
    private bool _isBusy;
    private bool _suppressPathEvents;

    private static readonly Brush BrushOk = new SolidColorBrush(Color.FromRgb(16, 185, 129));
    private static readonly Brush BrushWarn = new SolidColorBrush(Color.FromRgb(245, 158, 11));
    private static readonly Brush BrushErr = new SolidColorBrush(Color.FromRgb(239, 68, 68));
    private static readonly Brush BrushInfo = new SolidColorBrush(Color.FromRgb(56, 189, 248));
    private static readonly Brush BrushMuted = new SolidColorBrush(Color.FromRgb(100, 116, 139));
    private static readonly Brush BrushRaw = new SolidColorBrush(Color.FromRgb(203, 213, 225));
    private static readonly Brush BrushSync = new SolidColorBrush(Color.FromRgb(34, 211, 238));

    public MainWindow()
    {
        InitializeComponent();

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _liveTimer.Tick += (_, _) => UpdateLiveStatusOnly();

        Loaded += async (_, _) =>
        {
            _config = LauncherConfig.Load();
            var exeDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (EnvironmentDetector.TryResolveSicaProject(exeDir, out var localWs, out _))
                _config.WorkspaceRoot = localWs;

            Log("INFO", $"SICA Launcher iniciado em: {exeDir}");
            await RescanAsync();
            _liveTimer.Start();
        };

        Closing += (_, _) =>
        {
            _liveTimer.Stop();
            _tailCts?.Cancel();
            _activeCts?.Cancel();
            _runner.StopAutoSync();
        };
    }

    // ==================== LOGGING ====================

    private void Log(string level, string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var color = level switch
            {
                "OK" => BrushOk,
                "WARN" => BrushWarn,
                "ERR" => BrushErr,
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

            // Limita histórico para manter memória leve
            while (ConsoleDoc.Blocks.Count > 1200)
                ConsoleDoc.Blocks.Remove(ConsoleDoc.Blocks.FirstBlock);

            ConsoleBox.ScrollToEnd();
        });
    }

    // ==================== DETECTION & UI UPDATE ====================

    private async Task RescanAsync()
    {
        SetBusy(true, "Escaneando ambiente...");
        try
        {
            _report = await EnvironmentDetector.DetectAllAsync(_config);

            // Persiste caminhos válidos detectados automaticamente
            if (!string.IsNullOrWhiteSpace(_report.WorkspaceRoot)) _config.WorkspaceRoot = _report.WorkspaceRoot;
            if (!string.IsNullOrWhiteSpace(_report.Jdk8Path)) _config.Jdk8Path = _report.Jdk8Path;
            if (!string.IsNullOrWhiteSpace(_report.MavenPath)) _config.MavenPath = _report.MavenPath;
            if (!string.IsNullOrWhiteSpace(_report.WildFlyPath)) _config.WildFlyPath = _report.WildFlyPath;
            if (!string.IsNullOrWhiteSpace(_report.VsCodeCmdPath)) _config.VsCodePath = _report.VsCodeCmdPath;
            _config.Save();

            ApplyReportToUi();
            Log("INFO", $"Diagnóstico concluído — Projeto: {(_report.ProjectCheck.Level == CheckLevel.Ok ? "OK" : "Pendente")} | JDK 8: {_report.Jdk8Version} | Maven: {_report.MavenVersion} | WildFly HTTP :{_report.HttpPort}");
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
            ApplyCard(CardProject, IconProject, SummaryProject, DetailProject, _report.ProjectCheck);

            TxtJdk8Path.Text = _report.Jdk8Path;
            ApplyCard(CardJdk8, IconJdk8, SummaryJdk8, DetailJdk8, _report.Jdk8Check);

            TxtMavenPath.Text = _report.MavenPath;
            ApplyCard(CardMaven, IconMaven, SummaryMaven, DetailMaven, _report.MavenCheck);

            TxtWildFlyPath.Text = _report.WildFlyPath;
            ApplyCard(CardWildFly, IconWildFly, SummaryWildFly, DetailWildFly, _report.WildFlyCheck);

            ApplyCard(CardVsCode, IconVsCode, SummaryVsCode, DetailVsCode, _report.VsCodeCheck);
            ApplyCard(CardSetup, IconSetup, null, DetailSetup, _report.WorkspaceSetupCheck);

            UpdateLivePills();
        }
        finally
        {
            _suppressPathEvents = false;
        }
    }

    private static void ApplyCard(Border card, TextBlock icon, TextBlock? summary, TextBlock detail, CheckItem item)
    {
        var brush = item.Level switch
        {
            CheckLevel.Ok => BrushOk,
            CheckLevel.Warning => BrushWarn,
            CheckLevel.Error => BrushErr,
            _ => BrushInfo
        };
        var symbol = item.Level switch
        {
            CheckLevel.Ok => "✔",
            CheckLevel.Warning => "⚠",
            CheckLevel.Error => "✖",
            _ => "●"
        };

        card.BorderBrush = new SolidColorBrush(((SolidColorBrush)brush).Color);
        icon.Text = symbol;
        icon.Foreground = brush;
        if (summary != null)
        {
            summary.Text = item.Summary;
            summary.Foreground = brush;
        }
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
            TxtWildFlyStatus.Foreground = BrushOk;
            PillWildFly.BorderBrush = BrushOk;
        }
        else
        {
            DotWildFly.Fill = BrushMuted;
            TxtWildFlyStatus.Text = "WildFly: Parado";
            TxtWildFlyStatus.Foreground = BrushRaw;
            PillWildFly.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85));
        }

        TxtDebugStatus.Text = $"Debug :{_report.DebugPort}";
        TxtDebugStatus.Foreground = _report.IsDebugPortListening ? BrushWarn : BrushMuted;
        PillDebug.BorderBrush = _report.IsDebugPortListening ? BrushWarn : new SolidColorBrush(Color.FromRgb(51, 65, 85));

        BtnHttpPill.Content = $"HTTP :{_report.HttpPort}";
        TxtDeployStatus.Text = $"Deploy: {_report.DeployMarkerState}";
        TxtDeployStatus.Foreground = _report.DeployMarkerState.Contains(".deployed")
            ? BrushOk
            : (_report.DeployMarkerState.Contains(".failed") ? BrushErr : BrushMuted);

        BtnAutoSync.Content = _runner.IsAutoSyncRunning ? "🔄  Auto-Sync: ATIVO" : "🔄  Auto-Sync: OFF";
        BtnAutoSync.BorderBrush = _runner.IsAutoSyncRunning ? BrushOk : new SolidColorBrush(Color.FromRgb(46, 64, 99));

        UpdateButtonsEnabled();
    }

    private void SetBusy(bool busy, string? taskLabel = null)
    {
        _isBusy = busy;
        TxtRunningTask.Text = busy ? $"⏳ {taskLabel}" : "";
        BtnCancelTask.IsEnabled = busy && _activeCts != null;
        UpdateButtonsEnabled();
    }

    private void UpdateButtonsEnabled()
    {
        bool ready = _report.CoreToolsReady;
        BtnRescan.IsEnabled = !_isBusy;
        BtnAutoSetup.IsEnabled = !_isBusy && ready;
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
        BtnOpenBrowser.IsEnabled = !string.IsNullOrWhiteSpace(_report.WildFlyPath);
        BtnOpenLogs.IsEnabled = !string.IsNullOrWhiteSpace(_report.WildFlyPath);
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
            _activeCts?.Dispose();
            _activeCts = null;
            SetBusy(false);
            await RescanAsync();
        }
    }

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
        await RunManagedTaskAsync("Configurando ambiente completo...", async ct =>
        {
            Log("INFO", "=== INICIANDO CONFIGURAÇÃO AUTOMÁTICA (1-CLIQUE) ===");
            VsCodeConfigGenerator.GenerateAll(_report, Log);

            if (!_report.HasIgnorarTarefasPeriodicas)
            {
                if (_report.IsWildFlyRunning)
                    Log("WARN", "WildFly está rodando — pare o servidor ou rode a configuração novamente para gravar IGNORAR_TAREFAS_PERIODICAS=true no standalone.xml.");
                else
                    VsCodeConfigGenerator.EnsureIgnorarTarefasPeriodicasInXml(_report, Log);
            }

            if (!string.IsNullOrWhiteSpace(_report.VsCodeCmdPath) &&
                (!_report.HasJavaPack || !_report.HasRedhatJava || !_report.HasXmlExtension || _report.HasOracleJavaConflict))
            {
                await _runner.FixVsCodeExtensionsAsync(_report, Log, ct);
            }

            Log("OK", "=== CONFIGURAÇÃO AUTOMÁTICA CONCLUÍDA! ===");
        });
    }

    private async void BtnLaunchAll_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Iniciando SICA completo...", async ct =>
        {
            Log("INFO", "=== INICIAR SICA COMPLETO ===");

            // 1. Garante .vscode e pastas C:\DESE
            if (!_report.HasVsCodeFolder || !_report.VsCodePathsUpToDate || !_report.HasDeseApkDir || !_report.HasDeseSiscomexLogDir)
            {
                Log("INFO", "Passo 1/4: Configurando .vscode e pastas auxiliares...");
                VsCodeConfigGenerator.GenerateAll(_report, Log);
                if (!_report.HasIgnorarTarefasPeriodicas && !_report.IsWildFlyRunning)
                    VsCodeConfigGenerator.EnsureIgnorarTarefasPeriodicasInXml(_report, Log);
            }

            // 2. Se ainda não existe EAR compilado, roda o build Maven
            if (string.IsNullOrEmpty(_report.LatestEarPath))
            {
                Log("INFO", "Passo 2/4: EAR não encontrado — executando Build Maven (JDK 8)...");
                if (!await _runner.BuildMavenAsync(_report, Log, ct)) return;
            }
            else
            {
                Log("INFO", $"Passo 2/4: EAR já encontrado ({Path.GetFileName(_report.LatestEarPath)}).");
            }

            // 3. Se não existe deploy exploded ainda, prepara deploy exploded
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

            // 4. Sobe WildFly (se ainda parado) e abre VS Code
            if (!_report.IsWildFlyRunning)
            {
                Log("INFO", "Passo 4/4: Subindo WildFly em modo debug (8787)...");
                await _runner.StartWildFlyAsync(_report, waitForDeploy: true, Log, ct);
            }
            else
            {
                Log("OK", $"WildFly já está rodando em http://localhost:{_report.HttpPort}/");
            }

            if (!string.IsNullOrWhiteSpace(_report.VsCodeCmdPath))
                ProcessRunner.OpenVsCode(_report, Log);

            Log("OK", $"Pronto! SICA em http://localhost:{_report.HttpPort}/ • No VS Code aperte F5 (WildFly: anexar debug + auto-sync).");
        });
    }

    private async void BtnStartWildFly_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Iniciando WildFly 18...", async ct =>
        {
            await _runner.StartWildFlyAsync(_report, waitForDeploy: true, Log, ct);
        });
    }

    private async void BtnStopWildFly_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Parando WildFly 18...", async ct =>
        {
            await _runner.StopWildFlyAsync(_report, Log, ct);
        });
    }

    private async void BtnBuild_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Build Maven (clean install)...", async ct =>
        {
            await _runner.BuildMavenAsync(_report, Log, ct);
        });
    }

    private async void BtnDeploy_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Deploy Exploded...", async ct =>
        {
            await _runner.RunDeployScriptAsync(_report, "Completo", Log, ct);
        });
    }

    private async void BtnRedeploy_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Redeploy Rápido...", async ct =>
        {
            await _runner.RunDeployScriptAsync(_report, "Redeploy", Log, ct);
        });
    }

    private void BtnAutoSync_Click(object sender, RoutedEventArgs e)
    {
        _runner.ToggleAutoSync(_report, Log, () => Dispatcher.BeginInvoke(UpdateLivePills));
    }

    private async void BtnTestDS_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Testando SicaDS...", async ct =>
        {
            await _runner.TestSicaDSAsync(_report, Log, ct);
        });
    }

    private async void BtnCleanServer_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Apagar deployments, log, tmp, timer-service-data e wsdl do WildFly?\n\nO standalone.xml e os módulos NÃO serão alterados.",
            "Limpar Servidor WildFly",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        await RunManagedTaskAsync("Limpando servidor WildFly...", async ct =>
        {
            await _runner.CleanServerAsync(_report, Log, ct);
        });
    }

    private async void BtnMetamodelo_Click(object sender, RoutedEventArgs e)
    {
        await RunManagedTaskAsync("Gerando Metamodelo JPA...", async ct =>
        {
            await _runner.GenerateMetamodeloAsync(_report, Log, ct);
        });
    }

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
            BtnTailLog.Content = "📄  Acompanhar server.log";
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
        BtnTailLog.Content = "⏹  Parar server.log";
        Log("INFO", $"Acompanhando {logFile}...");

        _ = Task.Run(async () =>
        {
            try
            {
                using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);

                // Começa nos últimos ~16 KB para não travar com logs antigos gigantes
                if (fs.Length > 16384)
                {
                    fs.Seek(-16384, SeekOrigin.End);
                    await sr.ReadLineAsync(); // descarta linha parcial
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
