#!/usr/bin/env python3
"""Stage 14 static acceptance checks: settings, side navigation, invoice chronology and Stage 13 repairs.
This verifier checks source and XAML structure only. Windows MSBuild/runtime tests remain mandatory.
"""
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig", errors="replace")


def check(label, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print("PASS:", label)
    else:
        FAIL += 1
        print("FAIL:", label)


def balanced_csharp(text):
    depth = 0
    state = "code"
    escape = False
    index = 0
    while index < len(text):
        ch = text[index]
        nxt = text[index + 1] if index + 1 < len(text) else ""
        if state == "line":
            if ch == "\n":
                state = "code"
        elif state == "block":
            if ch == "*" and nxt == "/":
                state = "code"
                index += 1
        elif state in ("string", "char"):
            if escape:
                escape = False
            elif ch == "\\":
                escape = True
            elif (state == "string" and ch == '"') or (state == "char" and ch == "'"):
                state = "code"
        else:
            if ch == "/" and nxt == "/":
                state = "line"
                index += 1
            elif ch == "/" and nxt == "*":
                state = "block"
                index += 1
            elif ch == '"':
                state = "string"
            elif ch == "'":
                state = "char"
            elif ch == "{":
                depth += 1
            elif ch == "}":
                depth -= 1
                if depth < 0:
                    return False
        index += 1
    return depth == 0 and state not in ("string", "char", "block")


main = read("Views/MainWindow.xaml.cs")
main_xaml = read("Views/MainWindow.xaml")
settings_cs = read("Views/Pages/SettingsView.xaml.cs")
settings_xaml = read("Views/Pages/SettingsView.xaml")
invoices_cs = read("Views/Pages/InvoicesView.xaml.cs")
preview_cs = read("Views/PdfDocumentPreviewWindow.cs")
verify_ps = read("Scripts/verify-source.ps1")
workflow = read(".github/workflows/build-windows.yml")
project = read("Rashidi.Accountant.Windows.csproj")

# User-specified Stage 13 regressions.
check("PowerShell dashboard locator matches the self-closing Grid declaration", "$dashboardStart = $mainXamlText.IndexOf('<Grid x:Name=\"DashboardPanel\"')" in verify_ps and "IndexOf('<Grid x:Name=\"DashboardPanel\">')" not in verify_ps)
check("Invoices view imports CloudRow model namespace", "using Rashidi.Accountant.Windows.Models;" in invoices_cs)
check("WPF preview constructs TableRowGroup without unsupported IsHeader property", "var headerGroup = new TableRowGroup();" in preview_cs and "IsHeader = true" not in preview_cs)
check("Preview header group receives the golden header row", "headerGroup.Rows.Add(CreateRow(headers, headers, true" in preview_cs)

# Settings catalog and navigation are complete, scrollable and event-wired.
settings_tags = set(re.findall(r'Tag="([a-z_]+)"\s+Click="Section_Click"', settings_xaml))
expected_tags = {
    "account_profile", "personal", "language", "categories_and_services", "daily_closing_settings",
    "printing", "notifications", "whatsapp", "ai_assistant", "security", "users", "devices", "archive",
    "system", "smart_recap", "developer"
}
check("All 16 settings categories exactly match Android V1.3.77", settings_tags == expected_tags)
check("Settings sections cover Android business identity, preferences, language and categories",
      all(name in settings_tags for name in ["account_profile", "personal", "language", "categories_and_services"]))
check("Settings sections cover Android closing, printing, notifications, WhatsApp and AI",
      all(name in settings_tags for name in ["daily_closing_settings", "printing", "notifications", "whatsapp", "ai_assistant"]))
check("Settings sections cover Android security, users, archive, system, recap and developer",
      all(name in settings_tags for name in ["security", "users", "devices", "archive", "system", "smart_recap", "developer"]))
check("Settings navigation and content have independent scroll surfaces", settings_xaml.count("<ScrollViewer") >= 2)
check("Settings page search filters items and group headings", "SearchSettings_TextChanged" in settings_xaml and "hasVisibleItem" in settings_cs)
check("Settings supports real active-section visual state", "UpdateNavigationSelection();" in settings_cs and "button.BorderBrush = active" in settings_cs)
check("Settings surfaces update correctly in dark and light modes", "ApplySectionTheme()" in settings_cs and "settingsContentBorder.Background" in settings_cs and "settingsFooterBorder.Background" in settings_cs)
check("Settings selector values display Arabic labels but retain stable stored IDs", "DisplayOption(spec.Key, option)" in settings_cs and "Tag = option" in settings_cs)
check("Default cashbox and warehouse selectors are populated from active workspace data", "settings.SetLookupOptions(snapshot.Cashboxes, snapshot.Warehouses)" in main and "cashbox_lookup" in settings_cs and "warehouse_lookup" in settings_cs)
check("Personal preferences are persisted locally and applied to the workspace", all(token in main for token in ["settings.uiDensity", "settings.smallScreenMode", "_uiDensityPreference = setting.Value", "_smallScreenMode = setting.Value == \"1\""]))
check("Local settings cache is updated after save to prevent stale values on section changes", "view.SetLocalValue(setting.Key, setting.Value);" in main)
check("Local-only settings do not create empty cloud store patches", "if (patch.HasValues) patch[\"storeUpdatedAt\"]" in settings_cs and "if (patch.HasValues) _sync.QueueStorePatch(patch);" in main and "على هذا الجهاز." in main)
check("Settings validate decimal places, sync interval, notification delay and stock minimum", all(token in settings_cs for token in ["عدد الخانات العشرية", "فاصل المزامنة", "أيام التأخير", "حد المخزون الافتراضي"]))
check("Daily closing time validates a 24-hour HH:mm value", "TimeSpan.TryParseExact" in settings_cs and "21:00" in settings_cs)
check("Settings action buttons are wired to actual application operations", all(token in settings_cs and token in main for token in ["SaveRequested", "PinRequested", "LockRequested", "BackupRequested", "RestoreRequested", "DiagnosticsRequested", "UsersRequested"]))

# Sidebar routes, search and permission visibility.
drawer_markup = main_xaml.split('<StackPanel x:Name="drawerNavigation"', 1)[1].split('</StackPanel>', 1)[0]
drawer_tags = set(re.findall(r'<Button[^>]*Tag="([A-Za-z0-9_]+)"[^>]*Click="Navigate_Click"', drawer_markup))
expected_drawer = {"signIn", "notifications", "aiAssistant", "teamChat", "stockAdjustment", "annualClosings", "annualArchive", "archiveManager", "syncNow", "settings", "infoCenter"}
check("Sidebar holds every secondary destination exactly once", drawer_tags == expected_drawer)
# منع التكرار: أي قسم موجود في شريط التنقل أو القائمة المنسدلة لا يتكرر في القائمة الجانبية.
primary_destinations = {"dashboard", "accounts", "invoices", "sales", "statistics", "dailyTransactions", "serviceOrders", "printingCopyRecordsV31", "products", "reports", "dailyClosings"}
check("Sidebar repeats no destination that the top navigation already owns", not (drawer_tags & primary_destinations))
check("Sidebar uses a dedicated search and a vertically scrollable grouped list", "txtDrawerSearch" in main_xaml and "DrawerSearch_TextChanged" in main_xaml and '<ScrollViewer Grid.Row=\"2\" VerticalScrollBarVisibility=\"Auto\"' in main_xaml)
check("Sidebar filters inaccessible sections using granular permissions", "CanOpenSection(tag) ? Visibility.Visible : Visibility.Collapsed" in main and "button.Visibility = allowed && matches" in main)
check("Sidebar hides empty category headings during search and permission filtering", "var hasVisibleItem = false;" in main and "heading.Visibility = hasVisibleItem" in main)
check("Sidebar keeps selected section highlighted in gold", "var active = String.Equals(tag, _section" in main and 'BrushFromHex("#F2C557")' in main)
check("Navigation rejects unauthorized sections before page construction", "if (!CanOpenSection(requestedSection))" in main and "لا تملك الصلاحية اللازمة لفتح هذا القسم" in main)
check("Products workspace remains accessible to users granted stock-adjustment permission", 'case "products": return HasAnyPermission("view_products", "manage_products", "stock_adjustment")' in main)

# Invoice and quotation rows are chronologically newest first regardless of record type.
check("Invoice and quotation collections are explicitly ordered newest first", 'if (request.Collection == "invoices" || request.Collection == "quotations")' in main and ".OrderByDescending(InvoiceActivityTimestamp)" in main)
check("Invoice ordering uses business date and time with deterministic tie breakers", all(token in main for token in ["invoice[\"date\"]", "invoice[\"time\"]", ".ThenByDescending(r => r.Time", ".ThenByDescending(r => r.Reference"]))
check("Invoice date parsing supports ISO dates, compact yyyyMMdd and epoch seconds/milliseconds", "DateTimeOffset.TryParse(combined" in main and 'DateTime.TryParseExact(numericDate.ToString(CultureInfo.InvariantCulture), "yyyyMMdd"' in main and "numericDate < 100000000000L ? numericDate * 1000L : numericDate" in main)
check("Migrated invoice rows fall back to timestamp/createdAt/updatedAt/issuedAt", all('"' + key + '"' in main for key in ["timestamp", "createdAt", "updatedAt", "issuedAt"]))
sort_marker = main.find('if (request.Collection == "invoices" || request.Collection == "quotations")')
filter_marker = main.find('PassDateRange(row.Date, fromDate, toDate)')
check("Invoice sort runs after active tab and search/date filters", sort_marker > filter_marker >= 0 and 'builtRows = builtRows.OrderByDescending(InvoiceActivityTimestamp)' in main)

# Build wiring and static structural checks.
check("Stage 14 verifier runs before package restore and Release x86 build", "verify-stage14-settings-sidebar-latest-invoices.py" in workflow and workflow.index("verify-stage14-settings-sidebar-latest-invoices.py") < workflow.index("Restore NuGet packages"))
check("Requested Release x86 Rebuild remains configured in CI", "/t:Rebuild" in workflow and "/p:Configuration=Release" in workflow and "/p:Platform=x86" in workflow)
try:
    ET.parse(ROOT / "Views/Pages/SettingsView.xaml")
    ET.parse(ROOT / "Views/MainWindow.xaml")
    ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj")
    check("Settings XAML, main shell XAML and .NET Framework project parse as XML", True)
except Exception as exc:
    check("Settings/main/project XML parse: " + str(exc), False)
for rel, text in [
    ("Views/Pages/SettingsView.xaml.cs", settings_cs),
    ("Views/MainWindow.xaml.cs", main),
    ("Views/Pages/InvoicesView.xaml.cs", invoices_cs),
    ("Views/PdfDocumentPreviewWindow.cs", preview_cs),
]:
    check(rel + " has balanced C# lexical blocks", balanced_csharp(text))

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: static source/XAML checks only; this is not a substitute for verify-source.ps1 or a Windows MSBuild Release x86 rebuild.")
sys.exit(1 if FAIL else 0)
