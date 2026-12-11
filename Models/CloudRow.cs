namespace Rashidi.Accountant.Windows.Models
{
    public sealed class CloudRow
    {
        public string Id { get; set; }
        public string Reference { get; set; }
        public string Barcode { get; set; }
        public string Phone { get; set; }
        public string Name { get; set; }
        public string Date { get; set; }
        public string Type { get; set; }
        public string Quantity { get; set; }
        public string Total { get; set; }
        public string Status { get; set; }
        public string InvoiceReference { get; set; }
        public string Time { get; set; }
        public string RawJson { get; set; }
        public long LastActivityAt { get; set; }
    }
}
