using System.Windows;
using System.Windows.Controls;
using RotinaClone.App.ViewModels;

namespace RotinaClone.App.Views
{
    public partial class SettingsView : UserControl
    {
        private bool _updatingPasswordFromVm;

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
            }

            if (e.NewValue is SettingsViewModel newVm)
            {
                newVm.SmtpPasswordLoaded += OnSmtpPasswordLoaded;
                SyncPasswordBox(newVm.SmtpPassword);
            }
        }

        private void OnSmtpPasswordLoaded(string password)
        {
            SyncPasswordBox(password);
        }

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

        private void SmtpPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_updatingPasswordFromVm) return;
            if (DataContext is SettingsViewModel vm && sender is PasswordBox pb)
            {
                vm.SmtpPassword = pb.Password;
            }
        }
    }
}
