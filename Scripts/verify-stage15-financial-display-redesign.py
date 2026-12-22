from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
errors = []
passed = 0

def check(condition, message):
    global passed
    if condition:
        passed += 1
        print('PASS:', message)
    else:
        errors.append(message)
        print('FAIL:', message)

def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig')

xaml_files = sorted((ROOT / 'Views').rglob('*.xaml')) + [ROOT / 'App.xaml']
parse_errors = []
for path in xaml_files:
    try:
        ET.parse(str(path))
    except Exception as exc:
        parse_errors.append((str(path.relative_to(ROOT)), str(exc)))
check(not parse_errors, 'All %d WPF XAML files parse as XML' % len(xaml_files))
for path, error in parse_errors:
    print('  XAML ERROR:', path, error)

csproj = read('Rashidi.Accountant.Windows.csproj')
check('<TargetFrameworkVersion>v4.8</TargetFrameworkVersion>' in csproj and '<PlatformTarget>x86</PlatformTarget>' in csproj,
      'Project remains .NET Framework 4.8 x86')

verify_ps = read('Scripts/verify-source.ps1')
invoices_cs = read('Views/Pages/InvoicesView.xaml.cs')
pdf_preview_cs = read('Views/PdfDocumentPreviewWindow.cs')
check("$mainXamlText.IndexOf('<Grid x:Name=\"DashboardPanel\"')" in verify_ps,
      'PowerShell source verifier locates the self-closing DashboardPanel start tag')
check('using Rashidi.Accountant.Windows.Models;' in invoices_cs,
      'Invoice view imports Models so CloudRow resolves')
check('var headerGroup = new TableRowGroup();' in pdf_preview_cs and 'IsHeader = true' not in pdf_preview_cs,
      'WPF TableRowGroup uses its supported API without IsHeader')

settings_xaml = read('Views/Pages/SettingsView.xaml')
main_xaml = read('Views/MainWindow.xaml')
main_cs = read('Views/MainWindow.xaml.cs')
settings_test = read('Scripts/verify-stage14-settings-sidebar-latest-invoices.py')
check('x:Name="settingsNavigation"' in settings_xaml and 'ScrollViewer' in settings_xaml and 'x:Name="sectionFieldsHost"' in settings_xaml,
      'Settings keeps independent navigation and content scrolling')
check('x:Name="drawerNavigation"' in main_xaml and 'x:Name="txtDrawerSearch"' in main_xaml and 'ScrollViewer' in main_xaml,
      'Sidebar navigation keeps search and scrollable grouped destinations')
check('OrderByDescending' in main_cs and ('Invoice' in main_cs or 'invoice' in main_cs),
      'Invoice list retains latest-first recency ordering')
check('latest' in settings_test.lower(), 'Stage 14 regression verifier remains in the project')

ledger_cs = read('Views/AccountDetailWindow.xaml.cs')
ledger_xaml = read('Views/AccountDetailWindow.xaml')
pdf_service = read('Services/PdfExportService.cs')
for token in ['var lahuVal = invertColumns ? Math.Max(0d, -delta) : Math.Max(0d, delta);', 'var alayhVal = invertColumns ? Math.Max(0d, delta) : Math.Max(0d, -delta);', 'signedMovement < -0.005d', 'signedMovement > 0.005d']:
    check(token in ledger_cs, 'Account statement signed-balance behavior: ' + token)
check('AccountBalanceStatus(accountSnapshot, fullBalance)' in ledger_cs or 'AccountBalanceStatus(_account, fullBalance)' in ledger_cs,
      'Account statement balance status uses the immutable account snapshot in the worker')
check('Lahu = "—", Alayh = "—"' in ledger_cs,
      'Opening and previous-balance rows have the new Lahu/Alayh bindings')
check('Header="له"' in ledger_xaml and 'Header="عليه"' in ledger_xaml and '{Binding Lahu}' in ledger_xaml and '{Binding Alayh}' in ledger_xaml,
      'Account statement grid labels only له / عليه')
check('"م", "التاريخ", "البيان / التفاصيل"' in pdf_service and 'isBankWalletStatement ? "لـه (-)" : "لـه (+)"' in pdf_service and 'isBankWalletStatement ? "عليـه (+)" : "عليـه (-)"' in pdf_service and 'row.Lahu' in pdf_service and 'row.Alayh' in pdf_service,
      'Statement PDF follows Android six-column له / عليه layout for bank, wallet and other accounts')
check('• له: ' in ledger_cs and '• عليه: ' in ledger_cs and 'إجمالي له:' in ledger_cs and 'إجمالي عليه:' in ledger_cs,
      'Statement summaries and WhatsApp message use له / عليه')

reports_engine = read('Domain/ReportsEngine.cs')
reports_xaml = read('Views/Pages/ReportsView.xaml')
reports_cs = read('Views/Pages/ReportsView.xaml.cs')
accounts_xaml = read('Views/Pages/AccountsView.xaml')
financial_ui = '\n'.join([reports_engine, reports_xaml, reports_cs, accounts_xaml, ledger_xaml, ledger_cs, pdf_service])
legacy_terms = ['مدين', 'دائن', 'المدين', 'الدائن', 'ذمم المدينة', 'ذمم الدائنة']
found_terms = [term for term in legacy_terms if term in financial_ui]
check(not found_terms, 'Reports and account-balance surfaces avoid the requested legacy terminology')
for term in found_terms:
    print('  LEGACY TERM:', term)
all_ui_source = '\n'.join(path.read_text(encoding='utf-8-sig') for path in list((ROOT / 'Views').rglob('*.xaml')) + list((ROOT / 'Views').rglob('*.cs')))
all_legacy_terms = [term for term in legacy_terms if term in all_ui_source]
check(not all_legacy_terms, 'All user-interface XAML and code-behind avoid the disallowed displayed labels')
manual_journal_xaml = read('Views/ManualJournalWindow.xaml')
manual_journal_cs = read('Views/ManualJournalWindow.xaml.cs')
check('الحساب الأول' in manual_journal_xaml and 'الحساب المقابل' in manual_journal_xaml and 'الطرف الأول' in manual_journal_xaml and 'الطرف المقابل' in manual_journal_xaml,
      'Double-entry editor uses neutral first/counterpart wording')
check('اختر الحساب الأول والحساب المقابل.' in manual_journal_cs and 'يجب أن يكون الحساب الأول مختلفاً عن الحساب المقابل.' in manual_journal_cs,
      'Journal validations use the same neutral user-facing wording')
check('مبالغ مستحقة لنا لدى العملاء' in reports_engine and 'مبالغ مستحقة علينا للموردين' in reports_engine,
      'Capital-position report uses plain amounts owed to us / owed by us wording')
check('مبالغ لنا لدى العميل' in reports_engine and 'مبالغ علينا للمورد' in reports_engine,
      'Aging report rows use party-facing amount wording')
check('Tag="alayh"' in accounts_xaml and 'Tag="lahu"' in accounts_xaml,
      'Account directory balance filters use عليه / له tags')

account_refresh = main_cs[main_cs.find('private AccountsOverviewResult BuildAccountsOverviewSnapshot'):main_cs.find('private void ApplyAccountsOverview')]
check('trialDebit - trialCredit' in account_refresh and 'lahuTotal' in account_refresh and 'alayhTotal' in account_refresh,
      'Background account overview separates له / عليه balances from the trial-balance difference')
check('SummarizeAccountBalances(categoryId, subset, activeBalances, result.TrialDifference)' in account_refresh,
      'Background category overview uses the preserved trial-balance difference variable')

check('MinWidth="900"' in ledger_xaml and 'ResizeMode="CanResize"' in ledger_xaml and 'Grid.Row="3"' in ledger_xaml,
      'Account statement window is resizable and gives the ledger the remaining screen area')
check('ScrollViewer.HorizontalScrollBarVisibility="Auto"' in ledger_xaml and 'ScrollViewer.VerticalScrollBarVisibility="Auto"' in ledger_xaml,
      'Account statement grid supports horizontal and vertical scrolling')
check('BasedOn="{StaticResource AppTextBoxStyle}"' in ledger_xaml and 'BasedOn="{StaticResource AppComboBoxStyle}"' in ledger_xaml,
      'Account statement inputs inherit application-wide control styles')
check('ReportButtonsPanel' in reports_xaml and 'ScrollViewer' in reports_xaml and 'Grid.Row="3"' in reports_xaml,
      'Reports catalogue scrolls independently while the result grid fills the workspace')
check('BasedOn="{StaticResource AppTextBoxStyle}"' in reports_xaml,
      'Reports search box inherits the shared application input style')
required_report_keys = ['capital_net_rep','profit_loss','sales_rep','purchases_rep','customers','suppliers','warehouse_statement_rep','products_perf','sales_by_product_rep','purchases_by_product_rep','low_stock','cashboxes_banks_rep','expenses_rep','daily_journal_rep','cashflow_rep','debt_aging','daily_summary_rep','balance_sheet']
check(all('Tag="%s"' % key in reports_xaml for key in required_report_keys),
      'All 18 report keys and navigation entries remain intact')

daily_xaml = read('Views/Pages/DailyTransactionsView.xaml')
daily_summary = 'إجمالي الجانب الأول' in main_cs and 'إجمالي الجانب المقابل' in main_cs
check('الحساب الأول' in daily_xaml and 'الحساب المقابل' in daily_xaml and 'قيمة الجانب الأول' in daily_xaml and 'قيمة الجانب المقابل' in daily_xaml,
      'Daily journal listing uses neutral side labels without changing its source fields')
check(daily_summary, 'Daily journal summary uses neutral side totals and preserves the balancing check')

workflow = read('.github/workflows/build-windows.yml')
check('verify-stage15-financial-display-redesign.py' in workflow and workflow.index('verify-stage15-financial-display-redesign.py') < workflow.index('Restore NuGet packages'),
      'Windows CI runs the Stage 15 verifier before NuGet restore')
check('msbuild .\\Rashidi.Accountant.Windows.sln /m /t:Rebuild /p:Configuration=Release /p:Platform=x86' in workflow,
      'Windows CI retains the required full Release x86 Rebuild command')

if errors:
    print('RESULT: %d passed, %d failed' % (passed, len(errors)))
    for item in errors:
        print('FAILED:', item)
    raise SystemExit(1)
print('RESULT: %d passed, 0 failed' % passed)
print('LIMITATION: static source/XML checks only. Run the Windows PowerShell source verifier and MSBuild Release x86 rebuild in Windows CI to confirm BAML compilation and runtime behavior.')
