#!/usr/bin/env python3
"""Static regression checks for Android-aligned daily and annual closing workflows."""
from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
def read(path):
    return (ROOT / path).read_text(encoding='utf-8-sig', errors='replace')
checks = []
def check(label, condition):
    checks.append((bool(condition), label))

main = read('Views/MainWindow.xaml.cs')
daily = read('Views/DailyCashClosingWindow.cs')
annual = read('Views/AnnualClosingCenterView.cs')
confirm = read('Views/AnnualClosingConfirmWindow.cs')
engine = read('Domain/AnnualClosingEngine.cs')
workspace = read('Services/AccountingWorkspaceService.cs')
proj = read('Rashidi.Accountant.Windows.csproj')

# Daily close: compact by default, expanded only when the user asks for details.
check('Daily close dialog is compact and resizable with a scrollable body',
      'Width = 760; Height = 600; MinWidth = 640; MinHeight = 500' in daily and
      'new ScrollViewer { Content = body' in daily)
check('Automatic ledger detail starts collapsed',
      'CreateExpander("تفاصيل تلقائية من دفتر الأستاذ • اضغط للعرض", autoPanel, false)' in daily)
check('Advanced balance and custom fields start collapsed',
      'CreateExpander("الرصيد الإضافي والحقول المخصصة • خيارات متقدمة", additionalPanel, false)' in daily)
check('Transfer and physical-count/audit details start collapsed',
      'CreateExpander("تحويل صافي الإغلاق إلى حساب آخر • اختياري", transferPanel, false)' in daily and
      'CreateExpander("الجرد الفعلي والملاحظات • تفاصيل المحضر", auditPanel, false)' in daily)
check('Daily close keeps the same V28 net formula, sign handling and settlement calculation',
      'var additions = sales + extra + customPositive + Math.Max(0d, customers) + _transfersIn' in daily and
      'var deductions = general + daily + purchases + debts + customNegative + Math.Max(0d, returns) + Math.Max(0d, suppliers) + _transfersOut' in daily and
      'net - _alreadyInCashbox' in daily)
check('Physical cash count remains audit-only and no duplicate settlement is posted',
      'الجرد الفعلي يُحفظ في المحضر ولا يُرحّل مرة ثانية' in daily and
      'settlementDelta' in main and 'CloseDailyCashboxAsync' in main)
check('Bank and wallet movement rows are explicitly marked as display-only',
      'حركات البنوك والمحافظ المسجلة على الحساب المحدد (للعرض فقط)' in daily and
      'BuildDailyClosingCashMovementRows(preview' in main)
check('Daily close still asks for final confirmation before committing',
      'هل تعتمد الإغلاق؟' in main and 'CloseDailyCashboxAsync(date' in main)

# Annual close landing page, explicit review wizard and isolated archive route.
check('Annual close and annual archive are separate workspace tabs/routes',
      'Header = "الإغلاق السنوي"' in annual and 'Header = "الأرشيف السنوي"' in annual and
      'new AnnualClosingCenterView(false)' in main and 'new AnnualClosingCenterView(true)' in main)
check('Annual close landing page shows next eligible year, readiness and prior close records',
      'NextEligibleYear' in annual and '_readinessText.Text' in annual and
      '_annualGrid.ItemsSource = rows' in annual and 'OpenSelectedAnnualRecord' in annual)
check('Annual close is not executed by one tap; a three-stage typed-year wizard is used',
      'المرحلة " + _step.ToString' in confirm and
      '3/3 — التأكيد النهائي القاطع' in confirm and
      'String.Equals(_typedYear.Text.Trim(), _estimate.Year.ToString' in confirm and
      'DialogResult = true' in confirm)
check('Annual readiness includes earlier unclosed years, missing daily closes and negative stock',
      'priorUnclosedYears' in engine and 'missingDays' in engine and 'negativeProducts' in engine)
check('Annual archive has eight distinct sections matching Android categories',
      all(name in annual for name in ['فواتير المبيعات','فواتير المشتريات','الفواتير الآجلة','المصروفات','الموردون','العملاء','البنوك','المحافظ']) and
      'ArchiveTabNames.Length' in annual)
check('Annual archive includes year/date/search filters and expense type filters',
      'ApplyYearDateRange(state)' in annual and 'state.From.SelectedDate' in annual and
      'state.To.SelectedDate' in annual and 'state.Search.Text' in annual and
      'المصروفات التشغيلية' in annual and 'المصروفات اليومية' in annual)
check('Annual archive keeps a separate archive-operation log and PDF export',
      'سجل عمليات الأرشفة السنوية' in annual and 'RefreshArchiveLog' in annual and
      'ExportArchiveTab(state)' in annual and 'ExportArchivedInvoice' in annual)
check('Archived invoice details include item lines, payment totals and linked PDF output',
      'تفاصيل الأصناف' in annual and 'remainingAmount' in annual and 'ExportArchivedInvoice(record' in annual)
check('Archived customer/supplier/bank/wallet accounts expose all/invoices/transactions tabs',
      'Header = "الكل"' in annual and 'Header = "الفواتير"' in annual and
      'Header = "المعاملات"' in annual)
check('Archived account ledger includes opening/previous balance, lahu/alayh, running balance and status',
      'BuildAnnualArchivedLedger' in annual and 'ComputeSignedLineDelta' in annual and
      'رصيد بداية الفترة' in annual and 'الرصيد الجاري' in annual and 'ArchiveAccountBalanceStatus' in annual)
check('Archived account statement supports date filters and PDF export',
      'DatePicker' in annual and 'InDateRange' in annual and
      'ExportArchivedAccountStatement' in annual and 'PdfDocumentPreviewWindow.ShowPreview' in annual)
check('Annual archive route remains distinct from general trash/archive manager',
      'case "annualArchive": return HasPermission("view_annual_archive")' in main and
      'case "archiveManager": return new ArchiveManagerView()' in main)
check('Annual close and archive view are compiled into the WPF project',
      'Views\\AnnualClosingCenterView.cs' in proj and 'Views\\AnnualClosingConfirmWindow.cs' in proj)

try:
    ET.parse(ROOT / 'Rashidi.Accountant.Windows.csproj')
    ET.parse(ROOT / 'Views/MainWindow.xaml')
    check('Project and main XAML parse as valid XML', True)
except Exception:
    check('Project and main XAML parse as valid XML', False)

for ok, label in checks:
    print(('PASS: ' if ok else 'FAIL: ') + label)
failed = sum(not ok for ok, _ in checks)
print('RESULT: {}/{} passed, {} failed'.format(len(checks)-failed, len(checks), failed))
print('LIMITATION: Static source checks only; a Windows x86 build and live accounting scenarios are still required.')
raise SystemExit(1 if failed else 0)
