#!/usr/bin/env python3
"""Phase 21: targeted Android 1.3.80 delta repairs for Windows. Static checks only."""
from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
def read(path): return (ROOT / path).read_text(encoding="utf-8-sig", errors="replace")
checks=[]
def check(label, ok): checks.append((bool(ok), label))

project=read("Rashidi.Accountant.Windows.csproj")
quick=read("Views/QuickSaleWindow.cs")
main=read("Views/MainWindow.xaml.cs")
workspace=read("Services/AccountingWorkspaceService.cs")
engine=read("Domain/InvoicePostingEngine.cs")
pdf=read("Services/PdfExportService.cs")
writer=read("Services/VectorPdfDocumentWriter.cs")

check('QuickSaleWindow is explicitly compiled by the legacy project', 'Compile Include="Views\\QuickSaleWindow.cs"' in project)
check('Floating quick-sale is exposed through account menu and Ctrl+Shift+Q', 'OpenQuickSale()' in main and 'Key.Q' in main and 'Ctrl+Shift+Q' in main)
check('Quick-sale barcode input is USB/HID keyboard based and matches exact barcode/code on Enter', 'Search_KeyDown' in quick and 'NormalizeCode((string)p["barcode"])' in quick and 'NormalizeCode((string)p["code"])' in quick and 'Key.Enter' in quick)
check('Unknown USB scans never auto-add the first visible search result', 'لم تتم إضافة أي صنف' in quick and 'else AddSelectedProduct()' not in quick and 'NormalizeSearchText' in quick)
check('Unknown product barcode/name can open the product editor only with product and cost permissions', '_canManageProducts && _canViewProductCost' in quick and 'new ProductEditorWindow(' in quick and 'CreateProductFromQuickSale' in quick)
check('New quick-sale product requires a valid purchase cost and defaults sale price to purchase cost', 'purchaseCost <= 0d' in quick and 'editor.Product["salePrice"] = purchaseCost' in quick)
check('New quick-sale product receives the exact intended opening quantity before being added to sale basket', 'editor.SetQuickSaleDefaults(quantity' in quick and 'editor.RequestedQuantity' in quick and '_products.Add((JObject)saved.DeepClone())' in quick and 'AddProduct(saved)' in quick)
check('Quick-sale product editor locks opening quantity and suppresses independent opening journal', 'SetQuickSaleDefaults(double quantity' in read('Views/ProductEditorWindow.xaml.cs') and 'txtQuantity.IsEnabled = false' in read('Views/ProductEditorWindow.xaml.cs') and 'chkOpeningStockJournal.IsChecked = false' in read('Views/ProductEditorWindow.xaml.cs'))
check('Quick-sale does not introduce a camera scanner dependency', 'Camera' not in quick and 'CameraX' not in quick and 'BarcodeScanner' not in quick)
check('Quick-sale appends to Android-compatible dedicated daily invoice marker', 'بيع سريع موحد عبر الاختصار العائم:' in workspace and 'AppendFloatingQuickSaleItems' in workspace)
check('Quick-sale is blocked after daily closing and annual close boundaries using normalized dates', 'dailyClosings' in workspace and 'EnsureMutationDateAllowed(date' in workspace and 'NormalizeQuickSaleDate((string)x["date"]) == date' in workspace)
check('Quick-sale is blocked for closed/returned reserved invoice', 'completedOrReturned' in workspace and 'HasPositiveValues(x["returnedQuantities"])' in workspace and 'NormalizeQuickSaleDate' in workspace)
check('Repeated equal-price undiscounted lines merge while discounted lines remain separate', 'itemDiscount <= 0.005' in workspace and 'nextQty = MoneyMath.D(oldLine, "qty") + qty' in workspace)
check('Existing invoice-level discount is preserved but clamped to the new subtotal', 'Math.Min(' in workspace and 'MoneyMath.D(existing, "discount")' in workspace)
check('Quick-sale uses per-line discount and validates it against gross line amount', 'itemDiscount > qty * price + 0.000001' in workspace and 'line.Discount' in quick)
check('Quick-sale reuses active cashbox/warehouse or keeps the reserved invoice selections', 'preferredCashboxId' in workspace and 'preferredWarehouseId' in workspace and 'existing["receiveAccountId"]' in workspace and 'existing["warehouseId"]' in workspace)
check('Quick-sale commits invoice, ledger and inventory together through one batch', ('return SaveInvoiceCore(draft' in workspace or 'return SaveInvoice(draft' in workspace) and '_sync.CommitBatch(result.Mutations)' in workspace)
check('Incremental append path is tightly gated by dedicated invoice marker', 'allowFloatingQuickSaleAppend && oldInvoice != null' in engine and 'StartsWith(floatingQuickSaleMarker' in engine)
check('Incremental append preserves historical costs and composite snapshots', 'preservePriorFloatingLine' in engine and 'compositeComponentCosts' in engine and 'N(priorFloatingLine, "cost")' in engine)
check('Incremental append posts only quantity differences, without reversing prior stock', 'previousRequirements' in engine and 'incremental = stockRequirements[key] - previous' in engine and 'oldInvoice != null && !isFloatingQuickSaleAppend' in engine)
check('Incremental append leaves prior movements intact and creates unique new movements', 'oldInvoice != null && !isFloatingQuickSaleAppend' in engine and 'Guid.NewGuid().ToString("N").Substring(0, 6)' in engine)
check('Saved-account picker is connected to session restore and opens a separate scoped window', 'OpenSavedAccounts()' in main and 'RestoreSavedAccountAsync(uid)' in main and 'new LocalStore(scope)' in main)
check('Windows notification area remains active while the cloud window is hidden', 'InitializeTrayIcon()' in main and 'Hide();' in main and 'ShowTrayNotification' in main and '_notificationsTimer.Start()' in main)
check('Tray exposes an explicit final-exit command and disposes its icon', 'ExitFromTray()' in main and 'exitItem.Click' in main and '_trayIcon.Dispose()' in main)
check('Final tray exit warns that queued mutations remain local until the next launch', 'ستبقى العمليات محفوظة محلياً' in main and 'هل تريد الخروج النهائي؟' in main)
check('PDF pages remain vector-rendered/searchable; rasterization is restricted to the optional fallback logo', 'WriteDrawing(page.Drawing' in writer and 'WriteSearchableText(page.TextFragments' in writer and '/ToUnicode' in writer and pdf.count('new RenderTargetBitmap(') == 1 and 'CreateFallbackLogo' in pdf and writer.count('new RenderTargetBitmap(') == 1 and 'WriteDrawing(page.Drawing' in writer)
check('PDF table uses Android-scaled full black grid and 24-row pagination', ('FrozenPen(Color.FromRgb(0, 0, 0), 1.60)' in pdf or 'new Pen(Brush(Color.FromRgb(0, 0, 0)), 1.60)' in pdf) and ('FrozenPen(Color.FromRgb(0, 0, 0), 2.20)' in pdf or 'new Pen(Brush(Color.FromRgb(0, 0, 0)), 2.20)' in pdf) and 'MaxRowsPerPage = 24' in pdf)
check('PDF cell overflow is visibly ellipsized rather than silently clipped', 'TextTrimming.CharacterEllipsis' in pdf and 'MaxLineCount = Math.Max(1, maxLines)' in pdf)
check('Windows Forms/Drawing references are present for Windows 7 notification-area support', 'System.Windows.Forms' in project and 'System.Drawing' in project)

for rel in ["Rashidi.Accountant.Windows.csproj"]:
    try: ET.parse(ROOT/rel); check(rel+' parses as XML', True)
    except Exception as ex: check(rel+' XML parse: '+str(ex), False)

for ok,label in checks: print(('PASS: ' if ok else 'FAIL: ')+label)
failed=[x for x in checks if not x[0]]
print('RESULT: {} passed, {} failed'.format(len(checks)-len(failed),len(failed)))
print('LIMITATION: source-structure checks only; not a C# compiler, live Firebase integration test, accounting simulation or Windows UI test.')
raise SystemExit(1 if failed else 0)
