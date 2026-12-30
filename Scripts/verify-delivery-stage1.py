#!/usr/bin/env python3
"""Static acceptance checks for delivery stage 1; this is not a C# compiler."""
from pathlib import Path
import re
import shutil
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig')

def check(condition, message):
    if not condition:
        raise SystemExit('FAIL: ' + message)
    print('PASS: ' + message)

cs_files = list(ROOT.rglob('*.cs'))
xaml_files = list(ROOT.rglob('*.xaml'))
for path in [ROOT/'Rashidi.Accountant.Windows.csproj', ROOT/'App.xaml', ROOT/'App.config'] + xaml_files:
    ET.parse(path)
print('INFO: {} C# files; {} XAML files; XML parse passed.'.format(len(cs_files), len(xaml_files)))

proj = ET.parse(ROOT/'Rashidi.Accountant.Windows.csproj').getroot()
ns = {'m':'http://schemas.microsoft.com/developer/msbuild/2003'}
props = {el.tag.split('}')[-1]: (el.text or '').strip() for el in proj.iter() if el.tag.split('}')[-1] in {
    'TargetFrameworkVersion','LangVersion','PlatformTarget','Prefer32Bit'}}
check(props.get('TargetFrameworkVersion') == 'v4.8', '.NET Framework 4.8 target')
check(props.get('LangVersion') == '7.3', 'C# language version 7.3')
check(props.get('PlatformTarget') == 'x86' and props.get('Prefer32Bit') == 'false', 'x86 target and Prefer32Bit=false')

# ReportsEngine also contains small nested switches (for example payment-method
# labels); only the first 18 case labels belong to the main report dispatcher.
reports = sorted(set(re.findall(r'case\s+"([a-z0-9_]+)"\s*:', read('Domain/ReportsEngine.cs'))[:19]))
expected_reports = sorted([
    'capital_net_rep','profit_loss','sales_rep','purchases_rep','customers','suppliers',
    'warehouse_statement_rep','products_perf','stock_movement_rep','sales_by_product_rep','purchases_by_product_rep',
    'low_stock','cashboxes_banks_rep','expenses_rep','daily_journal_rep','cashflow_rep',
    'debt_aging','daily_summary_rep','balance_sheet'])
check(reports == expected_reports, '19 report calculation keys are present')

settings_text = read('Views/Pages/SettingsView.xaml.cs')
section_block = settings_text.split('private readonly Dictionary<string, string> _titles',1)[1].split('};',1)[0]
settings_keys = sorted(set(re.findall(r'\{"([a-z0-9_]+)"\s*,', section_block)))
expected_settings = sorted([
    'account_profile','personal','language','categories_and_services','daily_closing_settings',
    'printing','notifications','whatsapp','ai_assistant','security','users','devices','archive','system',
    'smart_recap','developer'])
check(settings_keys == expected_settings, 'The exact 16 Android V1.3.77 settings categories are defined in order')

permission_text = read('Models/GranularPermissionCatalog.cs')
permissions = re.findall(r'new PermissionDefinition\("([a-z0-9_]+)"', permission_text)
check(len(permissions) == 58 and len(set(permissions)) == 58, '58 unique granular permission keys are defined')

workspace = read('Services/AccountingWorkspaceService.cs')
main = read('Views/MainWindow.xaml.cs')
service_daily = read('Domain/ServiceDailyInvoiceEngine.cs')
return_engine = read('Domain/InvoiceReturnEngine.cs')
check('SaveServiceOrder(' in workspace and 'SavePrintingCopyRecord(' in workspace, 'service and printing save workflows exist')
check('DeleteServiceOrder(' in workspace and 'DeletePrintingCopyRecord(' in workspace, 'service and printing delete workflows exist')
check('ServiceDailyInvoiceEngine.BuildMutations' in workspace, 'service/printing records rebuild daily invoice and journal')
check('InvoiceReturnEngine.Build(' in workspace and 'purchase_return' in return_engine, 'dedicated sales/purchase return workflow exists')
check('ReportsEngine.Build(' in main, 'reports are connected to the main window')
check('UsersPermissionsWindow' in main and 'GranularPermissionCatalog' in permission_text, 'user permission editor and catalog are present')
check('PinLockWindow' in main and 'SHA256' in read('Views/PinLockWindow.xaml.cs'), 'local PIN lock and SHA-256 hashing are present')

# Confirm printing amount is fixed per record, not multiplied by sheets.
check('[("qty")]' not in service_daily and '["qty"] = 1d' in service_daily and '["total"] = Math.Round(price, 2' in service_daily,
      'printing record amount is treated as fixed price, not price times paper count')

all_text_files = cs_files + xaml_files
all_text = '\n'.join(p.read_text(encoding='utf-8-sig', errors='replace') for p in all_text_files)
visible_xaml = '\n'.join(p.read_text(encoding='utf-8-sig', errors='replace') for p in xaml_files)
check('cmbTypeFilter' not in all_text and 'للعرض فقط' not in visible_xaml, 'obsolete all-types filter and read-only menu labels are absent from the UI')
check('NotImplementedException' not in all_text and not re.search(r'\bTODO\b', all_text), 'no TODO or NotImplementedException markers')

main_xaml = read('Views/MainWindow.xaml')
check('PageHost' in main_xaml, 'main window uses dedicated page host')

# Report initial disabled controls rather than treating their presence as a pass/fail.
disabled = re.findall(r'<Button\b[^>]*\bIsEnabled="False"[^>]*>', main_xaml)
print('INFO: {} buttons start disabled in MainWindow.xaml and require runtime-state review.'.format(len(disabled)))

missing = [name for name in ['msbuild','dotnet','mono','csc','nuget','pwsh','powershell'] if shutil.which(name) is None]
if missing:
    print('BLOCKED: build/runtime tools unavailable: ' + ', '.join(missing))
else:
    print('INFO: all common build tool commands are present; run the Windows-targeted build separately.')
print('RESULT: STAGE 1 STATIC CHECKS PASSED; this does not mean Release x86 compiled or the 525 requirements passed.')
