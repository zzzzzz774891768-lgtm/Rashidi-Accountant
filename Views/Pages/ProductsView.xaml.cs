using System;
using System.Windows;
using System.Windows.Controls;
namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ProductsView : UserControl, IWorkspaceRecordsPage
    {
        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler CreateProductRequested;
        public event EventHandler ManageWarehousesRequested;
        public event EventHandler MovementRequested;
        private void CreateProduct_Click(object sender, RoutedEventArgs e) { CreateProductRequested?.Invoke(this, EventArgs.Empty); }
        private void Warehouses_Click(object sender, RoutedEventArgs e) { ManageWarehousesRequested?.Invoke(this, EventArgs.Empty); }
        private void Movement_Click(object sender, RoutedEventArgs e) { MovementRequested?.Invoke(this, EventArgs.Empty); }

        public ProductsView() { InitializeComponent(); }
    }
}
