using System;
using System.Windows;
using System.Windows.Input;
using Newtonsoft.Json.Linq;

namespace Rashidi.Accountant.Windows.Views
{
    public partial class JsonEditorWindow : Window
    {
        private readonly bool _readOnly;
        public string JsonText { get { return txtJson.Text; } }
        public JsonEditorWindow(string title, string json, bool readOnly = false)
        {
            InitializeComponent(); _readOnly = readOnly; txtTitle.Text = title; txtJson.Text = json ?? "{}";
            txtJson.IsReadOnly = readOnly; btnSave.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
            txtStatus.Text = readOnly ? "وضع العرض فقط" : "تحرير مباشر لعقد JSON السحابي؛ حافظ على أسماء الحقول الأصلية.";
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try { JObject.Parse(txtJson.Text); DialogResult = true; }
            catch (Exception ex) { txtStatus.Text = "JSON غير صالح: " + ex.Message; }
        }
        private void Close_Click(object sender, RoutedEventArgs e) { DialogResult = false; }
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && !_readOnly) { Save_Click(this, new RoutedEventArgs()); e.Handled = true; }
        }
    }
}
