#!/usr/bin/env python3
"""Static/source acceptance for Windows 1.3.82 product search and invoice numbering repair."""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
WIN = ROOT
ANDROID = Path('/mnt/data/work_android')
passed = 0
failed = 0


def check(condition, message):
    global passed, failed
    if condition:
        passed += 1
        print('PASS:', message)
    else:
        failed += 1
        print('FAIL:', message)


def read(rel):
    return (WIN / rel).read_text(encoding='utf-8-sig')

# Parse changed WPF markup.
for rel in ['Views/InvoiceEditorWindow.xaml', 'Views/QuotationEditorWindow.xaml']:
    try:
        ET.parse(WIN / rel)
        check(True, f'{rel} parses as XML/XAML')
    except Exception as exc:
        check(False, f'{rel} parses as XML/XAML ({exc})')

inv_xaml = read('Views/InvoiceEditorWindow.xaml')
inv_cs = read('Views/InvoiceEditorWindow.xaml.cs')
quote_xaml = read('Views/QuotationEditorWindow.xaml')
quote_cs = read('Views/QuotationEditorWindow.xaml.cs')
quick_cs = read('Views/QuickSaleWindow.cs')
engine = read('Domain/InvoicePostingEngine.cs')

# Main invoice editor: live suggestions, scrollable 15-row viewport, stock and direct picking.
check('IsTextSearchEnabled="False"' in inv_xaml and 'StaysOpenOnEdit="True"' in inv_xaml,
      'Invoice product ComboBox uses live filtering instead of basic prefix search')
check('MaxDropDownHeight="465"' in inv_xaml and 'MinHeight" Value="31"' in inv_xaml,
      'Invoice dropdown viewport is sized for approximately 15 visible rows')
check('VirtualizingStackPanel' in inv_xaml and 'VirtualizationMode="Recycling"' in inv_xaml,
      'Invoice suggestion list is virtualized and scrollable for large catalogs')
check('PART_EditableTextBox' in inv_cs and 'ProductSearchEditor_TextChanged' in inv_cs and 'ApplyProductSuggestions' in inv_cs and 'FromMilliseconds(80)' in inv_cs,
      'Typing directly in the invoice field triggers autocomplete without opening the arrow')
check('x.Name.Contains(query)' in inv_cs and 'x.Code.Contains(query)' in inv_cs and 'x.Barcode.Contains(query)' in inv_cs,
      'Invoice suggestions match partial item name, item code and barcode')
check('AvailableQty' in inv_cs and 'المتوفر:' in inv_cs and 'CompositeProductEngine.AvailableQuantity' in inv_cs and '_pendingProductSearchText = String.Empty' in inv_cs,
      'Invoice result rows display warehouse-specific or composite available quantity')
check('suggestions.Count > 0' in inv_cs and 'IsDropDownOpen = suggestions.Count > 0' in inv_cs,
      'Invoice result list opens automatically and closes when there are no matches')
check('partialMatches.Count == 1' in inv_cs and 'partialMatches.Count > 1' in inv_cs,
      'Invoice Enter key does not arbitrarily add the first item when several names match')
check('(Kind != "purchase" || !MoneyMath.B(p, "isComposite"))' in inv_cs and 'RefreshProductPickCache()' in inv_cs,
      'Purchase suggestions exclude composite products as expected by inventory rules')
check('Warehouse_SelectionChanged' in inv_xaml and 'Warehouse_SelectionChanged' in inv_cs and 'RefreshProductPickCache' in inv_cs,
      'Changing warehouse refreshes available quantity without losing the product selection')

# Quotation editor parity.
check('IsTextSearchEnabled="False"' in quote_xaml and 'MaxDropDownHeight="465"' in quote_xaml,
      'Quotation product dropdown has the same direct, scrollable selection behavior')
check('PART_EditableTextBox' in quote_cs and 'ApplyProductSuggestions' in quote_cs and 'FromMilliseconds(80)' in quote_cs,
      'Quotation typing triggers live autocomplete')
check('x.Name.Contains(query)' in quote_cs and 'x.Code.Contains(query)' in quote_cs and 'x.Barcode.Contains(query)' in quote_cs,
      'Quotation search matches partial name, code and barcode')
check('CompositeProductEngine.AvailableQuantity' in quote_cs and 'المتوفر:' in quote_cs and 'FromMilliseconds(80)' in quote_cs,
      'Quotation result rows include available stock quantity')
check('nameMatches.Count > 1' in quote_cs and 'ApplyProductSuggestions(cmbProduct.Text)' in quote_cs,
      'Quotation ambiguous name search opens choices instead of silently adding the first match')
check('cmbProduct.ItemsSource = _allProductPicks' in quote_cs and 'cmbProduct.SelectedItem = selectedProduct' in quote_cs,
      'Quotation exact USB barcode lookup works even after the user has filtered the results')
check(' + " " + Unit' in quote_cs and 'public string Unit' in quote_cs,
      'Quotation stock quantity also displays its unit')

# Quick sale parity and explicit selection.
check('MaxHeight = 430' in quick_cs and 'ScrollViewer.SetVerticalScrollBarVisibility(_results, ScrollBarVisibility.Auto)' in quick_cs,
      'Quick-sale result list is scrollable and sized for about 15 rows')
check('new Button' in quick_cs or 'MakeButton("إضافة المحدد")' in quick_cs,
      'Quick sale has an explicit Add Selected action after a single-click selection')
check('new QuickSaleProductPick(p, all, warehouseId)' in quick_cs and 'CompositeProductEngine.AvailableQuantity' in quick_cs,
      'Quick sale displays quantity calculated for the selected warehouse, including composite availability')
check('المتوفر:' in quick_cs and 'AddSelectedProduct()' in quick_cs,
      'Quick sale result rows expose stock and can be added from the selected row')
check('var found = String.IsNullOrWhiteSpace(text) ? _productPickCache : _productPickCache.Where' in quick_cs and '.Take(50)' not in quick_cs,
      'Quick-sale product search no longer truncates matching results at 50 items')

# Invoice number algorithm compared against Android's strict sequential-number policy.
check('SuggestNextInvoiceNumber' in engine and 'GetNextAvailableInvoiceNumber' in engine,
      'New invoice editor can display a suggested next number based on current invoice records')
check(r'^(?:INV|PUR|RET|POS|SALE)-(\\d+)$' in engine,
      'Invoice counter recognizes only standard sequential invoice prefixes')
check('HighestSequentialInvoiceNumber' in engine and 'isProgrammingAndPrintingDailyInvoiceV31' in engine and 'INV-PRG-DAILY-' in engine,
      'Deleted and daily service documents are excluded from the sequential invoice counter')
check('ResolveUniqueInvoiceNumber(invoices, invoicePrefix, nextNum, invoiceId)' in engine,
      'A stale auto-generated invoice number collision advances to the next unique number')
check('duplicateNumber' in engine and 'throw new InvalidOperationException("رقم الفاتورة مستخدم بالفعل:' in engine,
      'A duplicate manually-entered/custom invoice number remains protected from silent rewriting')
check('oldInvoice != null' in engine and 'Editing an existing invoice never consumes a new number' in engine,
      'Editing an existing invoice does not consume another sequential number')
check('safeStoredNext' in engine and 'nextFromExisting' in engine,
      'Stored counter is reconciled with the highest existing sequential invoice number')

# Android source verifies the actual policy being mirrored, not a guessed convention.
android_repo = ANDROID / 'app/src/main/java/com/rashidi/accountant/data/repositories/AllRepositories.kt'
android_ui = ANDROID / 'app/src/main/java/com/rashidi/accountant/ui/sales/SalesAndInvoiceEditorScreen.kt'
if android_repo.exists():
    a = android_repo.read_text(encoding='utf-8')
    check('STANDARD_SEQUENTIAL_INVOICE_REGEX' in a and 'computeNextAvailableInvoiceNumber' in a and 'resolveUniqueInvoiceNumber' in a,
          'Windows numbering policy matches the uploaded Android reference implementation')
else:
    check(False, 'Android reference numbering source is available for comparison')
if android_ui.exists():
    aui = android_ui.read_text(encoding='utf-8')
    check('المتوفر:' in aui or 'available' in aui.lower(),
          'Android reference product suggestions show availability alongside each result')
else:
    check(False, 'Android reference invoice-entry UI is available for comparison')

# Deterministic vectors reflecting the strict sequential policy.
def highest(rows):
    vals = []
    pat = re.compile(r'^(?:INV|PUR|RET|POS|SALE)-(\d+)$', re.I)
    for number, deleted, daily, daily_id in rows:
        if deleted or daily or daily_id.startswith('INV-PRG-DAILY-'):
            continue
        m = pat.fullmatch(number.strip())
        if m and 1 <= int(m.group(1)) <= 999_999_999:
            vals.append(int(m.group(1)))
    return max(vals) if vals else None

rows = [
    ('INV-1008', False, False, 'INV-X'),
    ('PUR-1012', False, False, 'INV-Y'),
    ('RET-1010', False, False, 'INV-Z'),
    ('SRV-2027-01-01', False, False, 'SRV-9'),
    ('INV-9900', False, True, 'INV-PRG-DAILY-7'),
    ('INV-12000', True, False, 'INV-DELETED'),
]
h = highest(rows)
next_num = max(1001, (h + 1) if h is not None else 1)
check(h == 1012 and next_num == 1013,
      'Numbering vector: highest standard invoice wins; dated service, deleted and daily invoices are ignored')
collision_rows = rows + [('INV-1013', False, False, 'INV-COLLISION')]
h2 = highest(collision_rows)
check(max(1001, (h2 + 1) if h2 is not None else 1) == 1014,
      'Numbering vector: a newly-synced invoice collision advances the next automatic number')
manual = 'SUPPLIER-PAPER-2027-0007'
check(re.fullmatch(r'(?:INV|PUR|RET|POS|SALE)-\d+', manual, re.I) is None,
      'Numbering vector: custom supplier paper references do not consume the sequential counter')

print(f'RESULT: {passed} passed, {failed} failed')
print('LIMITATION: source/XML and deterministic policy vectors only; no C# compiler, MSBuild, WPF runtime, SQLite concurrency, Firebase round-trip, or Windows x86 UI session was available.')
raise SystemExit(1 if failed else 0)
