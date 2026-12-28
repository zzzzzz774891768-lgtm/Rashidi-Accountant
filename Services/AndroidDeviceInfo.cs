using System;

namespace Rashidi.Accountant.Windows.Services
{
    public sealed class AndroidDeviceInfo
    {
        public string Model { get; set; }
        public string Manufacturer { get; set; }
        public string DeviceName { get; set; }
        public string BoardPlatform { get; set; }
        public string Hardware { get; set; }
        public string ProcessorFamily { get; set; }
        public string AndroidVersion { get; set; }
        public string SerialNumber { get; set; }
        public string BatterySummary { get; set; }

        public string ToDisplayText()
        {
            return "الموديل: " + Show(Model) + "   |   الشركة: " + Show(Manufacturer) + Environment.NewLine +
                   "اسم الجهاز: " + Show(DeviceName) + "   |   المعالج: " + Show(ProcessorFamily) + Environment.NewLine +
                   "إصدار Android: " + Show(AndroidVersion) + "   |   الرقم التسلسلي: " + Show(SerialNumber) + Environment.NewLine +
                   "المنصة: " + Show(BoardPlatform) + "   |   Hardware: " + Show(Hardware) + Environment.NewLine +
                   "البطارية: " + Show(BatterySummary);
        }

        private static string Show(string value) { return String.IsNullOrWhiteSpace(value) ? "غير متاح" : value.Trim(); }
    }
}
