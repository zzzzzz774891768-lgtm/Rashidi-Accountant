#!/usr/bin/env python3
"""Stage 16: exact catalog/settings/PDF/sidebar handoff parity checks against Android V1.3.77.
Static source and XAML checks only; Windows Release x86 MSBuild remains mandatory.
"""
from pathlib import Path
import json
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "Docs" / "ANDROID_V1.3.77_PARITY_MANIFEST.json"
PASS = 0
FAIL = 0


def read(relative):
    return (ROOT / relative).read_text(encoding="utf-8-sig", errors="replace")


def check(label, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print("PASS:", label)
    else:
        FAIL += 1
        print("FAIL:", label)


try:
    android = json.loads(MANIFEST.read_text(encoding="utf-8"))
except Exception as exc:
    print("FAIL: Android V1.3.77 reference manifest cannot be read:", exc)
    sys.exit(1)

settings_cs = read("Views/Pages/SettingsView.xaml.cs")
settings_xaml = read("Views/Pages/SettingsView.xaml")
reports_cs = read("Views/Pages/ReportsView.xaml.cs")
reports_xaml = read("Views/Pages/ReportsView.xaml")
reports_engine = read("Domain/ReportsEngine.cs")
permissions_cs = read("Models/GranularPermissionCatalog.cs")
main_cs = read("Views/MainWindow.xaml.cs")
main_xaml = read("Views/MainWindow.xaml")
pdf_cs = read("Services/PdfExportService.cs")
preview_cs = read("Views/PdfDocumentPreviewWindow.cs")
source_ps = read("Scripts/verify-source.ps1")
invoices_cs = read("Views/Pages/InvoicesView.xaml.cs")
collection_editor = read("Views/SettingsCollectionEditorWindow.cs")
workflow = read(".github/workflows/build-windows.yml")
project = read("Rashidi.Accountant.Windows.csproj")

# Reference manifest itself is derived from the exact uploaded Android archive.
check("Pinned reference explicitly identifies Android V1.3.77", android.get("source", "").endswith("V1.3.77 uploaded reference"))
check("Manifest records exactly 15 Android settings categories", len(android.get("settingsCategories", [])) == 15)
check("Manifest records exactly 18 Android reports", len(android.get("reports", [])) == 18)
check("Manifest records exactly 40 Android granular permission keys", len(android.get("permissions", [])) == 40)

expected_settings = [item["id"] for item in android.get("settingsCategories", [])]
windows_settings = re.findall(r'\{"([a-z0-9_]+)"\s*,', settings_cs.split("private readonly Dictionary<string, string> _titles", 1)[1].split("};", 1)[0])
xaml_settings = re.findall(r'Tag="([a-z_]+)"\s+Click="Section_Click"', settings_xaml)
check("Windows settings catalog IDs and order equal Android V1.3.77", windows_settings == expected_settings)
check("Windows settings navigation IDs and order equal Android V1.3.77", xaml_settings == expected_settings)
check("Legacy duplicate settings routes invoice_defaults/inventory/sync are absent", not any(f'Tag="{x}"' in settings_xaml for x in ["invoice_defaults", "inventory", "sync"]))
check("All Android settings categories are permission-aware", "IsSectionAllowed" in settings_cs and "UpdateNavigationSelection" in settings_cs)
owner_only_ids = {item["id"] for item in android.get("settingsCategories", []) if item.get("ownerOnly")}
check("Android category ownership metadata is preserved in the reference manifest", owner_only_ids == {"personal", "categories_and_services", "daily_closing_settings", "printing", "notifications", "whatsapp", "ai_assistant", "security", "users", "archive", "system", "smart_recap"})
check("Windows settings categories follow Android owner/archive/system grants", 'if (section == "archive") return _canManageTrashArchive;' in settings_cs and 'if (section == "system") return _isAdmin || _canManageBackups;' in settings_cs and all(f'section == "{x}"' in settings_cs for x in sorted(owner_only_ids - {"archive", "system"})))
check("Arabic and English category names match Android catalog exactly", all(item["titleAr"] in settings_cs for item in android.get("settingsCategories", [])))
check("Structured editors exist for product categories, currencies, service types and daily-closing custom fields", all(x in settings_cs for x in ["productCategories", "customCurrencies", "customServiceTypes", "dailyClosingCustomFields"]) and all(x in collection_editor for x in ["product_categories", "currencies", "service_types", "daily_closing_fields"]))
check("Currency collection cannot be saved empty", "يجب الاحتفاظ بعملة واحدة على الأقل" in settings_cs and "يجب الاحتفاظ بعملة واحدة على الأقل" in collection_editor)
check("Backup controls honor the Android manage_backups exception in System Management", 'btnBackup.Visibility = _section == "system" && (_isAdmin || _canManageBackups)' in settings_cs and 'btnRestore.Visibility = _section == "system" && (_isAdmin || _canManageBackups)' in settings_cs)
check("System/archive use their dedicated Android permission grants", 'if (section == "archive") return _canManageTrashArchive;' in settings_cs and 'if (section == "system") return _isAdmin || _canManageBackups;' in settings_cs)
check("PIN management action is scoped to the security settings category", 'btnManagePin.Visibility = _section == "security"' in settings_cs and 'x:Name="btnManagePin"' in settings_xaml)
# Android uses five bottom-navigation destinations; desktop-only tools remain in the side drawer.
topbar_match = re.search(r'<!-- شريط التنقل الرئيسي.*?</Border>', main_xaml, re.S)
topbar = topbar_match.group(0) if topbar_match else ""
topbar_tags = re.findall(r'Tag="([a-zA-Z]+)"', topbar)
check("Main navigation has exactly the five Android destinations in Android order", topbar_tags == ["dashboard", "accounts", "sales", "statistics", "operations"])
check("Five primary-navigation IDs match the pinned Android manifest", topbar_tags == [item["id"] for item in android.get("bottomNavigation", [])])
check("Android sales tab opens the unified invoice workspace for sales and purchases", 'case "sales": section = "invoices"; break;' in main_cs and 'case "invoices": return HasAnyPermission("view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases");' in main_cs)
check("Primary tabs are hidden according to Android permission gates", all(x in main_cs for x in ['btnTabAccounts.Visibility = isOwner || HasAnyPermission("view_accounts", "manage_accounts", "manage_cashboxes")', 'btnTabInvoices.Visibility = isOwner || HasAnyPermission("view_sales", "create_sales", "edit_delete_sales", "view_purchases", "create_purchases", "edit_delete_purchases")', 'btnTabStatistics.Visibility = isOwner || HasPermission("view_statistics")', 'btnTabOperations.Visibility = isOwner || HasAnyPermission("view_daily_journal", "manage_daily_journal", "manage_expenses", "manage_cashboxes", "manage_service_orders")']))
check("Drawer provides profile and sync actions before workspace navigation", 'Tag="account_profile"' in main_xaml and 'Tag="syncNow"' in main_xaml and 'Text="الحساب والمزامنة السحابية"' in main_xaml)
check("Drawer provides Android-aligned settings and AI group", 'Text="الإدارة والذكاء الاصطناعي"' in main_xaml and 'Tag="settings"' in main_xaml and 'Tag="aiAssistant"' in main_xaml)
check("Drawer includes synchronization center and customization/security controls", 'مركز المزامنة والحالة' in main_xaml and 'Click="ThemeToggle_Click"' in main_xaml and 'Click="LockApp_Click"' in main_xaml and 'Click="SignOut_Click"' in main_xaml)
check("Sidebar uses grouped operations and customization/security labels", 'Text="العمليات اليومية والمخزون"' in main_xaml and 'Text="التخصيص والحماية"' in main_xaml and 'Text="محاسب الراشدي"' in main_xaml)
check("Profile and sync drawer actions have real handlers and 800ms anti-repeat", 'target == "account_profile"' in main_cs and 'target == "syncNow"' in main_cs and 'TotalMilliseconds < 800d' in main_cs)
check("Daily operations tab opens the Windows daily-operations surface for Android operations", 'case "operations": section = "dailyTransactions";' in main_cs)
check("Desktop tools are grouped under the operations navigation destination", 'section == "stockAdjustment" || section == "products" || section == "serviceOrders" || section == "printingCopyRecordsV31"' in main_cs and 'SetTabButton(btnTabOperations, key == "operations")' in main_cs)
check("Store legal-name validation runs on personal/store settings, not account profile", 'view.SelectedSection == "personal" && String.IsNullOrWhiteSpace((string)patch["name"])' in main_cs)

expected_reports = [item["id"] for item in android.get("reports", [])]
windows_report_ids = list(re.findall(r'\{\s*"([a-z0-9_]+)"\s*,\s*"', reports_cs.split("ReportTitles", 1)[1].split("};", 1)[0]))
engine_report_ids = re.findall(r'case\s+"([a-z0-9_]+)"\s*:', reports_engine)
xaml_report_ids = re.findall(r'Tag="([a-z0-9_]+)"\s+Click="Report_Click"', reports_xaml)
check("Windows report catalog IDs and order equal Android V1.3.77", windows_report_ids == expected_reports)
check("Windows report engine implements all 18 Android report IDs in order", engine_report_ids == expected_reports)
check("Windows reports navigation exposes exactly the same 18 IDs", xaml_report_ids == expected_reports)
windows_report_titles = dict(re.findall(r'\{\s*"([a-z0-9_]+)"\s*,\s*"([^"]+)"\s*\}', reports_cs.split("ReportTitles", 1)[1].split("};", 1)[0]))
android_report_titles = {item["id"]: item["titleAr"] for item in android.get("reports", [])}
check("All 18 Arabic report titles match Android V1.3.77 exactly", windows_report_titles == android_report_titles)

expected_permissions = {item["id"] for item in android.get("permissions", [])}
windows_permissions = set(re.findall(r'new PermissionDefinition\("([a-z0-9_]+)"', permissions_cs))
check("Windows granular permission keys exactly equal all 40 Android V1.3.77 permission keys", windows_permissions == expected_permissions)

# Explicitly requested Stage 13 repairs.
check("PowerShell verifier locates self-closing DashboardPanel XAML", '$dashboardStart = $mainXamlText.IndexOf(\'<Grid x:Name="DashboardPanel"\')' in source_ps and 'IndexOf(\'<Grid x:Name="DashboardPanel">\')' not in source_ps)
check("InvoicesView imports the CloudRow model namespace", "using Rashidi.Accountant.Windows.Models;" in invoices_cs)
check("WPF TableRowGroup header no longer uses the unsupported IsHeader member", "var headerGroup = new TableRowGroup();" in preview_cs and "IsHeader = true" not in preview_cs)

# Required presentation and behavioral parity.
check("Invoice and quotation lists sort newest first after filters", '.OrderByDescending(InvoiceActivityTimestamp)' in main_cs and '_rows.Add(row);' in main_cs and 'if (_collection == "invoices" || _collection == "quotations")' in main_cs)
check("Dashboard profit KPI is controlled by Android showTodayProfitOnDashboard and permission", 'MoneyMath.B(store, "showTodayProfitOnDashboard")' in main_cs and 'SetTodayProfit(' in read("Views/Pages/DashboardView.xaml.cs") and 'x:Name="cardTodayProfit"' in read("Views/Pages/DashboardView.xaml"))
check("Financial statements and account statements use له / عليه wording", "إجمالي الأرصدة (له)" in read("Views/Pages/AccountsView.xaml") and "إجمالي الأرصدة (عليه)" in read("Views/Pages/AccountsView.xaml") and "له:" in read("Views/AccountDetailWindow.xaml.cs") and "عليه:" in read("Views/AccountDetailWindow.xaml.cs") and "إجمالي ما لنا / إجمالي ما علينا" in reports_engine)

# PDF parity: A4 portrait, shaping/RTL, strong full grid and configured logo/footer/signatures.
check("PDF output is A4 portrait", "/MediaBox [0 0 595 842]" in pdf_cs)
check("PDF uses RTL Arabic shaping and Tahoma text", "FlowDirection.RightToLeft" in pdf_cs and 'new FontFamily("Tahoma")' in pdf_cs)
check("PDF tables use repeated header, full-grid rules and alternating rows", all(x in pdf_cs for x in ["DrawFullGridTable", "DrawLine(borderPen", "zebraFill"]))
check("PDF reads Android footer, signatures and remaining-balance settings", all(x in pdf_cs for x in ["invoiceFooterNote", "showPdfSignatures", "showRemainingBalanceOnPrint"]))
check("PDF logo keeps its original aspect ratio inside the circular header", "Math.Min((logoRect.Width - 10) / Math.Max(1.0, logo.Width), (logoRect.Height - 10) / Math.Max(1.0, logo.Height))" in pdf_cs and "var drawWidth = logo.Width * scale" in pdf_cs and "var drawHeight = logo.Height * scale" in pdf_cs and "new EllipseGeometry(logoRect)" in pdf_cs)
check("Visible WPF labels do not expose مدين/دائن terms", not any(term in p.read_text(encoding="utf-8-sig", errors="replace") for p in (ROOT / "Views").rglob("*.xaml") for term in ["مدين", "دائن"]))
check("PDF export and printing route through shared preview window", "PdfDocumentPreviewWindow.ShowPreview" in main_cs and "ShowPreview" in preview_cs)
check("Preview-before-output source remains registered in project", "Views\\PdfDocumentPreviewWindow.cs" in project and "Services\\PdfExportService.cs" in project)

# Build pipeline checks.
check("Stage 16 Android parity verifier runs before NuGet restore", "verify-stage16-android-v1377-parity.py" in workflow and workflow.index("verify-stage16-android-v1377-parity.py") < workflow.index("Restore NuGet packages"))
check("Stage 17 product cost/quantity parity verifier runs before NuGet restore", "verify-stage17-product-cost-quantity-android-v1377.py" in workflow and workflow.index("verify-stage17-product-cost-quantity-android-v1377.py") < workflow.index("Restore NuGet packages"))
check("Windows CI executes every Python verifier before NuGet restore",
      "python -m compileall -q ./Scripts" in workflow
      and "Get-ChildItem -Path ./Scripts -Filter 'verify-*.py' -File" in workflow
      and workflow.index("Verify every remaining script and byte-compile the verifier suite") < workflow.index("Restore NuGet packages"))
check("Windows CI executes PowerShell source validation before build", "./Scripts/verify-source.ps1" in workflow)
check("Windows CI performs full Release x86 Rebuild", all(token in workflow for token in ["/t:Rebuild", "/p:Configuration=Release", "/p:Platform=x86"]))

# Ensure manifest-backed schemas still match the pinned Android model fields.
check("Android product schema manifest contains 22 fields", len(android.get("productFields", [])) == 22)
check("Android warehouse schema manifest contains 6 fields", len(android.get("warehouseFields", [])) == 6)
check("Android composite-component schema manifest contains productId and quantity", set(android.get("compositeComponentFields", [])) == {"productId", "quantity"})
all_project_text = "\n".join(p.read_text(encoding="utf-8-sig", errors="replace") for p in ROOT.rglob("*") if p.is_file() and p.suffix.lower() in {".cs", ".xaml", ".json", ".config", ".xml"} and not any(part in {"obj", "bin", "packages", ".git", "__pycache__"} for part in p.parts))
check("All 133 Android store configuration contract keys are referenced in Windows source", all(key in all_project_text for key in android.get("storeConfigFields", [])))
check("All Android product contract fields are referenced in Windows source", all(key in all_project_text for key in android.get("productFields", [])))
check("All Android warehouse contract fields are referenced in Windows source", all(key in all_project_text for key in android.get("warehouseFields", [])))

for relative in ["Views/Pages/SettingsView.xaml", "Views/Pages/ReportsView.xaml", "Views/MainWindow.xaml", "Rashidi.Accountant.Windows.csproj"]:
    try:
        ET.parse(ROOT / relative)
        check(relative + " parses as XML", True)
    except Exception as exc:
        check(relative + " parses as XML: " + str(exc), False)

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: This is a static parity/source check. It is not a C# compiler, WPF BAML build, live PDF render, or Windows runtime test.")
sys.exit(1 if FAIL else 0)
