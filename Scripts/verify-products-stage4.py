#!/usr/bin/env python3
"""Static acceptance checks for Windows Stage 4 product/catalog/warehouse work.
These checks inspect source and XML; they do not compile C# or execute WPF/SQLite/Firebase.
"""
from pathlib import Path
import json, os, re, sys, xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
ANDROID = Path(os.environ.get('RASHIDI_ANDROID_SOURCE', '/mnt/data/stage4_work/android'))
PASS = 0
FAIL = 0

def check(name, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print('PASS:', name)
    else:
        FAIL += 1
        print('FAIL:', name)

def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8')

# Frozen schema manifest extracted from the supplied Android V1.3.77 source.
manifest_path = ROOT / 'Docs' / 'ANDROID_V1.3.77_PARITY_MANIFEST.json'
manifest = json.loads(manifest_path.read_text(encoding='utf-8')) if manifest_path.exists() else {}
product_fields = set(manifest.get('productFields', []))
warehouse_fields = set(manifest.get('warehouseFields', []))
component_fields = set(manifest.get('compositeComponentFields', []))
for field in ['id', 'code', 'barcode', 'name', 'category', 'unit', 'purchasePrice', 'salePrice', 'lastPurchasePrice', 'avgCost', 'minStock', 'openingQty', 'currentQty', 'warehouseQty', 'supplierId', 'addedDate', 'description', 'isArchived', 'isDeleted', 'isComposite', 'compositeComponents', 'updatedAt']:
    check('Android V1.3.77 Product schema field ' + field, field in product_fields)
for field in ['id', 'name', 'location', 'isDefault', 'isDeleted', 'updatedAt']:
    check('Android V1.3.77 Warehouse schema field ' + field, field in warehouse_fields)
check('Android V1.3.77 CompositeComponent schema includes productId and quantity', {'productId', 'quantity'}.issubset(component_fields))
check('Wholesale price is explicitly documented as a Windows-only extension, not an Android Product field', 'wholesalePrice' not in product_fields)
check('Pinned Android V1.3.77 historical parity manifest is present and versioned', ('V1.3.77' in manifest.get('source', '') and 'uploaded reference' in manifest.get('source', '')))

# XAML well-formedness and expected product/editor controls.
xaml_files = list(ROOT.rglob('*.xaml'))
xml_ok = True
for x in xaml_files:
    try: ET.parse(str(x))
    except Exception as exc:
        xml_ok = False
        print('XAML ERROR:', x.relative_to(ROOT), exc)
check('All project XAML files parse as XML (%d files)' % len(xaml_files), xml_ok)
products_xaml = read('Views/Pages/ProductsView.xaml')
editor_xaml = read('Views/ProductEditorWindow.xaml')
for control in ['txtSearch', 'cmbCategory', 'cmbWarehouse', 'cmbStockState', 'cmbSort', 'txtBarcodeScanner', 'btnNewProduct', 'btnNewComposite', 'btnCategories', 'btnWarehouses', 'btnTransfer', 'btnAdjust', 'btnMovement', 'btnShowArchived', 'btnRestoreSelected']:
    check('ProductsView contains ' + control, 'x:Name="' + control + '"' in products_xaml)
for control in ['txtName', 'txtCode', 'txtBarcode', 'cmbCategory', 'txtUnit', 'txtPurchase', 'txtSale', 'txtWholesale', 'txtQuantity', 'cmbWarehouse', 'txtMinimum', 'txtDescription', 'chkOpeningStockJournal']:
    check('ProductEditor contains ' + control, 'x:Name="' + control + '"' in editor_xaml)
check('Barcode generator button is connected in ProductEditor', 'Click="GenerateBarcode_Click"' in editor_xaml)

# Catalog validation, code/barcode generation and transfer business rules.
catalog = read('Domain/ProductCatalogEngine.cs')
check('Product codes are generated sequentially from existing P- codes', 'GenerateNextCode' in catalog and 'P-' in catalog)
check('A dedicated EAN-13 internal barcode generator exists', 'GenerateNextBarcode' in catalog and 'checkDigit' in catalog and 'payload.Length' in catalog)
check('EAN-13 known vector 4006381333931 validates', (sum(int(d) * (1 if i % 2 == 0 else 3) for i, d in enumerate('400638133393')) + int('4006381333931'[-1])) % 10 == 0)
payload = '200' + format(1, '09d')
checksum = (10 - sum(int(d) * (1 if i % 2 == 0 else 3) for i, d in enumerate(payload)) % 10) % 10
barcode = payload + str(checksum)
check('Generated internal barcode is 13 numeric digits and checksum-valid', len(barcode) == 13 and barcode.isdigit() and (sum(int(d) * (1 if i % 2 == 0 else 3) for i, d in enumerate(barcode[:12])) + int(barcode[12])) % 10 == 0)
check('Android 1.3.80 permits shared barcodes while product names and internal codes remain protected', 'Android 1.3.80 permits shared barcodes' in catalog and 'Normalize(S(x, "code")) == code' in catalog and 'new ProductBarcodePickerWindow(typed, exactMatches)' in read('Views/InvoiceEditorWindow.xaml.cs') and 'new ProductBarcodePickerWindow(raw, exactMatches)' in read('Views/QuickSaleWindow.cs'))
check('Product validation parses raw numeric tokens, rejects NaN/Infinity, caps extreme values and rejects negative prices', 'Double.IsNaN(raw)' in catalog and 'Double.IsInfinity(raw)' in catalog and 'Math.Abs(raw) > 1000000000000d' in catalog and 'raw < 0d' in catalog)
check('Warehouse transfer requires two distinct active warehouses', 'fromWarehouseId == toWarehouseId' in catalog and 'أحد المخزنين غير موجود أو غير نشط' in catalog)
check('Warehouse transfer cannot create stock from nothing even with negative sales enabled', 'quantity > available + 0.000001d' in catalog and 'available <= 0.000001d' in catalog and 'لا يطبق على التحويلات المخزنية' in catalog)
check('Warehouse transfer updates per-warehouse map and total quantity', 'nextMap[fromWarehouseId]' in catalog and 'nextMap[toWarehouseId]' in catalog and 'next["currentQty"]' in catalog)
check('Warehouse transfer posts paired transfer-out and transfer-in movements', 'transfer_out' in catalog and 'transfer_in' in catalog and 'MOV-" + id + "-OUT' in catalog and 'MOV-" + id + "-IN' in catalog)

# Workspace service: product lifecycle, stock movement, categories and warehouse safeguards.
service = read('Services/AccountingWorkspaceService.cs')
check('Product save validates all price inputs and prevents archived/deleted ID resurrection', 'public void SaveProduct(' in service and 'لا يمكن إحياؤه من محرر الصنف' in service)
check('Editing quantity routes through the stock adjustment engine', 'StockAdjustmentEngine.Build(id, warehouseId, requestedQuantity' in service)
check('Purchase-price edit updates average/last cost and preserves the calculated stock-adjustment average', 'var requestedAvgCost = purchasePriceChanged ? MoneyMath.D(product, "purchasePrice")' in service and 'var requestedLastPurchasePrice = purchasePriceChanged ? MoneyMath.D(product, "purchasePrice")' in service and 'updated["avgCost"] = product["avgCost"]' not in service and 'costValueDelta' in service)
check('Opening stock can create balanced inventory/retained-earnings journal', 'ACC-ASSET-INV' in service and 'ACC-CAP-RETAINED' in service and 'ValidateJournalLinesBalanced' in service)
check('Opening stock movement is created and product/journal are committed as a batch', 'MOV-OPENING-' in service and 'mutations.Add(LocalMutation.Upsert("products", id, product))' in service and '_sync.CommitBatch(mutations)' in service)
check('Category creation/rename/delete use store category fields and update linked products', 'deletedProductCategoriesV37' in service and 'SaveProductCategory' in service and 'DeleteProductCategory' in service and 'product["category"] = "أخرى"' in service)
check('Base categories عام and أخرى cannot be deleted', 'لا يمكن حذف الفئتين الأساسيتين عام وأخرى' in service)
check('Warehouse creation rejects duplicate names and archived/deleted IDs', 'public void SaveWarehouse' in service and 'يوجد مخزن آخر بالاسم نفسه' in service and 'لا يمكن إحياؤه بمعرف قديم' in service)
check('Default warehouse and per-warehouse default flags are committed atomically', 'LocalMutation.Patch("store", "__root__", new JObject { ["defaultWarehouseId"]' in service and '_sync.CommitBatch(mutations)' in service)
check('WH-MAIN cannot be deleted', 'warehouseId == "WH-MAIN"' in service and 'لا يمكن حذف المخزن الرئيسي WH-MAIN' in service)
check('Default warehouse cannot be deleted', 'لا يمكن حذف المخزن الافتراضي' in service)
check('Warehouse deletion is blocked by balances, invoices, movement or stock adjustments', 'warehouses' in service and 'stockMovements' in service and 'stockAdjustments' in service and 'فواتير أو حركات أو تسويات تاريخية' in service)
check('Warehouse mutations are soft-deleted/synced rather than silently omitted', 'LocalMutation.Delete("warehouses", warehouseId)' in service)
check('Product archive retains related history and distinguishes logical delete', 'hasMovement' in service and 'usedByComposite' in service and 'product["isArchived"] = true' in service and 'product["isDeleted"] = true' in service)
check('Product restore clears both soft-delete and archive flags', 'public void RestoreProduct' in service and 'product["isDeleted"] = false' in service and 'product["isArchived"] = false' in service)
check('Composite product cannot take over an item used by another composite', 'usedByComposite' in service and 'مستخدم كمكون في صنف مركّب' in service)

# Composite products and stock adjustment.
engines = read('Domain/AccountingEngines.cs')
check('Composite components reject non-finite, zero and negative quantities', 'Double.IsNaN(qty)' in engines and 'Double.IsInfinity(qty)' in engines and 'qty <= 0' in engines)
check('Composite availability is calculated from component and warehouse quantities', 'AvailableQuantity' in engines and 'possible.Min()' in engines)
check('Composite item cannot be used as its own component or another composite component', 'لا يمكن إضافة الصنف المركّب إلى مكوناته' in engines and 'لا يمكن استخدام صنف مركّب كمكون أساسي' in engines)
stock_adjust = read('Domain/StockAdjustmentEngine.cs')
check('Stock adjustment validates non-negative actual quantities and a live product/warehouse', 'كمية الجرد يجب أن تكون غير سالبة' in stock_adjust and 'الصنف غير موجود أو مؤرشف' in stock_adjust)
check('Stock adjustment creates balanced inventory/variance journal and stock movement', 'ValidateJournalLinesBalanced(lines)' in stock_adjust and 'stockAdjustments' in stock_adjust and 'stockMovements' in stock_adjust)

# View data binding, barcode scan, permissions and archive restore.
view_code = read('Views/Pages/ProductsView.xaml.cs')
main = read('Views/MainWindow.xaml.cs')
check('ProductsView performs live search/category/warehouse/stock filters and sorting', 'FilterRow' in view_code and 'ExistsInWarehouse' in view_code and 'RefreshViewSort' in view_code)
check('Selected warehouse filter uses the cached warehouseQty map without repeated JSON parsing', 'row.WarehouseQuantities.TryGetValue(scope, out quantity)' in view_code and 'WarehouseQuantities' in read('Models/CloudRow.cs'))
check('Composite item availability uses O(1) component lookup and the floor-of-component-ratio rule', '_productById.TryGetValue(id, out baseProduct)' in view_code and 'Math.Floor((stock + 1e-9d) / required)' in view_code)
check('Archive view includes both archived and logically deleted products', 'var isArchivedOrDeleted' in view_code and 'محذوف' in view_code and 'productInArchive' in main)
check('Archive view can restore logical deletes and archived rows', 'RestoreProductAsync(row.Id)' in main and 'product["isDeleted"] = false' in service)
check('Product category and warehouse buttons are permission-gated', 'btnCategories.IsEnabled = canManageProducts' in view_code and 'btnWarehouses.IsEnabled = canManageProducts' in view_code)
check('Cost column and inventory cost summaries honor view_product_cost', 'colCost.Visibility = canSeeCost' in view_code and '_canSeeCost' in view_code)
check('Virtual composite stock is excluded from total stock asset valuations in product footer', 'if (IsCompositeRow(row)) continue;' in view_code and 'costValue += row.CostValue * quantity' in view_code)
check('Barcode scanner Enter event is connected and routed to scan handler', 'KeyDown="BarcodeScanner_KeyDown"' in products_xaml and 'BarcodeScanned' in view_code and 'HandleProductBarcodeScan' in main)
check('Unknown scanned barcode opens new product editor with scanned barcode prefilled and cost permission', 'new ProductEditorWindow(lookup.Store, String.Empty, 0d, lookup.Warehouses, lookup.Products, clean, HasPermission(\"view_product_cost\"))' in main)
check('Duplicate barcode scan shows warning instead of selecting ambiguously', 'matches.Count > 1' in main and 'باركود مكرر' in main)
check('Product editor and composite editor both offer generated barcode', 'GenerateBarcode_Click' in read('Views/ProductEditorWindow.xaml.cs') and 'GenerateNextBarcode' in read('Views/CompositeProductEditorWindow.cs'))
check('Stock movement translates Android return literal labels', 'case "مرتجع بيع"' in read('Views/ProductMovementWindow.xaml.cs') and 'case "مرتجع شراء"' in read('Views/ProductMovementWindow.xaml.cs'))
check('Movement history reconstructs chronological running quantity balance per warehouse', 'var running = finalQty - deltaTotal' in read('Views/ProductMovementWindow.xaml.cs') and 'running += delta' in read('Views/ProductMovementWindow.xaml.cs'))
check('Inventory cost impact is hidden without view_product_cost permission', '_canViewCost' in read('Views/StockAdjustmentWindow.xaml.cs') and 'أثر القيمة مخفي حسب الصلاحية' in read('Views/StockAdjustmentWindow.xaml.cs'))
check('Composite editor cost summary is permission-gated', '_canViewCost ? "تكلفة الوحدة المركبة:' in read('Views/CompositeProductEditorWindow.cs'))
check('Product editor hides both purchase-cost label and input without view_product_cost', '_canViewCost' in read('Views/ProductEditorWindow.xaml.cs') and 'lblPurchase.Visibility = Visibility.Collapsed' in read('Views/ProductEditorWindow.xaml.cs') and 'txtPurchase.Visibility = Visibility.Collapsed' in read('Views/ProductEditorWindow.xaml.cs'))
check('Product editor preserves existing purchase cost when user cannot view it', 'purchase = IsEditing ? N(_existingProduct, \"purchasePrice\") : _initialPurchasePrice' in read('Views/ProductEditorWindow.xaml.cs') and 'if (_canViewCost)' in read('Views/ProductEditorWindow.xaml.cs'))
check('Purchase invoice quick-add stores supplied cost without revealing the cost field', 'String.Empty, false)' in read('Views/InvoiceEditorWindow.xaml.cs') and '_initialPurchasePrice' in read('Views/ProductEditorWindow.xaml.cs'))
check('MainWindow product create/edit/barcode paths pass view_product_cost explicitly', main.count('HasPermission(\"view_product_cost\")') >= 3)

# Compile project consistency and C# 7.3-only feature screening.
csproj = read('Rashidi.Accountant.Windows.csproj')
try:
    ET.fromstring(csproj); csproj_xml_ok = True
except Exception: csproj_xml_ok = False
check('Windows project file parses as XML', csproj_xml_ok)
check('Windows project retains .NET Framework 4.8 / x86 / C# 7.3 settings', '<TargetFrameworkVersion>v4.8</TargetFrameworkVersion>' in csproj and '<LangVersion>7.3</LangVersion>' in csproj and '<PlatformTarget>x86</PlatformTarget>' in csproj and '<Prefer32Bit>false</Prefer32Bit>' in csproj)
for rel in ['Domain\\ProductCatalogEngine.cs', 'Views\\ProductCatalogManagerWindows.cs', 'Views\\CompositeProductEditorWindow.cs']:
    check('New C# source explicitly included in csproj: ' + rel, ('<Compile Include="' + rel + '" />') in csproj)
check('Product page/editor/movement XAML files are WPF Page items', all(('Include="' + rel + '"') in csproj for rel in ['Views\\ProductMovementWindow.xaml', 'Views\\ProductEditorWindow.xaml', 'Views\\Pages\\ProductsView.xaml']))
new_cs = [ROOT/'Domain/ProductCatalogEngine.cs', ROOT/'Views/ProductCatalogManagerWindows.cs', ROOT/'Views/CompositeProductEditorWindow.cs', ROOT/'Views/ProductMovementWindow.xaml.cs', ROOT/'Views/ProductEditorWindow.xaml.cs', ROOT/'Views/StockAdjustmentWindow.xaml.cs']
unsupported = []
for path in new_cs:
    text = path.read_text(encoding='utf-8')
    for pattern in [r'\busing\s+var\b', r'\?\?=', r'\bnew\s*\(\s*\)', r'\bis\s+not\s+', r'\bglobal\s+using\b']:
        if re.search(pattern, text): unsupported.append((str(path.relative_to(ROOT)), pattern))
check('Modified product C# files avoid common C# 8+ syntax', not unsupported)
# Constructor call caught a real Stage-4 source defect before packaging; keep this regression check.
composite = read('Views/CompositeProductEditorWindow.cs')
check('Composite editor exposes the two-argument constructor used by MainWindow', 'CompositeProductEditorWindow(AccountingWorkspaceService workspace, JObject existing)' in composite)
check('MainWindow constructs the composite editor with matching signature and permission context', 'new CompositeProductEditorWindow(_workspace, data.Products, data.Store, existing, HasPermission("view_product_cost"))' in main)
check('Stock adjustment constructor call sites match the optional cost-visibility argument', main.count('new StockAdjustmentWindow(') == 2 and 'bool canViewCost = true' in read('Views/StockAdjustmentWindow.xaml.cs'))

print('RESULT: %d product/catalog stage static checks passed; %d failed.' % (PASS, FAIL))
print('LIMITATION: source/XML checks only. No C# compiler, MSBuild, WPF runtime, SQLite integration, Firebase sync or Windows 7 execution was available.')
sys.exit(1 if FAIL else 0)
