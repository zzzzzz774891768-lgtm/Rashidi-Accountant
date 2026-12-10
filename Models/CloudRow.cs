namespace Rashidi.Accountant.Windows.Models
{
    public sealed class CloudRow
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Date { get; set; }
        public string Type { get; set; }
        public string Quantity { get; set; }
        public string Total { get; set; }
        public string Status { get; set; }
        public string RawJson { get; set; }
    }
}
