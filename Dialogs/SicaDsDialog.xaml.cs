using System.Windows;
using MessageBox = System.Windows.MessageBox;

namespace SicaLauncher.Dialogs;

public partial class SicaDsDialog : Window
{
    public string Host => TxtHost.Text.Trim();
    public string Port => string.IsNullOrWhiteSpace(TxtPort.Text) ? "1433" : TxtPort.Text.Trim();
    public string Database => TxtDatabase.Text.Trim();
    public string DbUser => TxtUser.Text.Trim();
    public string DbPassword => TxtPass.Password;
    public bool EncryptTrustCert => ChkEncrypt.IsChecked == true;

    public SicaDsDialog()
    {
        InitializeComponent();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(Database) || string.IsNullOrWhiteSpace(DbUser))
        {
            MessageBox.Show("Preencha Host, Nome do Banco e Usuário.", "Campos obrigatórios", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
