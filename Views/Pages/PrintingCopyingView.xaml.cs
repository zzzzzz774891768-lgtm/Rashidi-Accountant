using System;
using System.Windows;
using System.Windows.Controls;
using Rashidi.Accountant.Windows.Models;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class PrintingCopyingView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler SaveRequested;
        public event EventHandler DailyInvoiceRequested;
        public event EventHandler EditRequested;
        public event EventHandler DeleteRequested;
        public event EventHandler CancelEditRequested;
        public string RecordId { get; set; }
        public string Price { get { return txtPrice.Text; } }
        public string PaperCount { get { return txtPaperCount.Text; } }
        public string Notes { get { return txtNotes.Text; } }
        public string Date { get { return (dpDate.SelectedDate ?? System.DateTime.Today).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture); } }
        public PrintingCopyingView() { InitializeComponent(); dpDate.SelectedDate = System.DateTime.Today; }
        public void SetMetrics(double todayRevenue, int todayPapers, int todayCount, double periodRevenue, int shownPapers)
        {
            txtTodayRevenue.Text = "دخل اليوم: " + todayRevenue.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
            txtTodayPapers.Text = "عدد الأوراق: " + todayPapers;
            txtTodayCount.Text = "عدد العمليات: " + todayCount;
            txtSummary.Text = "مجموع الفترة: " + periodRevenue.ToString("N2", System.Globalization.CultureInfo.InvariantCulture) + " • مجموع الأوراق المعروضة: " + shownPapers;
        }
        public void LoadForEdit(string id, string price, string paperCount, string notes, string date)
        {
            RecordId = id; txtPrice.Text = price; txtPaperCount.Text = paperCount; txtNotes.Text = notes;
            System.DateTime parsed; dpDate.SelectedDate = System.DateTime.TryParse(date, out parsed) ? parsed : System.DateTime.Today;
        }
        public void ClearEditor() { RecordId = null; txtPrice.Text = "0"; txtPaperCount.Text = "1"; txtNotes.Text = ""; dpDate.SelectedDate = System.DateTime.Today; }
        private void Save_Click(object sender, RoutedEventArgs e) { SaveRequested?.Invoke(this, EventArgs.Empty); }
        private void DailyInvoice_Click(object sender, RoutedEventArgs e) { DailyInvoiceRequested?.Invoke(this, EventArgs.Empty); }
        private void Edit_Click(object sender, RoutedEventArgs e) { EditRequested?.Invoke(this, EventArgs.Empty); }
        private void Delete_Click(object sender, RoutedEventArgs e) { DeleteRequested?.Invoke(this, EventArgs.Empty); }
        private void CancelEdit_Click(object sender, RoutedEventArgs e) { ClearEditor(); CancelEditRequested?.Invoke(this, EventArgs.Empty); }
    }
}
