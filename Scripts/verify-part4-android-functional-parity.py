#!/usr/bin/env python3
"""Part 4: targeted Android 1.3.80 functional parity checks. Static only; no Windows build/runtime."""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
checks = []
def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig', errors='replace')
def check(label, ok):
    checks.append((bool(ok), label))

main = read('Views/MainWindow.xaml.cs')
workspace = read('Services/AccountingWorkspaceService.cs')
engines = read('Domain/AccountingEngines.cs')
party = read('Domain/PartyTransactionEngine.cs')
returns = read('Domain/InvoiceReturnEngine.cs')
posting = read('Domain/InvoicePostingEngine.cs')
reports = read('Domain/ReportsEngine.cs')
ai = read('Services/AiProviderService.cs')
chat = read('Views/TeamChatView.cs')
daily = read('Views/DailyCashClosingWindow.cs')
pdf = read('Services/PdfExportService.cs')
pdf_writer = read('Services/VectorPdfDocumentWriter.cs')

# Accounting balances and date/year filtering.
check('Account balance computation accepts invoice/store/annual-close context',
      'ComputeAccountBalances(IEnumerable<JObject> accounts' in engines and 'IEnumerable<JObject> invoices' in engines and 'IEnumerable<JObject> annualClosings' in engines)
check('Single-pass balances exclude transactions linked to deleted or archived invoices',
      'deletedInvoiceIds' in engines and 'archivedInvoiceIds' in engines and 'includeArchivedTransactions && archivedInvoiceIds.Contains(invoiceId)' in engines and 'IsOpeningBalanceAlreadyCarriedForward' in engines)
check('Account statement snapshot filters the same deleted/annual/opening carry-forward records',
      'accountSnapshot' in read('Views/AccountDetailWindow.xaml.cs') and 'IsOpeningBalanceAlreadyCarriedForward' in read('Views/AccountDetailWindow.xaml.cs'))
check('Statistics and notification balances pass invoice/store/annual-close context',
      'ComputeAccountBalances(accounts, transactions, false, invoices, store' in main)
check('Annual close carries active balance-sheet and configured custom categories',
      'balanceSheetCategories' in workspace and 'customAccountCategories' in workspace and 'custom_' in workspace)

# Returns and KPIs.
check('Sales return revenue uses debit from contra-revenue lines and falls back to transaction amount',
      'StatisticsSaleReturnRevenue' in main and 'MoneyMath.D(x, "debit")' in main and 'MoneyMath.D(transaction, "amount")' in main)
check('Sales return COGS uses COGS credit and falls back to inventory debit',
      'ACC-COST-COGS' in main and 'ACC-ASSET-INV' in main and 'return rows.Where' in main)
check('Purchase returns use inventory credit and fall back to transaction amount',
      'StatisticsPurchaseReturnValue' in main and 'MoneyMath.D(x, "credit")' in main and 'ACC-ASSET-INV' in main)
check('Return transactions take date-range priority and legacy returnedQuantities fallback is used only without linked returns',
      'linkedSaleReturnIds' in main and 'linkedPurchaseReturnIds' in main and 'salesReturnsFallback' in main and 'purchaseReturnsFallback' in main)
check('Deleted/archived invoices and transactions are excluded from KPI inputs',
      'inactiveInvoiceIds' in main and 'String.Equals((string)i["status"], "deleted"' in main and '!MoneyMath.B(t, "isArchived")' in main)
check('Customer and supplier KPIs accept singular and plural legacy category labels',
      '"customers"' in main and '"suppliers"' in main and 'var customerDebt' in main and 'var supplierDue' in main)

# Bank/wallet voucher semantics and return cost basis.
check('Regular bank/wallet vouchers allow any other active counter-account and forbid self-posting',
      'permits any other active account as the counterpart' in party and 'String.Equals(S(counter, "id"), targetAccountId' in party)
check('Bank/wallet lahu/alayh inversion is applied to voucher mode',
      'bankWallet && !isOpening ? (mode == "alayh" ? "lahu" : "alayh") : mode' in party)
check('Purchase return is capped by weighted-average stock cost value',
      'ComputePurchaseReturnCostValue' in returns and 'currentQty' in returns and 'avgCost' in returns)
check('Invoice edits consider later stock adjustments and historical product snapshots',
      'stockAdjustments' in posting and 'compositeComponents' in posting)
check('Invoice save uses a single consistent SQLite workspace snapshot including store and stock adjustments',
      'ReadWorkspaceSnapshot("accounts", "products", "warehouses", "invoices", "stockMovements", "stockAdjustments", "transactions", "dailyClosings")' in workspace and 'workspaceSnapshot.Store' in workspace)

# Product and warehouse behavior.
check('Low-stock report includes composite virtual availability across all warehouses',
      'CompositeProductEngine.AvailableQuantity(p, products, warehouseId)' in reports and 'var warehouseId = "ALL"' in reports)
check('Shared barcode collisions are disambiguated with a product picker in invoice editor and quick sale',
      'Android 1.3.80 permits shared barcodes' in read('Domain/ProductCatalogEngine.cs') and
      'new ProductBarcodePickerWindow(typed, exactMatches)' in read('Views/InvoiceEditorWindow.xaml.cs') and
      'new ProductBarcodePickerWindow(raw, exactMatches)' in read('Views/QuickSaleWindow.cs'))
check('Composite product cost is recomputed from component costs on component save',
      'SaveCompositeProductCore' in workspace and 'purchasePrice' in workspace and 'avgCost' in workspace)
check('Daily service invoice records use printing record amount once, not per-page multiplication',
      'paperCount' in read('Domain/ServiceDailyInvoiceEngine.cs') and '"qty"] = 1d' in read('Domain/ServiceDailyInvoiceEngine.cs') and '"total"] = Math.Round(price, 2' in read('Domain/ServiceDailyInvoiceEngine.cs'))
check('Service order delivered transition stamps deliveredDate with the current date',
      'deliveredDate' in workspace and 'DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)' in workspace)

# Daily close parity, optional settings, and movement visibility.
check('Daily close preview uses active cashbox and invoice-aware balance context',
      'ComputeAccountBalances(accounts, transactions, false,' in workspace and 'snapshot["invoices"]' in workspace)
check('Optional zero-value close fields obey the corresponding store settings',
      'dailyClosingShowEmptyGeneralExpenses' in daily and 'dailyClosingShowEmptyCashPurchases' in daily and 'dailyClosingShowEmptyCashReturns' in daily and 'dailyClosingShowEmptyCustomerPayments' in daily)
check('Additional balance is read-only and service-side guarded without the grant',
      'IsReadOnly = !_canManageAdditionalBalance' in daily and 'if (!canManageAdditionalBalance && Math.Abs(extraBalance - existingExtraBalance) > 0.005d)' in workspace)
check('Bank/wallet movement setting gates display in read detail, PDF and create/edit window',
      main.count('dailyClosingShowBankWalletMovements') >= 2 and 'dailyClosingShowBankWalletMovements' in daily and 'cashMovements' in main)
check('Bank/wallet movement display derives signed impact from the selected account nature',
      'selectedImpact' in main and 'selected["nature"]' in main and 'counterpartLines' in main)
check('Daily bank/wallet movement rows are display-only and do not feed the closing formula',
      'حركات البنوك والمحافظ المسجلة على الحساب المحدد (للعرض فقط)' in daily and 'BuildDailyClosingCashMovementRows(preview' in main)

# Permissions, chat, AI providers, PDF.
check('Annual closing screen and service authorize owner or perform_annual_closing permission',
      'HasPermission("perform_annual_closing")' in main and 'var canAnnualClose = isOwner || _sync.HasPermission("perform_annual_closing")' in workspace)
check('Notification activation carries direct/group conversation destination to TeamChatView',
      '_pendingChatConvType' in main and '_pendingChatConvId' in main and '_pendingChatPeerId' in main and 'ApplyInitialConversation' in chat)
check('Team chat enforces Android-compatible 4000-character message limit',
      'text.Length > 4000' in chat)
check('Gemini model listing paginates with pageToken and strips models prefix from requested model names',
      'pageToken' in ai and 'Replace("models/"' in ai)
check('Groq provider filters non-chat models and does not retry over quota HTTP 429',
      'whisper' in ai and 'embedding' in ai and 'orpheus' in ai and '429' in ai)
check('OpenRouter sends HTTP-Referer and X-Title headers',
      'HTTP-Referer' in ai and 'X-Title' in ai)
check('PDF page content is vector/searchable; fallback rasterization is limited to optional logo',
      'WriteDrawing(page.Drawing' in pdf_writer and 'WriteSearchableText(page.TextFragments' in pdf_writer and '/ToUnicode' in pdf_writer and
      pdf.count('new RenderTargetBitmap(') == 1 and 'CreateFallbackLogo' in pdf and pdf_writer.count('new RenderTargetBitmap(') == 1)
check('PDF export entry points enforce export_share_pdf permission',
      'export_share_pdf' in main and 'ExportGridReport' in pdf)

failed = [label for ok, label in checks if not ok]
for ok, label in checks:
    print(('PASS: ' if ok else 'FAIL: ') + label)
print('RESULT: {}/{} passed, {} failed'.format(len(checks)-len(failed), len(checks), len(failed)))
if failed:
    sys.exit(1)
print('LIMITATION: static parity checks only; no C# compilation, WPF runtime, Firebase or actual Windows 7 x86 test was executed.')
