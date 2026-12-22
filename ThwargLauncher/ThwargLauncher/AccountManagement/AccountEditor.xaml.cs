using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using WindowPlacementUtil;

namespace ThwargLauncher.AccountManagement
{
    /// <summary>
    /// Interaction logic for AccountEditor.xaml
    /// </summary>
    public partial class AccountEditor : Window
    {
        public AccountEditor()
        {
            InitializeComponent();
            ThwargLauncher.AppSettings.WpfWindowPlacementSetting.Persist(this);
        }
        private void ApplyBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!Users.CommitEdit(DataGridEditingUnit.Cell, true) || !Users.CommitEdit(DataGridEditingUnit.Row, true)) return;
            var vm = (AccountEditorViewModel)DataContext;
            if (vm.DeletedCount > 0 && MessageBox.Show("Delete " + vm.DeletedCount + " saved account(s)?",
                "Confirm account removal", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            try
            {
                vm.StoreToDisk();
                Close();
            }
            catch (Exception ex)
            {
                MainWindow.ShowErrorMessage("Could not save accounts: " + ex.Message);
            }
        }
    }
}
