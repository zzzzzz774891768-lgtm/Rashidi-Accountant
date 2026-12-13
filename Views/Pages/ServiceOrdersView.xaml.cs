using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Rashidi.Accountant.Windows.Models;
using Rashidi.Accountant.Windows.Services;

namespace Rashidi.Accountant.Windows.Views.Pages
{
    public partial class ServiceOrdersView : UserControl, IWorkspaceRecordsPage
    {
        private readonly DeviceToolsService _deviceTools = new DeviceToolsService();
        private AndroidDeviceInfo _lastDetectedDevice;

        public DataGrid RecordsGrid { get { return gridRecords; } }
        public event EventHandler NewRequested;
        public event EventHandler EditRequested;
        public event EventHandler DeleteRequested;
        public event EventHandler DailyInvoiceRequested;
        public event Action<string> StatusRequested;
        public event Action<string, string> FilterRequested;
        public event Action<AndroidDeviceInfo, string> DeviceServiceOrderRequested;

        public ServiceOrdersView() { InitializeComponent(); }

        public void SetSummary(int count, double total)
        {
            txtSummary.Text = "عدد الطلبات المعروضة: " + count + " • إجمالي مبالغها: " + total.ToString("N2", CultureInfo.InvariantCulture);
        }

        private void New_Click(object sender, RoutedEventArgs e) { NewRequested?.Invoke(this, EventArgs.Empty); }
        private void Edit_Click(object sender, RoutedEventArgs e) { EditRequested?.Invoke(this, EventArgs.Empty); }
        private void Delete_Click(object sender, RoutedEventArgs e) { DeleteRequested?.Invoke(this, EventArgs.Empty); }
        private void DailyInvoice_Click(object sender, RoutedEventArgs e) { DailyInvoiceRequested?.Invoke(this, EventArgs.Empty); }
        private void Status_Click(object sender, RoutedEventArgs e) { var button = sender as Button; if (button != null) StatusRequested?.Invoke(Convert.ToString(button.Tag)); }
        private void Filter_Click(object sender, RoutedEventArgs e) { var button = sender as Button; if (button != null) FilterRequested?.Invoke(Convert.ToString(button.Tag), txtSearch.Text); }
        private void Search_TextChanged(object sender, TextChangedEventArgs e) { FilterRequested?.Invoke("search", txtSearch == null ? String.Empty : txtSearch.Text); }

        private async void CheckDevice_Click(object sender, RoutedEventArgs e)
        {
            btnCheckDevice.IsEnabled = false;
            btnCreateOrderFromDevice.IsEnabled = false;
            txtUsbStatus.Text = "جارٍ فحص USB وقراءة معلومات الهاتف...";
            try
            {
                _lastDetectedDevice = await _deviceTools.ReadConnectedDeviceInfoAsync();
                txtUsbInfo.Text = _lastDetectedDevice.ToDisplayText();
                txtUsbStatus.Text = "تم اكتشاف الهاتف وقراءة خصائصه بنجاح.";
                btnCreateOrderFromDevice.IsEnabled = true;
            }
            catch (Exception ex)
            {
                _lastDetectedDevice = null;
                txtUsbInfo.Text = "لم يتم الحصول على معلومات الجهاز.";
                txtUsbStatus.Text = ex.Message;
                MessageBox.Show(ex.Message, "فحص جهاز USB", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            finally { btnCheckDevice.IsEnabled = true; }
        }

        private void CreateOrderFromDevice_Click(object sender, RoutedEventArgs e)
        {
            if (_lastDetectedDevice == null) return;
            DeviceServiceOrderRequested?.Invoke(_lastDetectedDevice, "تم إنشاء الطلب من معلومات هاتف مكتشفة عبر USB.");
        }

        private async void RebootRecovery_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("سيتم إرسال أمر إعادة تشغيل الهاتف إلى وضع Recovery. هل تريد المتابعة؟", "إعادة تشغيل الهاتف", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await ExecuteDeviceActionAsync("إعادة تشغيل للريكفري", () => _deviceTools.RebootToRecoveryAsync());
        }

        private async void RebootBootloader_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("سيتم إرسال أمر إعادة تشغيل الهاتف إلى وضع Bootloader / Fastboot. هل تريد المتابعة؟", "إعادة تشغيل الهاتف", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await ExecuteDeviceActionAsync("إعادة تشغيل إلى Bootloader", () => _deviceTools.RebootToBootloaderAsync());
        }

        private async void FastbootFormat_Click(object sender, RoutedEventArgs e)
        {
            btnCheckDevice.IsEnabled = false;
            try
            {
                txtUsbStatus.Text = "جارٍ التحقق من وجود جهاز Fastboot وقراءة product...";
                var product = await _deviceTools.GetFastbootProductAsync();
                if (!product.Success)
                {
                    MessageBox.Show(product.Output, "تعذر التحقق من Fastboot", MessageBoxButton.OK, MessageBoxImage.Warning);
                    txtUsbStatus.Text = product.Output;
                    return;
                }

                var first = MessageBox.Show(
                    "تم اكتشاف جهاز Fastboot بالرقم التسلسلي: " + product.DeviceSerial + "\n" + product.Output + "\n\nأمر fastboot -w سيمسح بيانات المستخدم والذاكرة المؤقتة، وقد يحذف الصور والملفات والإعدادات نهائياً. لا تستخدمه إلا بموافقة مالك الجهاز وبعد حفظ نسخة احتياطية.\n\nهل تريد الانتقال إلى تأكيد المسح النهائي؟",
                    "تحذير أول - مسح بيانات الهاتف", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (first != MessageBoxResult.Yes) { txtUsbStatus.Text = "تم إلغاء عملية الفورمات."; return; }

                var second = MessageBox.Show(
                    "هذا هو التأكيد الثاني والأخير. سيتم تنفيذ fastboot -w ثم fastboot reboot على الجهاز الذي تم اكتشافه الآن.\n\nهل تؤكد مسح بيانات الهاتف بالكامل؟",
                    "تأكيد نهائي للفورمات", MessageBoxButton.YesNo, MessageBoxImage.Stop);
                if (second != MessageBoxResult.Yes) { txtUsbStatus.Text = "تم إلغاء عملية الفورمات قبل المسح."; return; }

                txtUsbStatus.Text = "جارٍ تنفيذ المسح الرسمي عبر Fastboot. لا تفصل الكابل ولا تغلق التطبيق...";
                var result = await _deviceTools.FormatFastbootAsync(product.DeviceSerial);
                txtUsbStatus.Text = result.Success ? "اكتمل المسح وإعادة التشغيل." : result.Output;
                MessageBox.Show(result.Success ? result.ErrorMessage : result.Output, "نتيجة Fastboot", MessageBoxButton.OK,
                    result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                txtUsbStatus.Text = ex.Message;
                MessageBox.Show(ex.Message, "فورمات Fastboot", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { btnCheckDevice.IsEnabled = true; }
        }

        private async void OpenApn_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteDeviceActionAsync("فتح شاشة APN", () => _deviceTools.OpenApnSettingsAsync());
        }

        private async void OpenNetworkMode_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteDeviceActionAsync("فتح إعدادات وضع الشبكة", () => _deviceTools.OpenMobileNetworkSettingsAsync());
        }

        private async Task ExecuteDeviceActionAsync(string action, Func<Task<DeviceCommandResult>> operation)
        {
            txtUsbStatus.Text = "جارٍ " + action + "...";
            try
            {
                var result = await operation();
                txtUsbStatus.Text = result.Success ? action + " - تم إرسال الأمر بنجاح." : result.Output;
                if (!result.Success) MessageBox.Show(result.Output, action, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                txtUsbStatus.Text = ex.Message;
                MessageBox.Show(ex.Message, action, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ApnGuide_Click(object sender, RoutedEventArgs e)
        {
            var window = new Window
            {
                Title = "دليل إعدادات APN و4G لشبكات اليمن",
                Width = 720,
                Height = 640,
                MinWidth = 560,
                MinHeight = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                FlowDirection = FlowDirection.RightToLeft,
                Background = new SolidColorBrush(Color.FromRgb(247, 244, 237)),
                FontFamily = new FontFamily("Segoe UI")
            };
            var root = new DockPanel { Margin = new Thickness(14) };
            var close = new Button { Content = "إغلاق الدليل", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Left };
            close.Click += (s, args) => window.Close();
            DockPanel.SetDock(close, Dock.Bottom);
            root.Children.Add(close);
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = "إعداد نقاط الوصول واختيار شبكة 4G", FontSize = 20, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(30, 42, 56)), Margin = new Thickness(0, 0, 0, 10) });
            AddGuideSection(content, "يمن موبايل 4G", "اسم نقطة الوصول: Yemen Mobile 4G\nAPN: ymdata\nاسم المستخدم: ymdata\nكلمة المرور: ymdata\nمن إعدادات الشبكة اختر نمط LTE/4G/CDMA إذا كانت الشريحة والهاتف والخدمة تدعم ذلك.");
            AddGuideSection(content, "سبأفون", "لإعداد Android اليدوي: APN = internet، واترك بقية الحقول فارغة وفق تعليمات سبأفون الرسمية. يمكن طلب إعدادات الإنترنت آلياً بإرسال كلمة Net إلى 6633 وفق صفحة الأسئلة الشائعة للشركة.");
            AddGuideSection(content, "YOU", "تذكر صفحة خدمة 4G الرسمية أن الخدمة تعمل تلقائياً على الهواتف الداعمة بعد تفعيل/استبدال الشريحة عند الحاجة، وتعرض الرمز *504*2# للتحقق من دعم الهاتف للخدمة. عند الحاجة لإعداد يدوي، تظهر إرشادات حساب YOU الرسمية نقطة الوصول YOU-DATA؛ اترك اسم المستخدم وكلمة المرور فارغين ما لم تزودك الشركة بغير ذلك.");
            AddGuideSection(content, "واي (Y / Y Telecom)", "إعداد متداول غير مؤكد من مصدر رسمي: APN = Internet.ytel. قد تختلف القيم حسب الخدمة والشريحة والمنطقة؛ أكّدها من دعم شركة واي قبل استبدال إعداد موجود.");
            AddGuideSection(content, "قائمة اختبار الهاتف", "كود قائمة معلومات الهاتف: *#*#4636#*#*\nقد لا يعمل الكود على بعض الشركات أو واجهات Android. افتح معلومات الهاتف بحذر، ولا تغيّر وضع الشبكة إلى LTE only إلا إذا كنت تعرف أثر ذلك؛ فقد تتوقف المكالمات الصوتية على بعض الشبكات.");
            AddGuideSection(content, "خطوات عامة", "1) اختر شريحة SIM الصحيحة.\n2) افتح شبكات الهاتف المحمول ثم أسماء نقاط الوصول APN.\n3) أضف نقطة جديدة بالقيم الخاصة بشبكتك ثم احفظها واخترها.\n4) تأكد من تفعيل بيانات الهاتف وتوفر باقة/رصيد وتغطية 4G.\n5) أعد تشغيل بيانات الهاتف أو الجهاز عند الحاجة.\n6) إذا لم تظهر الشبكة، تحقق من دعم ترددات الهاتف والشريحة والخدمة ومن تعريف USB عند استخدام أدوات الفني.");
            content.Children.Add(new TextBlock
            {
                Text = "ملاحظة فنية: المعالج المكتشف للهاتف الحالي: " + (_lastDetectedDevice == null ? "لم يتم فحص جهاز" : _lastDetectedDevice.ProcessorFamily) + ". نوع المعالج لا يضمن دعم ترددات 4G؛ يلزم التحقق من طراز الهاتف وترددات الشبكة أيضاً.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(120, 80, 24)),
                Margin = new Thickness(2, 7, 2, 12)
            });
            scroll.Content = content;
            root.Children.Add(scroll);
            window.Content = root;
            window.ShowDialog();
        }

        private static void AddGuideSection(Panel parent, string title, string text)
        {
            var border = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(221, 211, 190)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11),
                Margin = new Thickness(0, 0, 0, 9)
            };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, FontSize = 15, Foreground = new SolidColorBrush(Color.FromRgb(30, 42, 56)), Margin = new Thickness(0, 0, 0, 5) });
            stack.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(65, 76, 88)), LineHeight = 21 });
            border.Child = stack;
            parent.Children.Add(border);
        }

        private void Recovery_Click(object sender, RoutedEventArgs e)
        {
            var result = _deviceTools.LaunchRecoveryTool();
            txtUsbStatus.Text = result.Message;
            MessageBox.Show(result.Message + (result.Success ? Environment.NewLine + Environment.NewLine + "تنبيه: لا تحفظ الملفات المستعادة على نفس كرت الذاكرة أو الفلاش الذي تستعيد منه." : String.Empty),
                "استعادة الصور والمحذوفات", MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            if (!result.Success) return;

            if (MessageBox.Show("هل تريد إنشاء طلب صيانة لتوثيق خدمة استعادة الصور والمحذوفات؟", "تسجيل تذكرة خدمة", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                DeviceServiceOrderRequested?.Invoke(_lastDetectedDevice, "طلب خدمة: استعادة الصور والمحذوفات من بطاقة ذاكرة أو وحدة USB. تم تشغيل أداة PhotoRec؛ يجب تحديد وسيط المصدر ووجهة استعادة مختلفة.");
        }
    }
}
