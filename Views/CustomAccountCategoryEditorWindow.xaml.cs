using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
namespace Rashidi.Accountant.Windows.Views
{
    public partial class CustomAccountCategoryEditorWindow : Window
    {
        private readonly JObject _existing;
        public JObject Category { get; private set; }
        public CustomAccountCategoryEditorWindow(JObject existing = null)
        {
            _existing = existing == null ? null : (JObject)existing.DeepClone();
            InitializeComponent();
            if (_existing != null)
            {
                txtTitle.Text = "تعديل تصنيف حسابات مخصص";
                txtName.Text = (string)_existing["name"] ?? "";
                txtEmoji.Text = "C";
                SelectTag(cmbNature, (string)_existing["nature"] ?? "debit");
                SelectTag(cmbColor, HexFromArgb(_existing["accentColorHex"]));
            }
        }
        private static string HexFromArgb(JToken token)
        {
            if (token == null) return "#F59E0B";
            long value; if (!Int64.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return "#F59E0B";
            return "#" + (value & 0x00FFFFFFL).ToString("X6", CultureInfo.InvariantCulture);
        }
        private static void SelectTag(ComboBox combo, string tag)
        {
            foreach (var item in combo.Items)
            {
                var c = item as ComboBoxItem;
                if (c != null && String.Equals(Convert.ToString(c.Tag), tag, StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = c; return; }
            }
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var name = (txtName.Text ?? "").Trim();
            if (name.Length == 0) { txtError.Text = "اسم التصنيف مطلوب."; return; }
            if ((txtEmoji.Text ?? "").Trim().Length == 0) txtEmoji.Text = "C";
            var nature = (cmbNature.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "debit";
            var color = (cmbColor.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "#F59E0B";
            uint rgb;
            if (!UInt32.TryParse(color.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb)) rgb = 0xFFF59E0B;
            var alphaColor = 0xFF000000L | rgb;
            Category = _existing == null ? new JObject() : (JObject)_existing.DeepClone();
            if (_existing == null)
            {
                Category["id"] = "custom_cat_" + Guid.NewGuid().ToString("N").Substring(0, 16);
                Category["createdAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Category["isArchived"] = false;
                Category["iconType"] = "emoji";
                Category["drawnStrokes"] = new JArray();
            }
            var glyphInput = (txtEmoji.Text ?? "C").Trim();
            var glyph = glyphInput.Length > 0 && Char.IsLetterOrDigit(glyphInput[0]) ? Char.ToUpperInvariant(glyphInput[0]).ToString() : "C";
            Category["name"] = name; Category["nature"] = nature; Category["emoji"] = glyph; Category["iconType"] = "text"; Category["accentColorHex"] = alphaColor;
            DialogResult = true;
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
    }
}
