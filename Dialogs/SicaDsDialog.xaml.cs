using System.Diagnostics;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SicaLauncher.Models;
using SicaLauncher.Services;
using Color = System.Windows.Media.Color;
using MessageBox = System.Windows.MessageBox;

namespace SicaLauncher.Dialogs;

public partial class SicaDsDialog : Window
{
    private readonly string _wildFlyPath;
    private readonly bool _isWildFlyRunning;
    private List<DbProfile> _profiles = new();
    private bool _syncing = true;
    private bool _showPassword;

    public SicaDsSettings ResultSettings { get; private set; } = new();

    public SicaDsDialog(string wildFlyPath, bool isWildFlyRunning)
    {
        InitializeComponent();
        WindowThemeHelper.ApplyDarkTitleBar(this);
        _wildFlyPath = wildFlyPath;
        _isWildFlyRunning = isWildFlyRunning;

        if (_isWildFlyRunning)
            BtnSave.Content = "💾 Aplicar e Reiniciar WildFly";

        LoadProfilesCombo();
        LoadCurrentFromStandaloneXml();
        _syncing = false;
    }

    private void LoadProfilesCombo(string? selectName = null)
    {
        _syncing = true;
        try
        {
            _profiles = DbProfileStore.LoadAll();
            CmbProfiles.ItemsSource = null;
            CmbProfiles.ItemsSource = _profiles;
            BtnDeleteProfile.IsEnabled = _profiles.Count > 0;

            if (!string.IsNullOrWhiteSpace(selectName))
            {
                var found = _profiles.FirstOrDefault(p => p.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase));
                if (found != null) CmbProfiles.SelectedItem = found;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void LoadCurrentFromStandaloneXml()
    {
        var current = OfficialDownloader.ReadSicaDS(_wildFlyPath);
        if (current != null)
        {
            PopulateFields(current);
            // Se houver perfil salvo com a mesma URL, seleciona ele no combo
            var match = _profiles.FirstOrDefault(p =>
                string.Equals(p.Settings.ConnectionUrl, current.ConnectionUrl, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                _syncing = true;
                CmbProfiles.SelectedItem = match;
                TxtProfileName.Text = match.Name;
                _syncing = false;
            }
            else if (!string.IsNullOrWhiteSpace(current.DatabaseName))
            {
                TxtProfileName.Text = current.DatabaseName;
            }
        }
        else
        {
            PopulateFields(new SicaDsSettings());
        }
    }

    private void PopulateFields(SicaDsSettings s)
    {
        _syncing = true;
        try
        {
            TxtHost.Text = s.Host;
            TxtPort.Text = string.IsNullOrWhiteSpace(s.Port) ? "1433" : s.Port;
            TxtDatabase.Text = s.DatabaseName;
            ChkEncrypt.IsChecked = s.EncryptTrustCert;
            TxtConnectionUrl.Text = string.IsNullOrWhiteSpace(s.ConnectionUrl) ? s.BuildConnectionUrl() : s.ConnectionUrl;
            TxtUser.Text = s.UserName;
            PwdPass.Password = s.Password;
            TxtPassVisible.Text = s.Password;
            TxtMinPool.Text = s.MinPoolSize.ToString();
            TxtMaxPool.Text = s.MaxPoolSize.ToString();
            TxtDriver.Text = string.IsNullOrWhiteSpace(s.DriverName) ? "sqlserver" : s.DriverName;
            ChkPrefill.IsChecked = s.Prefill;
            UpdatePreview();
        }
        finally
        {
            _syncing = false;
        }
    }

    private SicaDsSettings ReadFromFields()
    {
        var s = new SicaDsSettings
        {
            Host = TxtHost.Text.Trim(),
            Port = string.IsNullOrWhiteSpace(TxtPort.Text) ? "1433" : TxtPort.Text.Trim(),
            DatabaseName = TxtDatabase.Text.Trim(),
            EncryptTrustCert = ChkEncrypt.IsChecked == true,
            ConnectionUrl = TxtConnectionUrl.Text.Trim(),
            UserName = TxtUser.Text.Trim(),
            Password = _showPassword ? TxtPassVisible.Text : PwdPass.Password,
            DriverName = string.IsNullOrWhiteSpace(TxtDriver.Text) ? "sqlserver" : TxtDriver.Text.Trim(),
            MinPoolSize = int.TryParse(TxtMinPool.Text, out var minP) && minP >= 0 ? minP : 10,
            MaxPoolSize = int.TryParse(TxtMaxPool.Text, out var maxP) && maxP > 0 ? maxP : 30,
            Prefill = ChkPrefill.IsChecked == true
        };
        if (string.IsNullOrWhiteSpace(s.ConnectionUrl))
            s.ConnectionUrl = s.BuildConnectionUrl();
        return s;
    }

    private void UpdatePreview()
    {
        if (TxtXmlPreview == null || TxtHost == null || TxtConnectionUrl == null || PwdPass == null) return;
        TxtXmlPreview.Text = ReadFromFields().BuildXmlPreview(maskPassword: true);
    }

    private void Field_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            var s = ReadFromFields();
            TxtConnectionUrl.Text = s.BuildConnectionUrl();
            UpdatePreview();
        }
        finally { _syncing = false; }
    }

    private void Field_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            var s = ReadFromFields();
            TxtConnectionUrl.Text = s.BuildConnectionUrl();
            UpdatePreview();
        }
        finally { _syncing = false; }
    }

    private void Url_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            var s = new SicaDsSettings();
            s.ParseFromConnectionUrl(TxtConnectionUrl.Text);
            TxtHost.Text = s.Host;
            TxtPort.Text = s.Port;
            TxtDatabase.Text = s.DatabaseName;
            ChkEncrypt.IsChecked = s.EncryptTrustCert;
            UpdatePreview();
        }
        finally { _syncing = false; }
    }

    private void SimpleField_Changed(object sender, RoutedEventArgs e)
    {
        if (!_syncing) UpdatePreview();
    }

    private void PwdPass_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        _syncing = true;
        TxtPassVisible.Text = PwdPass.Password;
        _syncing = false;
        UpdatePreview();
    }

    private void TxtPassVisible_Changed(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        _syncing = true;
        PwdPass.Password = TxtPassVisible.Text;
        _syncing = false;
        UpdatePreview();
    }

    private void BtnTogglePass_Click(object sender, RoutedEventArgs e)
    {
        _showPassword = !_showPassword;
        if (_showPassword)
        {
            TxtPassVisible.Text = PwdPass.Password;
            PwdPass.Visibility = Visibility.Collapsed;
            TxtPassVisible.Visibility = Visibility.Visible;
            BtnTogglePass.Content = "🙈";
        }
        else
        {
            PwdPass.Password = TxtPassVisible.Text;
            TxtPassVisible.Visibility = Visibility.Collapsed;
            PwdPass.Visibility = Visibility.Visible;
            BtnTogglePass.Content = "👁";
        }
    }

    private void CmbProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (CmbProfiles.SelectedItem is DbProfile prof)
        {
            TxtProfileName.Text = prof.Name;
            PopulateFields(prof.Settings);
            SetBanner($"Perfil '{prof.Name}' carregado. Clique em 'Aplicar' para gravar no standalone.xml.", "#38BDF8");
        }
    }

    private void BtnSaveProfile_Click(object sender, RoutedEventArgs e)
    {
        var name = TxtProfileName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("Digite um nome para o perfil (ex.: Homologação ou Cópia Produção).", "Nome do perfil", MessageBoxButton.OK, MessageBoxImage.Information);
            TxtProfileName.Focus();
            return;
        }

        var settings = ReadFromFields();
        var list = DbProfileStore.LoadAll();
        var existing = list.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing != null) existing.Settings = settings.Clone();
        else list.Add(new DbProfile { Name = name, Settings = settings.Clone() });

        DbProfileStore.SaveAll(list);
        LoadProfilesCombo(name);
        SetBanner($"✔ Perfil '{name}' salvo localmente na sua máquina!", "#10B981");
    }

    private void BtnDeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (CmbProfiles.SelectedItem is not DbProfile prof) return;
        var list = DbProfileStore.LoadAll();
        list.RemoveAll(p => p.Name.Equals(prof.Name, StringComparison.OrdinalIgnoreCase));
        DbProfileStore.SaveAll(list);
        LoadProfilesCombo();
        SetBanner($"Perfil '{prof.Name}' removido.", "#F59E0B");
    }

    private void BtnLoadFromXml_Click(object sender, RoutedEventArgs e)
    {
        LoadCurrentFromStandaloneXml();
        SetBanner("Valores atuais carregados do standalone.xml.", "#38BDF8");
    }

    private async void BtnTestTcp_Click(object sender, RoutedEventArgs e)
    {
        var host = TxtHost.Text.Trim();
        if (string.IsNullOrWhiteSpace(host) || !int.TryParse(TxtPort.Text.Trim(), out var port))
        {
            SetBanner("Informe um Host e Porta válidos para testar.", "#F59E0B");
            return;
        }

        BtnTestTcp.IsEnabled = false;
        SetBanner($"Testando conexão TCP em {host}:{port}...", "#38BDF8");
        try
        {
            var sw = Stopwatch.StartNew();
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            SetBanner($"✔ Porta {host}:{port} acessível ({sw.ElapsedMilliseconds} ms)!", "#10B981");
        }
        catch (Exception ex)
        {
            SetBanner($"✖ Não foi possível conectar em {host}:{port} ({ex.Message}). Verifique VPN/rede.", "#EF4444");
        }
        finally
        {
            BtnTestTcp.IsEnabled = true;
        }
    }

    private void SetBanner(string text, string hexColor)
    {
        TxtStatusBanner.Text = text;
        TxtStatusBanner.Foreground = new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(hexColor));
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var s = ReadFromFields();
        if (string.IsNullOrWhiteSpace(s.ConnectionUrl) || string.IsNullOrWhiteSpace(s.UserName))
        {
            MessageBox.Show("Preencha pelo menos a String JDBC (ou Host/Database) e o Usuário.", "Campos obrigatórios", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ResultSettings = s;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
