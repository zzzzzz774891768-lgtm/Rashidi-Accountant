#!/usr/bin/env python3
"""Cross-platform structural checks for the legacy explicit-file WPF project.
This is not a C# compiler and does not replace MSBuild or runtime tests.
"""
from __future__ import annotations
import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MSBUILD_NS = {"m": "http://schemas.microsoft.com/developer/msbuild/2003"}
XAML_NS = "http://schemas.microsoft.com/winfx/2006/xaml"
EVENT_ATTRS = {
    "Click", "Loaded", "Closing", "PreviewKeyDown", "SelectionChanged",
    "TextChanged", "MouseDoubleClick", "KeyDown", "PreviewKeyUp", "KeyUp",
    "Checked", "Unchecked", "LostFocus", "GotFocus", "PreviewTextInput",
    "DropDownClosed", "ContentRendered", "PasswordChanged", "ValueChanged",
}

def fail(message: str) -> None:
    print("FAIL:", message, file=sys.stderr)
    raise SystemExit(1)

def normalized(p: Path) -> str:
    return p.as_posix()

required = [
    ".github/workflows/build-windows.yml", "Rashidi.Accountant.Windows.sln",
    "Rashidi.Accountant.Windows.csproj", "App.xaml", "App.xaml.cs",
    "Views", "Domain", "Infrastructure", "Installer", "Scripts/verify-source.ps1",
    "Scripts/verify-stage11-invoice-products-preview.py",
]
for name in required:
    if not (ROOT / name).exists():
        fail(f"missing root item: {name}")

try:
    project = ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj").getroot()
    ET.parse(ROOT / "App.config")
    ET.parse(ROOT / "packages.config")
except Exception as exc:
    fail(f"invalid csproj/App.config/packages.config XML: {exc}")

solution = (ROOT / "Rashidi.Accountant.Windows.sln").read_text(encoding="utf-8-sig")
for token in ["Debug|x86", "Release|x86", "ActiveCfg = Release|x86", "Build.0 = Release|x86"]:
    if token not in solution:
        fail(f"solution must map x86 build configuration: {token}")

properties = {}
for node in project.findall(".//m:PropertyGroup", MSBUILD_NS):
    for key in ("TargetFrameworkVersion", "LangVersion", "PlatformTarget", "Prefer32Bit", "Platforms"):
        el = node.find("m:" + key, MSBUILD_NS)
        if el is not None and el.text:
            properties[key] = el.text.strip()
expected = {"TargetFrameworkVersion": "v4.8", "LangVersion": "7.3", "PlatformTarget": "x86", "Prefer32Bit": "false", "Platforms": "x86"}
for key, value in expected.items():
    if properties.get(key) != value:
        fail(f"{key} must be {value!r}, found {properties.get(key)!r}")

registered = {"Compile": set(), "Page": set(), "ApplicationDefinition": set()}
for kind in registered:
    for node in project.findall(".//m:" + kind, MSBUILD_NS):
        include = node.attrib.get("Include", "").replace("\\", "/")
        if include:
            registered[kind].add(include)
actual_cs = {normalized(p.relative_to(ROOT)) for p in ROOT.rglob("*.cs") if not set(p.parts) & {"bin", "obj", "packages", "artifacts", ".git"}}
actual_xaml = {normalized(p.relative_to(ROOT)) for p in ROOT.rglob("*.xaml") if not set(p.parts) & {"bin", "obj", "packages", "artifacts", ".git"}}
# ملفات برمجة الجوال انتقلت إلى PhoneTools؛ بقاؤها القديم في المستودع لا يوقف البناء.
_retired = {normalized(Path(n)) for n in ['Services/DeviceToolsService.cs', 'Services/PhoneOutputTranslator.cs', 'Services/PhoneProgrammingService.cs', 'Views/PhoneProgrammingWindow.xaml.cs', 'Services/PhoneNetworkService.cs', 'Views/AppPickerWindow.cs', 'Views/ApnEditorWindow.cs', 'Views/PhoneProgrammingWindow.xaml']}
actual_cs -= (_retired - registered["Compile"])
actual_xaml = {x for x in actual_xaml if x not in _retired}
if actual_cs != registered["Compile"]:
    fail(f"csproj Compile mismatch; missing={sorted(actual_cs-registered['Compile'])}, stale={sorted(registered['Compile']-actual_cs)}")
if (actual_xaml - {"App.xaml"}) != registered["Page"]:
    fail(f"csproj Page mismatch; missing={sorted((actual_xaml-{ 'App.xaml'})-registered['Page'])}, stale={sorted(registered['Page']-(actual_xaml-{ 'App.xaml'}))}")
if registered["ApplicationDefinition"] != {"App.xaml"}:
    fail("App.xaml must be the only ApplicationDefinition")

xaml_count = 0
for xaml_path in ROOT.rglob("*.xaml"):
    if set(xaml_path.parts) & {"bin", "obj", "packages", "artifacts", ".git"}:
        continue
    try:
        doc = ET.parse(xaml_path).getroot()
    except Exception as exc:
        fail(f"invalid XAML {xaml_path.relative_to(ROOT)}: {exc}")
    xaml_count += 1
    # A visible button must perform an event/command or be explicitly disabled; avoid decorative dead controls.
    for element in doc.iter():
        if element.tag.endswith("}Button"):
            has_action = ("Click" in element.attrib) or ("Command" in element.attrib)
            explicitly_disabled = str(element.attrib.get("IsEnabled", "true")).lower() == "false"
            if not has_action and not explicitly_disabled:
                label = element.attrib.get("Content", "(no label)")
                fail(f"active Button lacks a Click/Command or disabled state in {xaml_path.relative_to(ROOT)}: {label}")
    # x:Name collisions in a window/user-control namescope cause WPF compile/runtime errors.
    xaml_names = [element.attrib.get("{" + XAML_NS + "}Name") for element in doc.iter()]
    xaml_names = [name for name in xaml_names if name]
    duplicates = sorted({name for name in xaml_names if xaml_names.count(name) > 1})
    if duplicates:
        fail(f"duplicate x:Name values in {xaml_path.relative_to(ROOT)}: {duplicates}")
    class_name = doc.attrib.get("{" + XAML_NS + "}Class")
    if class_name and xaml_path.name != "App.xaml":
        code_path = Path(str(xaml_path) + ".cs")
        if not code_path.exists():
            fail(f"missing code-behind: {code_path.relative_to(ROOT)}")
        code = code_path.read_text(encoding="utf-8-sig", errors="replace")
        for element in doc.iter():
            for attr, handler in element.attrib.items():
                if attr in EVENT_ATTRS and re.search(r"\b" + re.escape(handler) + r"\s*\(", code) is None:
                    fail(f"missing handler {handler} in {code_path.relative_to(ROOT)}")

# Lightweight C# delimiter/lexical sanity check. This catches truncation and unbalanced
# blocks, but is intentionally not presented as a C# 7.3 compiler.
def check_csharp_delimiters(path: Path) -> None:
    source = path.read_text(encoding="utf-8-sig", errors="replace")
    stack = []
    pairs = {")": "(", "]": "[", "}": "{"}
    state = "code"
    i = 0
    while i < len(source):
        ch = source[i]
        nxt = source[i + 1] if i + 1 < len(source) else ""
        if state == "code":
            if ch == "/" and nxt == "/": state = "line"; i += 2; continue
            if ch == "/" and nxt == "*": state = "block"; i += 2; continue
            if ch == "@" and nxt == '"': state = "verbatim"; i += 2; continue
            if ch == "$" and nxt == "@" and i + 2 < len(source) and source[i + 2] == '"': state = "verbatim"; i += 3; continue
            if ch == "@" and nxt == "$" and i + 2 < len(source) and source[i + 2] == '"': state = "verbatim"; i += 3; continue
            if ch == "$" and nxt == '"': state = "string"; i += 2; continue
            if ch == '"': state = "string"; i += 1; continue
            if ch == "'": state = "char"; i += 1; continue
            if ch in "([{": stack.append((ch, i))
            elif ch in ")]}":
                if not stack or stack[-1][0] != pairs[ch]:
                    fail(f"unbalanced delimiter in {path.relative_to(ROOT)} at offset {i}")
                stack.pop()
            i += 1
        elif state == "line":
            if ch == "\n": state = "code"
            i += 1
        elif state == "block":
            if ch == "*" and nxt == "/": state = "code"; i += 2
            else: i += 1
        elif state == "string":
            if ch == "\\": i += 2
            elif ch == '"': state = "code"; i += 1
            else: i += 1
        elif state == "verbatim":
            if ch == '"' and nxt == '"': i += 2
            elif ch == '"': state = "code"; i += 1
            else: i += 1
        elif state == "char":
            if ch == "\\": i += 2
            elif ch == "'": state = "code"; i += 1
            else: i += 1
    if state in {"string", "verbatim", "char", "block"} or stack:
        fail(f"unterminated lexical construct or block in {path.relative_to(ROOT)}")

for source_file in ROOT.rglob("*.cs"):
    if not set(source_file.parts) & {"bin", "obj", "packages", "artifacts", ".git"}:
        check_csharp_delimiters(source_file)

# Check namespaces on source files that use common LINQ extension methods.
linq_methods = re.compile(r"\.(?:Where|Select|Any|All|FirstOrDefault|First|OrderBy|OrderByDescending|ThenBy|ThenByDescending|ToList|ToDictionary|Sum|Average|Distinct|GroupBy|OfType|SelectMany|Aggregate|SingleOrDefault|LastOrDefault|Take|Skip|Count)\s*\(")
for source_file in ROOT.rglob("*.cs"):
    if set(source_file.parts) & {"bin", "obj", "packages", "artifacts", ".git"}:
        continue
    source = source_file.read_text(encoding="utf-8-sig")
    if linq_methods.search(source) and "using System.Linq;" not in source and "System.Linq." not in source:
        fail(f"LINQ extension usage without System.Linq import: {source_file.relative_to(ROOT)}")

# Verify Firebase project coordinates while keeping the client key outside source control.
try:
    firebase = json.loads((ROOT / "Configuration/firebase.json").read_text(encoding="utf-8-sig"))
except Exception as exc:
    fail(f"invalid Firebase project config JSON: {exc}")
if firebase.get("projectId") != "accountant-al-rashidi":
    fail("Firebase Project ID does not match the inspected Android project")
if firebase.get("databaseUrl", "").rstrip("/") != "https://accountant-al-rashidi-default-rtdb.firebaseio.com":
    fail("Firebase databaseUrl does not match the inspected Android project")
google_services_path = ROOT / "Configuration/source-google-services.json"
try:
    google_services = json.loads(google_services_path.read_text(encoding="utf-8-sig"))
    google_project = google_services.get("project_info", {}).get("project_id")
    google_database = google_services.get("project_info", {}).get("firebase_url", "").rstrip("/")
    google_key = google_services.get("client", [])[0].get("api_key", [])[0].get("current_key")
except Exception as exc:
    fail(f"invalid bundled Google Services config: {exc}")
if google_project != firebase.get("projectId") or google_database != firebase.get("databaseUrl", "").rstrip("/"):
    fail("bundled Google Services config does not match the Windows Firebase project")
if not google_key:
    fail("bundled Google Services config has no Firebase client API key")
csproj_text = (ROOT / "Rashidi.Accountant.Windows.csproj").read_text(encoding="utf-8-sig")
if 'Configuration\\source-google-services.json' not in csproj_text or 'CopyToOutputDirectory>PreserveNewest' not in csproj_text:
    fail("Firebase Google Services client config is not copied to the runtime output")
firebase_config_cs = (ROOT / "Infrastructure/FirebaseConfig.cs").read_text(encoding="utf-8-sig")
if "RASHIDI_FIREBASE_API_KEY" not in firebase_config_cs or "source-google-services.json" not in firebase_config_cs or "projectId" not in firebase_config_cs:
    fail("Firebase runtime config does not resolve and verify its bundled client key")

paths = (ROOT / "Infrastructure/FirebasePaths.cs").read_text(encoding="utf-8-sig")
for token in [
    "rashidi_cloud_", "rashidi_user_directory", "invitation_codes", "rashidi_deleted_rooms_guard",
    "deleted_items", "kicked_devices", "accounts", "products", "warehouses", "invoices",
    "transactions", "stockMovements", "stockAdjustments", "dailyJournalEntries",
    "dailyRepaymentSchedules", "dailyClosings", "serviceOrders", "printingCopyRecordsV31",
    "quotations", "users", "devices", "auditLogs",
]:
    if token not in paths:
        fail(f"Firebase path missing: {token}")

app_cs = (ROOT / "App.xaml.cs").read_text(encoding="utf-8-sig")
tls = app_cs.find("SecurityProtocol |=")
startup = app_cs.find("base.OnStartup")
if tls < 0 or startup < 0 or tls > startup or "SecurityProtocolType.Tls12" not in app_cs or "Tls11" in app_cs:
    fail("TLS must be enabled before base.OnStartup")

session_cs = (ROOT / "Services/SessionService.cs").read_text(encoding="utf-8-sig")
for token in ["invitationCodeUsed", "used_by_uid", "is_used", "GetWithEtagAsync", "PutIfMatchAsync", "ReleaseInvitationClaimAsync"]:
    if token not in session_cs:
        fail(f"owner invitation invariant missing: {token}")

workflow = (ROOT / ".github/workflows/build-windows.yml").read_text(encoding="utf-8-sig")
# The repository workflow imports an uploaded source ZIP (phone upload) and keeps some
# checks informational by design. Required verifiers must still block the build.
for token in ["Get-ChildItem -Path ./Scripts -Filter 'verify-*.py' -File", 'throw "Verifier failed: $script"']:
    if token not in workflow:
        fail(f"CI must run the verifiers and block on failure: {token}")
for token in ["main", "master", "workflow_dispatch", "contents: write", "retention-days: 1", "gh release create", "gh release upload", "Rashidi-Accountant-Setup-x86.exe", "Rashidi-Accountant-Portable-x86.zip"]:
    if token not in workflow:
        fail(f"workflow requirement missing: {token}")
assembly_info = (ROOT / "Properties/AssemblyInfo.cs").read_text(encoding="utf-8-sig")
installer_iss = (ROOT / "Installer/Rashidi-Accountant.iss").read_text(encoding="utf-8-sig")
if 'AssemblyVersion("1.3.82.0")' not in assembly_info or 'AssemblyFileVersion("1.3.82.0")' not in assembly_info:
    fail("Assembly version metadata must be 1.3.82.0")
if '#define AppVersion "1.3.82"' not in installer_iss:
    fail("Installer version metadata must be 1.3.82")

# Regression checks for the exact failures previously reported.
csproj_text = (ROOT / "Rashidi.Accountant.Windows.csproj").read_text(encoding="utf-8-sig")
for token in [
    r"packages\Stub.System.Data.SQLite.Core.NetFramework.1.0.119.0\lib\net46\System.Data.SQLite.dll",
    r"packages\Stub.System.Data.SQLite.Core.NetFramework.1.0.119.0\build\net46\x86\SQLite.Interop.dll",
]:
    if token not in csproj_text:
        fail(f"SQLite reference path regression: {token}")
for token in [r"<OutputPath>bin\Debug\x86\</OutputPath>", r"<OutputPath>bin\Release\x86\</OutputPath>", r"<Link>x86\SQLite.Interop.dll</Link>", "CopySQLiteInteropToX86Output", "DestinationFolder=\"$(TargetDir)x86\""]:
    if token not in csproj_text:
        fail(f"x86 output layout regression: {token}")

local_store = (ROOT / "Infrastructure/LocalStore.cs").read_text(encoding="utf-8-sig")
party_voucher = (ROOT / "Views/PartyVoucherWindow.xaml.cs").read_text(encoding="utf-8-sig")
sync_cs = (ROOT / "Services/CloudSyncService.cs").read_text(encoding="utf-8-sig")
if "using System.Linq;" not in local_store:
    fail("LocalStore.cs must import System.Linq")
for name, source in [("PartyVoucherWindow.xaml.cs", party_voucher), ("CloudSyncService.cs", sync_cs)]:
    if "using Rashidi.Accountant.Windows.Domain;" not in source:
        fail(f"{name} must import the Domain namespace")
rest = (ROOT / "Infrastructure/FirebaseRestClient.cs").read_text(encoding="utf-8-sig")
if "TimeSpan.FromSeconds(120)" not in rest or "GetBaseException" not in rest:
    fail("Firebase HTTP timeout/probe error propagation regression")
probe = re.search(r"Task<bool>\s+ProbeAsync[\s\S]*?\n        }", rest)
if not probe or "catch" not in probe.group(0) or "throw new InvalidOperationException" not in probe.group(0):
    fail("ProbeAsync must propagate the actual connection cause")
device_method = re.search(r"GetDeviceId[\s\S]*?private static string ReadMachineGuid", session_cs)
if "MachineGuid" not in session_cs or "SHA256.Create()" not in session_cs or not device_method or "Guid.NewGuid()" in device_method.group(0):
    fail("Device ID must be stable and derived from MachineGuid, not random GUID")
if '"MACHINEGUID|" + machineGuid.Trim().ToUpperInvariant()' not in session_cs or "Environment.MachineName" not in session_cs:
    fail("Stable device identity must include MachineGuid and computer name in its SHA-256 fingerprint")
for token in ["EnsureDeviceAuthorizationAsync", "IsSubUserAccessDenied", 'dir["cloudRoomId"]']:
    if token not in session_cs:
        fail(f"Android directory/device security parity missing {token}")
if "coreCollections" not in sync_cs or "SyncWarning?.Invoke" not in sync_cs or "continue;" not in sync_cs:
    fail("Optional collection reads must not block the required core collections")
if "ApplyBatch(mutations, false)" not in sync_cs or "ActivateLocalOnlySession" not in sync_cs:
    fail("Local-only mode must persist locally without a Firebase outbox")
auth_xaml = (ROOT / "Views/AuthWindow.xaml").read_text(encoding="utf-8-sig")
auth_cs = (ROOT / "Views/AuthWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["LocalMode_Click", "GmailSuffix_Click"]:
    if token not in auth_xaml or token not in auth_cs:
        fail(f"AuthWindow missing {token}")
local_mode = re.search(r"private\s+void\s+LocalMode_Click\s*\([^)]*\)\s*\{(.*?)(?=\n\s*private\s+|\Z)", auth_cs, re.S)
if not local_mode or "SaveProtectedSession(null)" in local_mode.group(1) or local_mode.group(1).find("PinLockWindow") < 0 or local_mode.group(1).find("new MainWindow") < local_mode.group(1).find("PinLockWindow"):
    fail("Local trial must keep cloud credentials, initialize local data, and pass the PIN gate before opening the local window")
main_xaml = (ROOT / "Views/MainWindow.xaml").read_text(encoding="utf-8-sig")
main_cs = (ROOT / "Views/MainWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ['WindowState="Maximized"', 'MinWidth="1024"', 'MinHeight="680"', 'x:Name="syncErrorBanner"', 'x:Name="txtSyncError"', 'x:Name="btnSyncNow"']:
    if token not in main_xaml:
        fail(f"MainWindow layout/error banner missing {token}")
if "ShowSyncError" not in main_cs or "PageHost" not in main_xaml or "IWorkspaceRecordsPage" not in main_cs:
    fail("MainWindow must expose synchronization errors and host independent section views")
if re.search(r'<DataGrid\b[^>]*x:Name="dataGrid"', main_xaml):
    fail("MainWindow must not contain the former shared generic DataGrid")
if "_syncHadWarning" not in main_cs or "syncErrorBanner.Visibility = Visibility.Visible" not in main_cs or "Sync_SyncWarning" not in main_cs:
    fail("Optional sync failures must remain visible in the top error banner while other collections sync")
# Regression checks for the newly requested crash protection, local defaults, and desktop shell.
for token in ["DispatcherUnhandledException", "AppDomain.CurrentDomain.UnhandledException", "TaskScheduler.UnobservedTaskException"]:
    if token not in app_cs:
        fail(f"global exception protection missing {token}")
invoice_editor = (ROOT / "Views/InvoiceEditorWindow.xaml.cs").read_text(encoding="utf-8-sig")
if "!IsLoaded" not in invoice_editor or "_initializing" not in invoice_editor or "ACC-CASH-MAIN" not in invoice_editor or "ACC-CUST-CASH" not in invoice_editor or "WH-MAIN" not in invoice_editor:
    fail("Invoice editor must guard early SelectionChanged and provide safe picker defaults")
workspace = (ROOT / "Services/AccountingWorkspaceService.cs").read_text(encoding="utf-8-sig")
if "ReadWorkspaceSnapshot" not in workspace or 'ReadWorkspaceSnapshot("accounts", "products", "warehouses", "invoices", "stockMovements", "stockAdjustments", "transactions", "dailyClosings")' not in workspace or "workspaceSnapshot.Store" not in workspace:
    fail("Invoice posting must use one SQLite snapshot including store configuration")
for token in ["EnsureDefaultStructures", "ACC-CASH-MAIN", "ACC-CUST-CASH", "WH-MAIN"]:
    if token not in workspace:
        fail(f"new-room structural defaults missing {token}")
for token in ["btnTabDashboard", "btnTabAccounts", "btnTabInvoices", "btnTabStatistics", "btnTabOperations", "drawerLayer", "SyncRetry_Click", "invoiceSubTabs"]:
    if token not in main_xaml:
        fail(f"desktop navigation/sync shell missing {token}")
for token in ["notifications_outbox", "notificationsReadState", "auditLogs", "dailyRepaymentSchedules", "printingCopyRecordsV31", "serviceOrders"]:
    if token not in sync_cs:
        fail(f"optional sync collection must be best-effort: {token}")
for token in ["store", "accounts", "products", "warehouses", "invoices", "transactions", "stockMovements", "quotations", "dailyJournalEntries", "dailyClosings"]:
    if token not in sync_cs:
        fail(f"core sync collection missing: {token}")
if "isWholesaleSaleV31" not in invoice_editor or "isWholesaleSaleV31" not in main_cs:
    fail("wholesale invoices must be saved and filtered using the Android-compatible field")
if "_session.IsLocal || _sessions == null" not in main_cs:
    fail("Local trial must guard cloud device-management actions")

# Regression checks for the expanded desktop shell, eight-card operational dashboard and account opening journal.
for token in ["HomeNav_Click", "serviceOrders", "printingCopyRecordsV31", "stockAdjustment"]:
    if token not in main_cs:
        fail(f"desktop navigation action missing: {token}")
main_tree = ET.fromstring(main_xaml)
dashboard_node = next((node for node in main_tree.iter() if node.attrib.get("{" + XAML_NS + "}Name") == "DashboardPanel"), None)
if dashboard_node is None:
    fail("DashboardPanel is missing")
dashboard_names = [node.attrib.get("{" + XAML_NS + "}Name", "") for node in dashboard_node.iter()]
if "metricsList" in dashboard_names or "txtSmartRecap" in dashboard_names:
    fail("Dashboard must not display statistical KPIs or recap metrics")
if not any(node.attrib.get("{" + XAML_NS + "}Name") == "StatisticsPanel" for node in main_tree.iter()):
    fail("Daily statistics must have a separate panel from the Dashboard")
# حارس اللغة: لا يجوز عرض نص الاستثناء الخام (عادةً إنجليزي) للمستخدم مباشرة.
_raw_exposure = []
for _cs in sorted(ROOT.glob("Views/*.cs")) + sorted(ROOT.glob("Views/Pages/*.cs")):
    _text = _cs.read_text(encoding="utf-8-sig", errors="replace")
    _shown = ("MessageBox.Show(ex.Message" in _text
              or "MessageBox.Show(ex.GetBaseException().Message" in _text
              or 'txtError.Text = ex.Message' in _text
              or "MessageBox.Show(\"" in _text and "ex.Message" in _text and "ErrorReporter" not in _text)
    if _shown:
        _raw_exposure.append(str(_cs.relative_to(ROOT)))
if _raw_exposure:
    fail("Raw exception text is shown to the user (must use ErrorReporter): " + ", ".join(_raw_exposure))

# حارس بنّاء: خصائص التنسيق التي يرفضها WPF على عناصر لا تملكها (فشل بناء حقيقي سابق).
_UNSUPPORTED_XAML_PROPS = {
    "TextBlock": ("CornerRadius", "BorderBrush", "BorderThickness", "Background"),
    "Run": ("CornerRadius", "Background", "BorderThickness"),
    "Image": ("CornerRadius", "Text"),
    "DataGridTextColumn": ("Padding", "Background"),
}
_xaml_prop_failures = []
for _path in list(ROOT.glob("Views/*.xaml")) + list(ROOT.glob("Views/Pages/*.xaml")):
    try:
        _tree = ET.parse(_path)
    except Exception:
        continue
    for _node in _tree.iter():
        _local = _node.tag.split("}")[-1]
        for _bad in _UNSUPPORTED_XAML_PROPS.get(_local, ()):
            if _bad in _node.attrib:
                _xaml_prop_failures.append("%s: <%s %s=...>" % (_path.relative_to(ROOT), _local, _bad))
if _xaml_prop_failures:
    fail("XAML properties that do not exist on their element (build-breaking): " + "; ".join(_xaml_prop_failures[:6]))

for token in ["الرئيسية", "الحسابات", "الفواتير", "الإحصائيات", "اليومية"]:
    if token not in main_xaml:
        fail(f"Android five-tab top navigation item missing: {token}")
workspace_text = workspace
if "defaultWarehouse" not in workspace_text:
    fail("CS0136 regression: nested default warehouse variable must be named defaultWarehouse")
if "SaveAccountWithOpeningTransaction" not in workspace_text:
    fail("atomic balanced opening transaction persistence missing")
account_editor_xaml = (ROOT / "Views/AccountEditorWindow.xaml").read_text(encoding="utf-8-sig")
account_editor_cs = (ROOT / "Views/AccountEditorWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["txtCode", "txtCreditLimit", "txtDueDays", "txtExpenseType", "ACC-CAP-RETAINED"]:
    if token not in account_editor_xaml + account_editor_cs:
        fail(f"account editor field/opening transaction missing: {token}")
account_detail = (ROOT / "Views/AccountDetailWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["ComputeSignedLineDelta", "PartyVoucherWindow", "ShowLedgerDocumentPreview", "wa.me"]:
    if token not in account_detail:
        fail(f"account statement capability missing: {token}")
preview_source = (ROOT / "Views/PdfDocumentPreviewWindow.cs").read_text(encoding="utf-8-sig")
if "PrintDocument" not in preview_source or "ShowPreview" not in account_detail:
    fail("account statement must route printing through the shared preview-before-print window")

# Additional checks for the current account workflow and Android-aligned dashboard task cards plus optional profit KPI.
namespace = "{" + XAML_NS + "}Name"
main_tree = ET.fromstring(main_xaml)
dashboard = next((n for n in main_tree.iter() if n.attrib.get(namespace) == "DashboardPanel"), None)
if dashboard is None:
    fail("DashboardPanel missing")
dashboard_view_path = ROOT / "Views/Pages/DashboardView.xaml"
if not dashboard_view_path.exists():
    fail("Active DashboardView is missing")
dashboard_view_xaml = dashboard_view_path.read_text(encoding="utf-8-sig")
try:
    dashboard_view = ET.parse(dashboard_view_path).getroot()
except Exception as exc:
    fail(f"invalid active DashboardView XAML: {exc}")
uniform = next((n for n in dashboard_view.iter() if n.tag.endswith("UniformGrid")), None)
card_count = 0 if uniform is None else sum(1 for n in list(uniform) if n.tag.endswith("Border"))
if card_count != 9:
    fail(f"Active dashboard must contain eight operational navigation cards plus the optional daily-net-profit KPI; found {card_count}")
if 'x:Name="cardTodayProfit"' not in dashboard_view_xaml or 'SetTodayProfit(' not in (ROOT / "Views/Pages/DashboardView.xaml.cs").read_text(encoding="utf-8-sig"):
    fail("Optional today net-profit KPI must be controlled by the Android showTodayProfitOnDashboard setting")
for forbidden in ["الجملة", "عروض الأسعار", "العروض الترويجية", "الحملات", "المرتجعات"]:
    if forbidden in dashboard_view_xaml:
        fail(f"Wholesale/offers/promotions/returns must not appear on the home dashboard: {forbidden}")
for required_tag in ['Tag="dailyJournalEntries"', 'Tag="dailyTransactions"', 'Tag="dailyClosings"']:
    if required_tag not in dashboard_view_xaml:
        fail(f"Home dashboard is missing required daily operations action: {required_tag}")
accounts_page_xaml = (ROOT / "Views/Pages/AccountsView.xaml").read_text(encoding="utf-8-sig")
accounts_page_cs = (ROOT / "Views/Pages/AccountsView.xaml.cs").read_text(encoding="utf-8-sig")
if "capital_drawings" not in accounts_page_xaml + accounts_page_cs or "رأس المال والسحوبات" not in accounts_page_cs or "capital_drawings" not in main_cs:
    fail("Capital and drawings must be presented as one of the nine account category groups in AccountsView")
manual_xaml = (ROOT / "Views/ManualJournalWindow.xaml").read_text(encoding="utf-8-sig")
manual_cs = (ROOT / "Views/ManualJournalWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["ValidateJournalLinesBalanced", "SaveTransaction", "manual_journal"]:
    if token not in manual_cs:
        fail(f"Manual double-entry workflow missing {token}")
if "ManualJournal_Click" not in (ROOT / "Views/AccountDetailWindow.xaml").read_text(encoding="utf-8-sig") or "ManualJournal_Click" not in account_detail:
    fail("Account detail must expose the validated manual journal action")
product_editor_xaml = (ROOT / "Views/ProductEditorWindow.xaml").read_text(encoding="utf-8-sig")
product_editor_cs = (ROOT / "Views/ProductEditorWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["txtQuantity", "cmbWarehouse", "RequestedQuantity", "SelectedWarehouseId"]:
    if token not in product_editor_xaml + product_editor_cs:
        fail(f"Product editor quantity/warehouse support missing: {token}")
workspace_cs = (ROOT / "Services/AccountingWorkspaceService.cs").read_text(encoding="utf-8-sig")
if "StockAdjustmentEngine.Build" not in workspace_cs or "opening_stock" in main_cs + workspace_cs or '"type"] = "opening"' not in workspace_cs:
    fail("Product quantity edits/opening stock must use the stock engine and Android opening transaction type")
if "السيولة:" in (ROOT / "Views/Pages/DashboardView.xaml").read_text(encoding="utf-8-sig"):
    fail("Dashboard must not display liquidity or financial KPI")
if 'Columns="4"' not in (ROOT / "Views/Pages/DashboardView.xaml").read_text(encoding="utf-8-sig"):
    fail("Dashboard must use a four-card first row")
for token in ["LoadExisting", "_workspace.SaveAccountAsync(Account)", "SaveAccountWithOpeningTransactionAsync", "PartyTransactionEngine.Build"]:
    if token not in account_editor_cs:
        fail(f"Structured account create/edit workflow missing {token}")
workspace_text = workspace
if "existing == null" not in workspace_text or "openingBalance" not in workspace_text:
    fail("Account metadata updates must preserve historical opening balances")

invoice = (ROOT / "Domain/InvoicePostingEngine.cs").read_text(encoding="utf-8-sig")
for bad in ["double subtotal = MoneyMath.Round", "total = Math.Max(0, MoneyMath.Round", "paid = MoneyMath.Round"]:
    if bad in invoice:
        fail(f"Decimal/double conversion regression: {bad}")

# Independent WPF page architecture and real local PIN gate.
if 'x:Name="PageHost"' not in main_xaml or 'ContentControl' not in main_xaml:
    fail("MainWindow must host independently composed WPF pages through ContentControl")
interface_cs = (ROOT / "Views/Pages/IWorkspaceRecordsPage.cs").read_text(encoding="utf-8-sig")
if "RecordsGrid" not in interface_cs or "PageHost.Content" not in main_cs:
    fail("Each record workspace must supply its own DataGrid through the page host")
page_files = [
    "DashboardView.xaml", "AccountsView.xaml", "InvoicesView.xaml", "ProductsView.xaml",
    "StockAdjustmentView.xaml", "JournalView.xaml", "StatisticsView.xaml", "ReportsView.xaml",
    "SettingsView.xaml", "ServiceOrdersView.xaml", "PrintingCopyingView.xaml", "AIHubView.xaml", "StatusView.xaml",
]
for filename in page_files:
    if not (ROOT / "Views/Pages" / filename).exists():
        fail(f"independent page missing: {filename}")
reports = (ROOT / "Views/Pages/ReportsView.xaml").read_text(encoding="utf-8-sig")
settings = (ROOT / "Views/Pages/SettingsView.xaml").read_text(encoding="utf-8-sig")
if len(re.findall(r'Tag="(?:capital_net_rep|profit_loss|sales_rep|purchases_rep|customers|suppliers|warehouse_statement_rep|products_perf|sales_by_product_rep|purchases_by_product_rep|low_stock|cashboxes_banks_rep|expenses_rep|daily_journal_rep|cashflow_rep|debt_aging|daily_summary_rep|balance_sheet)"', reports)) != 18:
    fail("ReportsView must declare all 18 report categories")
setting_tags = re.findall(r'Tag="([a-z_]+)"\s+Click="Section_Click"', settings)
expected_setting_tags = [
    "account_profile", "personal", "language", "categories_and_services", "daily_closing_settings",
    "printing", "notifications", "whatsapp", "ai_assistant", "security", "users", "devices", "archive",
    "system", "smart_recap", "developer"
]
if setting_tags != expected_setting_tags:
    fail("SettingsView must preserve the exact 16 Android V1.3.77 settings categories and order")
pin_xaml = (ROOT / "Views/PinLockWindow.xaml").read_text(encoding="utf-8-sig")
pin_cs = (ROOT / "Views/PinLockWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["SHA256.Create()", "security.pin.failed", "security.pin.locked_until", "failed >= 5", "TimeSpan.FromSeconds(1)", "changePin"]:
    if token not in pin_cs:
        fail(f"PIN lock/change/lockout implementation missing {token}")
for token in ["txtCurrentPin", "txtConfirmPin", "PreviewKeyDown=\"Window_PreviewKeyDown\""]:
    if token not in pin_xaml:
        fail(f"PIN window control/event missing {token}")
if "PinLockWindow.IsPinEnabled" not in auth_cs or "new PinLockWindow(roomLocal" not in auth_cs or "new PinLockWindow(localStore" not in auth_cs:
    fail("AuthWindow must enforce configured PIN before opening both local and cloud workspaces")
if "SetMeta(\"ui.darkTheme\"" not in main_cs or "GetMeta(\"ui.darkTheme\"" not in main_cs:
    fail("Theme preference must persist locally and restore on startup")
if "ChangePin_Click" not in main_cs or "LockRequested" not in (ROOT / "Views/Pages/SettingsView.xaml.cs").read_text(encoding="utf-8-sig"):
    fail("Settings must separate PIN setup/change from immediate app lock")

# Accounts stage: the core account directory, editors, ledger, permissions and safe lifecycle must be wired.
for token in ["BuildCoreCategoryCards", "SetCategorySummaries", "SetCustomCategories", "SetTableSummary", "GridRecords_PreviewMouseRightButtonDown", "SortAccounts_SelectionChanged"]:
    if token not in accounts_page_cs:
        fail(f"Accounts page workflow missing: {token}")
for token in ["customer", "supplier", "cashbox", "bank", "wallet", "capital_drawings", "expense", "daily_expense", "revenue"]:
    if token not in accounts_page_cs:
        fail(f"Accounts page is missing core category: {token}")
for token in ["dpFromDate", "dpToDate", "cmbLedgerType", "txtLedgerSearch", "txtPreviousBalance", "txtPeriodSummary", "Counterpart", "UserName", "btnAccountInvoice", "btnArchiveAccount", "btnRestoreAccount", "btnDeleteAccount", "CopyPhone_Click", "txtCreditWarning", "txtPeriodDebit", "txtPeriodCredit", "txtPeriodNet", "txtNetStatus", "txtCurrentBalance"]:
    detail_xaml = (ROOT / "Views/AccountDetailWindow.xaml").read_text(encoding="utf-8-sig")
    detail_cs = (ROOT / "Views/AccountDetailWindow.xaml.cs").read_text(encoding="utf-8-sig")
    if token not in detail_xaml + detail_cs:
        fail(f"Account ledger feature missing: {token}")
for token in ["IsInvertedDebitPartyTransaction", "ComputeSignedLineDelta", "ComputeAccountBalances", "explicitOpeningTargets"]:
    if token not in (ROOT / "Domain/AccountingEngines.cs").read_text(encoding="utf-8-sig"):
        fail(f"Account balance engine invariant missing: {token}")
for token in ["ArchiveAccount", "RestoreAccount", "DeleteUnusedAccount", "CoreProtectedAccountIds", "SaveAccountWithOpeningTransaction"]:
    if token not in workspace_text:
        fail(f"Safe account lifecycle/opening balance missing: {token}")
for token in ["SortAccountRows", "CanViewAccountCategory", "OpenInvoiceForAccount", "AccountMatchesBalanceFilter"]:
    if token not in main_cs:
        fail(f"Accounts workflow/permission feature missing: {token}")
if "page.RecordsGrid.IsReadOnly = true" not in main_cs:
    fail("Accounts list must not expose unsaved inline edits")


# Stage 6 regressions: account-ledger navigation, product lifecycle and exact x86 build paths.
accounts_xaml = (ROOT / "Views/Pages/AccountsView.xaml").read_text(encoding="utf-8-sig")
accounts_cs = (ROOT / "Views/Pages/AccountsView.xaml.cs").read_text(encoding="utf-8-sig")
if "capital_drawings" not in accounts_xaml + accounts_cs or "رأس المال والسحوبات" not in accounts_xaml + accounts_cs:
    fail("Accounts verifier must inspect both AccountsView.xaml and AccountsView.xaml.cs for capital_drawings")
main_cs = (ROOT / "Views/MainWindow.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["Click=\"OpenRow_Click\"", "PreviewKeyDown=\"GridRecords_PreviewKeyDown\""]:
    if token not in accounts_xaml:
        fail(f"Account rows must expose direct ledger opening through {token}")
for token in ["AccountOpenRequested", "OpenRow_Click", "GridRecords_PreviewKeyDown"]:
    if token not in accounts_cs:
        fail(f"Account view is missing ledger-open handler {token}")
for token in ["accounts.AccountOpenRequested", "OpenAccountRow", "_section == \"accounts\"", "DataGrid_DoubleClick"]:
    if token not in main_cs:
        fail(f"MainWindow account ledger navigation is missing {token}")
workspace = (ROOT / "Services/AccountingWorkspaceService.cs").read_text(encoding="utf-8-sig")
if "StockAdjustmentEngine.Build" not in workspace:
    fail("StockAdjustmentEngine.Build must be verified in AccountingWorkspaceService.cs, its actual implementation file")
if "Formatting.None" in workspace and "Newtonsoft.Json.Formatting.None" not in workspace and "using Newtonsoft.Json;" not in workspace:
    fail("AccountingWorkspaceService must qualify Newtonsoft.Json.Formatting.None or import Newtonsoft.Json")
products_xaml = (ROOT / "Views/Pages/ProductsView.xaml").read_text(encoding="utf-8-sig")
products_cs = (ROOT / "Views/Pages/ProductsView.xaml.cs").read_text(encoding="utf-8-sig")
for token in ["btnArchiveSelected", "Click=\"Archive_Click\""]:
    if token not in products_xaml:
        fail(f"Product lifecycle UI control is missing {token}")
for token in ["ArchiveProductRequested", "RestoreProductRequested"]:
    if token not in products_cs:
        fail(f"Product lifecycle action is missing {token}")
for token in ["ArchiveSelectedProductAsync(", "_workspace.ArchiveProductAsync(row.Id)", "_workspace.RestoreProductAsync(row.Id)"]:
    if token not in main_cs:
        fail(f"Product delete/archive/restore route is missing {token}")
for token in ['product["isDeleted"] = true', 'product["isArchived"] = false', 'LocalMutation.Upsert("products"']:
    if token not in workspace:
        fail(f"Product tombstone must be explicit and synchronized: {token}")
if not ('product.Remove("deletedAt")' in workspace and 'product.Remove("archivedAt")' in workspace):
    fail("Product restore must clear stale deletion/archive timestamps")
workflow = (ROOT / ".github/workflows/build-windows.yml").read_text(encoding="utf-8-sig")
installer = (ROOT / "Installer/Rashidi-Accountant.iss").read_text(encoding="utf-8-sig")
for token in [r".\bin\Release\x86\Rashidi.Accountant.Windows.exe", r".\bin\Release\x86\*"]:
    if token not in workflow:
        fail(f"GitHub Actions must use the actual Release x86 output directory: {token}")
if r"..\bin\Release\x86\*" not in installer:
    fail("Inno Setup must package from ..\\bin\\Release\\x86\\*")
if r".\bin\Release\Rashidi.Accountant.Windows.exe" in workflow or r"..\bin\Release\*" in installer:
    fail("Legacy non-x86 output paths must not be used")

# ---------------------------------------------------------------------------
# حارس أسماء عناصر XAML: كل اسم عنصر (txt*, btn*, grid*, panel*, ...) يستخدمه
# الكود المصدري يجب أن يكون معرّفاً في ملف XAML المرافق. سبب هذا الفحص: حذف
# صندوق البحث txtSearch من الشريط العلوي أثناء إعادة التصميم أوقف بناء ويندوز
# بخطأ CS0103 ولم تكتشفه أي أداة تحقق سابقة.
# ---------------------------------------------------------------------------
import re as _re

_PREFIX = _re.compile(r"^(txt|btn|lbl|chk|cmb|lst|dataGrid|grid|panel|popup|menu|row|col|img|bar|tab|card|badge|drawer|sync|home|slider|radio)[A-Z_]")
_BINDABLE = ("Text|Visibility|IsOpen|Content|ItemsSource|SelectedItem|SelectedIndex|IsEnabled|"
             "IsChecked|Background|Foreground|FontSize|MinHeight|MinWidth|IsKeyboardFocusWithin|"
             "Focus|Items|Children|Tag|Parent|Width|Height|TextWrapping|PlacementTarget|BeginAnimation|"
             "UpdateLayout|SelectedValue")

for _cs in sorted((ROOT / "Views").rglob("*.xaml.cs")):
    _xaml = _cs.with_suffix("")
    if not _xaml.exists():
        continue
    _names = set(_re.findall(r'x:Name="([^"]+)"', _xaml.read_text(encoding="utf-8-sig", errors="replace")))
    _src = _re.sub(r"//[^\n]*", "", _cs.read_text(encoding="utf-8-sig", errors="replace"))
    _src = _re.sub(r"\"(?:[^\"\\]|\\.)*\"", '""', _src)
    _locals = set(_re.findall(r"\bvar\s+(\w+)\s*=", _src))
    _locals |= set(_re.findall(r"\bforeach\s*\(\s*var\s+(\w+)", _src))
    _locals |= set(_re.findall(r"\b[A-Z][\w\.<>\[\]]*\s+(\w+)\s*[=;)]", _src))
    _locals |= set(_re.findall(r"\(\s*(\w+)\s*[,)]", _src))
    _used = set(_re.findall(r"\b([a-z][A-Za-z0-9_]*)\b", _src))
    _missing = sorted(u for u in _used if _PREFIX.match(u) and u not in _names and u not in _locals)
    _real = [m for m in _missing if _re.search(r"\b" + _re.escape(m) + r"\s*\.\s*(?:" + _BINDABLE + r")\b", _src)]
    if _real:
        fail(str(_xaml.relative_to(ROOT)) + " references XAML elements that no longer exist: " + ", ".join(_real))

# ---------------------------------------------------------------------------
# حارس الحقول المحذوفة: أي حقل يبدأ بشرطة سفلية ويُستخدم في ملف يجب أن يكون
# معرَّفاً فيه. سبب الفحص: حذف الحقل _categoriesCollapsed مع بقاء استخدامه في
# معالج قديم أوقف بناء ويندوز بخطأ CS0103 بينما نجحت كل الفحوصات الأخرى.
# ---------------------------------------------------------------------------
for _relative in sorted(actual_cs):
    _source = ROOT / _relative
    _text = _source.read_text(encoding="utf-8-sig", errors="replace")
    _text = _re.sub(r"//[^\n]*", "", _text)
    _text = _re.sub(r"/\*.*?\*/", "", _text, flags=_re.S)
    # Strip C# verbatim/interpolated strings before ordinary strings; verbatim
    # regex literals may contain doubled quotes and otherwise leak fake fields.
    _text = _re.sub(r'(?:(?:@\$|\$@|@)"(?:""|[^"])*")', '""', _text)
    _text = _re.sub(r'\$?"(?:\\.|[^"\\])*"', '""', _text)
    _text = _re.sub(r"'(?:[^'\\]|\\.)*'", "''", _text)
    _declared = set(_re.findall(r"(?:private|public|internal|protected|readonly|static|const)[\w\s<>,.\[\]?]*?\s(_[a-z]\w*)\s*(?:[=;{])", _text))
    # الحقول المتعددة في تعريف واحد: private readonly TextBox _a, _b, _c;
    for _block in _re.findall(r"^\s*(?:private|public|internal|protected|readonly)[^;=]*;", _text, _re.M):
        _declared |= set(_re.findall(r"\b(_[a-z]\w*)\b", _block))
    _declared |= set(_re.findall(r"\b(?:var|foreach)\s*\(?\s*\w[\w.<>\[\]]*\s+(_[a-z]\w*)", _text))
    _declared |= set(_re.findall(r"\b(?:var|foreach)\s*\(?\s*(_[a-z]\w*)", _text))
    _declared |= set(_re.findall(r"\(\s*(_[a-z]\w*)\s*[,)]", _text))
    _declared |= set(_re.findall(r"\b(?:out|ref)\s+(_[a-z]\w*)", _text))
    _declared |= set(_re.findall(r"\b(?:private|public|internal|protected|static)[\w\s<>,.\[\]?]*?\s(_[a-z]\w*)\s*\(", _text))
    _used = set(_re.findall(r"\b(_[a-z]\w*)\b", _text))
    _unresolved = sorted(_u for _u in _used if _u not in _declared)
    if _unresolved:
        fail(str(_relative) + " uses undeclared fields: " + ", ".join(_unresolved))

print(f"PASS: {len(actual_cs)} C# files, {xaml_count} XAML files, explicit csproj coverage, event handlers, C# delimiter sanity, Firebase config/paths and workflow structure.")
print("NOTE: structural verification only; not a C# compiler, MSBuild, Inno Setup, Firebase Rules, UI, accounting-equivalence or device-memory test.")
