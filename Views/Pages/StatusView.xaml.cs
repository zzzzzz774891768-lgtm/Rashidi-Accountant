using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class StatusView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler SyncRequested;
        public event EventHandler PinRequested;
        public event EventHandler LockRequested;
        public event EventHandler AnnualCloseRequested;
        public Action NavigateSettings;
        public void SetStatus(string cloud, string device, string records) { txtCloudInfo.Text = cloud ?? ""; txtDeviceInfo.Text = device ?? ""; txtRecordInfo.Text = records ?? ""; }
        private void NavigateSettings_Click(object sender, RoutedEventArgs e) { NavigateSettings?.Invoke(); }
        private void Sync_Click(object sender, RoutedEventArgs e) { SyncRequested?.Invoke(this, EventArgs.Empty); }
        private void Pin_Click(object sender, RoutedEventArgs e) { PinRequested?.Invoke(this, EventArgs.Empty); }
        private void Lock_Click(object sender, RoutedEventArgs e) { LockRequested?.Invoke(this, EventArgs.Empty); }
        private void AnnualClose_Click(object sender, RoutedEventArgs e) { AnnualCloseRequested?.Invoke(this, EventArgs.Empty); }
        public void ShowAnnualClose(bool visible) { btnAnnualClose.Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }

        public StatusView() { InitializeComponent(); }
    }
}
