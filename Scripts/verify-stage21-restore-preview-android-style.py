from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

def check(name, condition):
    print(("PASS: " if condition else "FAIL: ") + name)
    return bool(condition)

results = []
main = read("Views/MainWindow.xaml.cs")
start = main.index("        private async Task RestoreBackupCoreAsync()")
end = main.index("        private void Print_Click", start)
restore = main[start:end]
preview = read("Views/PdfDocumentPreviewWindow.cs")
pdf = read("Services/PdfExportService.cs")
account = read("Views/AccountDetailWindow.xaml.cs")
settings_xaml = read("Views/Pages/SettingsView.xaml")
settings_cs = read("Views/Pages/SettingsView.xaml.cs")
app_xaml = read("App.xaml")
main_xaml = read("Views/MainWindow.xaml")

results.append(check("Restore checks PIN only when an enabled PIN already exists", "PinLockWindow.IsPinEnabled(_local) && !RequireSensitiveActionPin" in restore))
results.append(check("Restore does not demand PIN setup when PIN is absent", "تعيين" not in restore and "إنشاء" not in restore and "PinLockWindow.IsPinEnabled(_local)" in restore))
results.append(check("Restore shows two separate confirmations", restore.count("MessageBox.Show(") >= 3 and "التأكيد الأول من اثنين" in restore and "التأكيد النهائي — 2 من 2" in restore))
results.append(check("Both confirmations precede the actual import", restore.index("var firstConfirmation") < restore.index("var secondConfirmation") < restore.index("_sync.ImportBackup")))
results.append(check("Restore is still cancelled immediately when either confirmation is declined", restore.count("!= MessageBoxResult.Yes) return;") >= 2))
results.append(check("PDF preview starts in continuous scroll mode", "ViewingMode = FlowDocumentReaderViewingMode.Scroll" in preview))
results.append(check("PDF preview opens at readable 110% zoom with adjustable zoom limits", "Zoom = 110" in preview and "MinZoom = 70" in preview and "MaxZoom = 200" in preview))
results.append(check("PDF preview preserves native Find and WPF document rendering", "FlowDocumentReader" in preview and "IsFindEnabled = true" in preview and "Document = _document" in preview))
results.append(check("PDF preview keeps print disabled until explicit print action", "IsPrintEnabled = false" in preview and "Print_Click" in preview))
results.append(check("Preview and PDF export share the invalid-system-clock date fallback", "ResolveReportDate(DateTime.Now, safeHeaders, safeRows)" in preview and "ResolveReportDate(DateTime.Now, safeHeaders, safeRows)" in pdf))
results.append(check("Fallback date uses the latest valid transaction date without changing ledger data", "latest = parsed" in pdf and "return latest == DateTime.MinValue ? systemDate : latest" in pdf))
results.append(check("Account statement period and file name use the resolved report date", "var reportDate = PdfExportService.ResolveReportDate(DateTime.Now, headers, previewRows);" in account and 'reportDate.ToString("yyyy-MM-dd"' in account))
results.append(check("Settings navigation is redesigned as light Android-style card navigation", 'x:Name="settingsNavigationBorder"' in settings_xaml and 'CornerRadius="15"' in settings_xaml and 'Background="{StaticResource AppSurfaceBrush}"' in settings_xaml))
results.append(check("Settings selection, cards and dark mode use the Android palette", '"#FFF3C4"' in settings_cs and '"#1B2742"' in settings_cs and 'settingsNavigationBorder.Background' in settings_cs))
results.append(check("Global app palette matches the Android pearl/obsidian/gold visual tokens", 'Color="#FFFAF6EC"' in app_xaml and 'Color="#FF090F1D"' in app_xaml and 'Color="#FFF5B800"' in app_xaml))
results.append(check("Main application window dimensions are preserved", 'Height="820" Width="1440" MinHeight="680" MinWidth="1024"' in main_xaml))
for path in ["App.xaml", "Views/MainWindow.xaml", "Views/Pages/SettingsView.xaml"]:
    try:
        ET.parse(ROOT / path)
        results.append(check("XML parses: " + path, True))
    except Exception as ex:
        results.append(check("XML parses: " + path + " (" + str(ex) + ")", False))

passed = sum(1 for result in results if result)
failed = len(results) - passed
print("RESULT: %d passed, %d failed" % (passed, failed))
print("LIMITATION: Source/XAML regression only; run Windows MSBuild and actual WPF restore/PDF preview tests in GitHub Actions.")
raise SystemExit(1 if failed else 0)
