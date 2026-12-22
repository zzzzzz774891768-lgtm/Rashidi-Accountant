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

        /// <summary>يفتح مجلد السجلات في المستكشف لمراجعة آخر الأخطاء.</summary>
        private void OpenErrorLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var path = Rashidi.Accountant.Windows.Services.ErrorReporter.LogPath;
                var folder = System.IO.Path.GetDirectoryName(path);
                if (!System.IO.Directory.Exists(folder)) System.IO.Directory.CreateDirectory(folder);
                using (var launched = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = folder, UseShellExecute = true }))
                {
                    if (launched == null) throw new InvalidOperationException("تعذر فتح مجلد السجلات.");
                }
                RefreshErrorSummary();
            }
            catch (Exception ex)
            {
                Rashidi.Accountant.Windows.Services.ErrorReporter.ReportOperational("فتح سجل الأخطاء", ex, "تعذّر فتح مجلد السجلات. جرّب مرة أخرى.");
            }
        }

        /// <summary>يعرض آخر رسالة خطأ مسجّلة على هذا الجهاز بجانب مسار الملف.</summary>
        public void RefreshErrorSummary()
        {
            if (txtErrorSummary == null) return;
            try
            {
                var path = Rashidi.Accountant.Windows.Services.ErrorReporter.LogPath;
                if (txtErrorPath != null) txtErrorPath.Text = path;
                if (!System.IO.File.Exists(path))
                {
                    txtErrorSummary.Text = "لا توجد أخطاء مسجلة اليوم — كل شيء يعمل.";
                    return;
                }
                string tailText;
                using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
                {
                    const long MaxTailBytes = 65536;
                    if (fs.Length > MaxTailBytes) fs.Seek(-MaxTailBytes, System.IO.SeekOrigin.End);
                    using (var sr = new System.IO.StreamReader(fs, System.Text.Encoding.UTF8, true))
                        tailText = sr.ReadToEnd();
                }
                var lines = tailText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var last = "لا توجد تفاصيل.";
                for (var index = lines.Length - 1; index >= 0; index--)
                {
                    var line = (lines[index] ?? String.Empty).Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("الرسالة:", StringComparison.Ordinal) || line.StartsWith("الخطأ:", StringComparison.Ordinal) ||
                        line.StartsWith("الشاشة:", StringComparison.Ordinal) || line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        last = line;
                        if (line.StartsWith("الرسالة:", StringComparison.Ordinal) || line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0) break;
                    }
                }
                txtErrorSummary.Text = last;
            }
            catch { txtErrorSummary.Text = "تعذّر قراءة ملف السجل."; }
        }

        /// <summary>تُستدعى كل مرة تُعرض فيها الصفحة لتحديث ملخص الأخطاء.</summary>
        public void Refresh()
        {
            RefreshErrorSummary();
        }

        public StatusView() { InitializeComponent(); Loaded += (sender, args) => RefreshErrorSummary(); }
    }
}
