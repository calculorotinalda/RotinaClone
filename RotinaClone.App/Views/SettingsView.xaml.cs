using System.Windows;
using System.Windows.Controls;
using RotinaClone.App.ViewModels;

namespace RotinaClone.App.Views
{
    public partial class SettingsView : UserControl
    {
        private bool _updatingPasswordFromVm;
        private bool _updatingSecretFromVm;

        public SettingsView()
        {
            InitializeComponent();
            DataContextChanged += SettingsView_DataContextChanged;
        }

        private void SettingsView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.OldValue is SettingsViewModel oldVm)
            {
                oldVm.SmtpPasswordLoaded -= OnSmtpPasswordLoaded;
                oldVm.OAuthSecretLoaded -= OnOAuthSecretLoaded;
            }

            if (e.NewValue is SettingsViewModel newVm)
            {
                newVm.SmtpPasswordLoaded += OnSmtpPasswordLoaded;
                newVm.OAuthSecretLoaded += OnOAuthSecretLoaded;
                SyncPasswordBox(newVm.SmtpPassword);
                SyncOAuthSecretBox(newVm.OAuthClientSecret);
            }
        }

        private void OnSmtpPasswordLoaded(string password) => SyncPasswordBox(password);
        private void OnOAuthSecretLoaded(string secret) => SyncOAuthSecretBox(secret);

        private void SyncPasswordBox(string password)
        {
            if (SmtpPasswordBox == null) return;
            if (SmtpPasswordBox.Password == (password ?? string.Empty)) return;

            _updatingPasswordFromVm = true;
            try
            {
                SmtpPasswordBox.Password = password ?? string.Empty;
            }
            finally
            {
                _updatingPasswordFromVm = false;
            }
        }

        private void SyncOAuthSecretBox(string secret)
        {
            if (OAuthSecretBox == null) return;
            if (OAuthSecretBox.Password == (secret ?? string.Empty)) return;

            _updatingSecretFromVm = true;
            try
            {
                OAuthSecretBox.Password = secret ?? string.Empty;
            }
            finally
            {
                _updatingSecretFromVm = false;
            }
        }

        private void SmtpPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_updatingPasswordFromVm) return;
            if (DataContext is SettingsViewModel vm && sender is PasswordBox pb)
            {
                vm.SmtpPassword = pb.Password;
            }
        }

        private void OAuthSecretBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_updatingSecretFromVm) return;
            if (DataContext is SettingsViewModel vm && sender is PasswordBox pb)
            {
                vm.OAuthClientSecret = pb.Password;
            }
        }
    }
}
