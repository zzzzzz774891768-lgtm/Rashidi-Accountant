#!/usr/bin/env python3
"""Focused static regressions for the Accounts stage; not a compiler or runtime test."""
from pathlib import Path
import re
import os

ROOT = Path(__file__).resolve().parents[1]
ANDROID_ROOT = Path(os.environ.get('RASHIDI_ANDROID_SOURCE', '/mnt/data/stage4_work/android'))
ANDROID = Path(os.environ.get('RASHIDI_ANDROID_CATALOG', str(ANDROID_ROOT / 'app/src/main/java/com/rashidi/accountant/data/models/CatalogsAndDefaults.kt')))

def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig', errors='replace')

def check(condition, message):
    if not condition:
        raise SystemExit('FAIL: ' + message)
    print('PASS: ' + message)

workspace = read('Services/AccountingWorkspaceService.cs')
main = read('Views/MainWindow.xaml.cs')
editor = read('Views/AccountEditorWindow.xaml.cs')
engine = read('Domain/PartyTransactionEngine.cs')
ledger = read('Views/AccountDetailWindow.xaml.cs')
voucher = read('Views/PartyVoucherWindow.xaml.cs')

# Compare the core Windows chart against the Android V1.3.76 source, not a hand-written list.
cs_block = workspace.split('private static string[][] GetDefaultAccountDefinitions()', 1)[1].split('private static JObject CreateDefaultAccount', 1)[0]
cs_rows = re.findall(r'new\[\]\s*\{\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*"([^"]+)"', cs_block)
check(len(cs_rows) == 22, 'Windows default chart defines exactly 22 core accounts')

if ANDROID.exists():
    android_src = ANDROID.read_text(encoding='utf-8-sig')
    android_block = android_src.split('fun getCleanStructuralAccountsV38', 1)[1].split('return list.filter', 1)[0]
    android_rows = []
    for line in android_block.splitlines():
        if "Account(id" not in line:
            continue
        record_match = re.search(r'Account\((.*)\),?\s*$', line.strip())
        if not record_match:
            continue
        fields = dict(re.findall(r'(id|code|name|category|nature)\s*=\s*"([^"]*)"', record_match.group(1)))
        if all(key in fields for key in ("id", "code", "name", "category", "nature")):
            android_rows.append(tuple(fields[key] for key in ("id", "code", "name", "category", "nature")))
    check(len(android_rows) == 22, 'Android V1.3.76 reference chart defines exactly 22 core accounts')
    check(cs_rows == android_rows, 'Windows core account IDs/codes/names/categories/natures exactly match Android V1.3.76')
else:
    print('SKIP: Android chart parity source not available; set RASHIDI_ANDROID_SOURCE or RASHIDI_ANDROID_CATALOG.')

check('if (accounts.Any(a => String.Equals((string)a["id"], item[0], StringComparison.Ordinal))' in workspace,
      'default repair preserves existing IDs including soft-deleted records')
check('mutations.Any(m => String.Equals(m.Collection, "accounts"' in workspace,
      'default repair avoids duplicate pending upserts for core accounts')
check('["createdAt"] = DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)' in workspace,
      'default account createdAt is serialized as Android-compatible ISO date text')
check('updated["archivedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)' in workspace,
      'archivedAt is serialized as Android-compatible nullable date text')

check('category.StartsWith("revenue", StringComparison.Ordinal)' in main,
      'revenue category filter includes revenue and revenue_contra accounts')
for key in ['manage_cashboxes', 'view_capital_report', 'manage_expenses', 'view_reports', 'view_sales', 'view_accounts', 'manage_accounts']:
    check(key in main, 'Windows account-category access policy uses ' + key)
check('private bool CanAddAccountTransaction' in main and 'private bool CanManageAccountRecord' in main,
      'voucher/edit/archive/delete permissions are checked per account category')
check('CreateAccountFromAccountsView' in main and 'CanCreateAccountInSelectedCategory' in main,
      'new account action enforces permission for the selected account category')

check('var retained = all.FirstOrDefault(a => String.Equals(S(a, "id"), "ACC-CAP-RETAINED"' in editor,
      'opening-balance editor only offers retained earnings account 3104 as counterpart')
check('counter = accounts.FirstOrDefault(a => Active(a) && S(a, "id") == "ACC-CAP-RETAINED")' in engine,
      'opening-balance posting engine forces counterpart account 3104')
check('counterpartLines.Count != 1' in workspace and '"ACC-CAP-RETAINED"' in workspace,
      'atomic account creation validates one and only one 3104 counterpart line')
check('ValidateJournalLinesBalanced(lines)' in workspace,
      'opening transaction is rejected unless debit and credit balance')

check('existingRecord != null && (MoneyMath.B(existingRecord, "isDeleted") || MoneyMath.B(existingRecord, "isArchived"))' in workspace,
      'saving a transaction cannot resurrect a deleted or archived transaction ID')
check('existingType == "opening" || existingType == "opening_balance"' in workspace,
      'opening balance transactions cannot be overwritten through regular transaction editor')
check('dailyClosingId' in workspace.split('public void DeleteManualTransaction', 1)[1].split('public void DeleteQuotation', 1)[0],
      'service layer blocks deleting daily-closing transactions')
check('FindEditablePartyAccount' in ledger and 'new PartyVoucherWindow(_workspace, partyAccount' in ledger,
      'account ledger supports safe edit of eligible party vouchers')
check('tx["updatedBy"] = _user' in voucher and 'tx["updatedAt"]' in voucher,
      'party voucher edit records updatedBy and updatedAt')


accounts_view = read('Views/Pages/AccountsView.xaml')
accounts_code = read('Views/Pages/AccountsView.xaml.cs')
ledger_xaml = read('Views/AccountDetailWindow.xaml')

check(all(label in accounts_view for label in ['ضيافة', 'مواصلات', 'نظافة', 'قرطاسية', 'كهرباء', 'أخرى']),
      'daily-expense category exposes the six requested quick-expense presets')
check('QuickExpense_Click' in accounts_code and 'QuickDailyExpenseRequested?.Invoke' in accounts_code,
      'quick-expense presets route through a real event instead of display-only buttons')
check('OpenQuickDailyExpense' in main and 'ACC-EXP-DAILY' in main and 'new PartyVoucherWindow' in main,
      'quick daily-expense action opens a voucher against account 5200 (or active daily-expense fallback)')
check('SetQuickExpenseAvailability(HasPermission("manage_expenses"))' in main,
      'quick daily-expense controls are permission-gated')
check('operatingExpenseBreakdownPanel' in accounts_view and 'SetExpenseBreakdown' in accounts_code,
      'operating-expense category includes a real breakdown panel')
check('!MoneyMath.B(t, "isDeleted") && !MoneyMath.B(t, "isArchived")' in main and 'expenseAccount' in main,
      'operating-expense breakdown excludes deleted/archived transactions')
check('StartsWith(monthPrefix, StringComparison.Ordinal)' in main,
      'operating-expense breakdown is scoped to current calendar month')
check('defaultCashboxId' in voucher and 'ACC-CASH-MAIN' in voucher,
      'party vouchers prefer configured default cashbox then main cashbox')
check('category == "expense" || category == "daily_expense"' in voucher and '"alayh"' in voucher,
      'expense vouchers default to the debit/expense direction')
check('المسحوبات الشخصية تخصم من حقوق الملكية' in voucher,
      'personal drawings trigger the requested accounting warning')
check('IsEditablePartyVoucherType' in workspace and 'voucher_receipt' in workspace and 'capital_withdraw' in workspace,
      'transaction editor uses an explicit allow-list of editable party voucher types')
check('dailyExpenseQuickPanel' in accounts_view and 'operatingExpenseBreakdownPanel' in accounts_view and 'Grid.Row="5"' in accounts_view,
      'quick actions, expense breakdown and account grid occupy separate layout rows')

print('RESULT: ACCOUNTS STAGE REGRESSION STATIC CHECKS PASSED.')
print('LIMITATION: This test inspects source only; it does not compile C# or execute WPF/SQLite/Firebase.')
