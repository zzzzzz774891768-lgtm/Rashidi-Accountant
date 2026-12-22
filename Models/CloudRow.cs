using System.Collections.Generic;

namespace Rashidi.Accountant.Windows.Models
{
    public sealed class CloudRow
    {
        public string Id { get; set; }
        public string RowNumber { get; set; }
        public string Reference { get; set; }
        public string Barcode { get; set; }
        public string Phone { get; set; }
        public string Name { get; set; }
        public string Date { get; set; }
        public string Type { get; set; }
        public string Category { get; set; }
        public string Code { get; set; }
        public string Unit { get; set; }
        public string Warehouse { get; set; }
        public string WarehouseId { get; set; }
        public string Cost { get; set; }
        public string SalePrice { get; set; }
        public string WholesalePrice { get; set; }
        public string MinStock { get; set; }
        public double QuantityValue { get; set; }
        public double SalePriceValue { get; set; }
        public double CostValue { get; set; }
        public string Quantity { get; set; }
        public string UnitName { get; set; }
        public string NetQuantity { get; set; }
        public string ReturnedQuantity { get; set; }
        public string GrossAmount { get; set; }
        public string ReturnedAmount { get; set; }
        public string Total { get; set; }
        public string PaymentMethod { get; set; }
        public string ItemCount { get; set; }
        public string Subtotal { get; set; }
        public string Discount { get; set; }
        public string Tax { get; set; }
        public string PaidAmount { get; set; }
        public string RemainingAmount { get; set; }
        public string Status { get; set; }
        public string InvoiceReference { get; set; }
        public string Time { get; set; }
        public string Details { get; set; }
        public string DebitAccount { get; set; }
        public string CreditAccount { get; set; }
        public string DebitTotal { get; set; }
        public string CreditTotal { get; set; }
        public string User { get; set; }
        public string OpeningBalance { get; set; }
        public string ActualBalance { get; set; }
        public string Difference { get; set; }
        public string InventoryValue { get; set; }
        public string Receipts { get; set; }
        public string Payments { get; set; }
        public string RawJson { get; set; }
        // Cached product metadata prevents repeatedly parsing each row's JSON while filtering.
        public bool IsComposite { get; set; }
        public string SearchIndex { get; set; }
        public double CurrentQtyValue { get; set; }
        public bool HasWarehouseQtyMap { get; set; }
        public Dictionary<string, double> WarehouseQuantities { get; set; }
        public List<string> OccupiedWarehouseIds { get; set; }
        public long LastActivityAt { get; set; }
    }
}
