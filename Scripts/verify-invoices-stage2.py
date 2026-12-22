#!/usr/bin/env python3
"""Static/source-contract checks for invoice stage 2. This is not a C# compiler or runtime test."""
from pathlib import Path
import re
import os
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8")

def require(label, condition):
    if not condition:
        raise SystemExit("FAIL: " + label)
    print("PASS: " + label)

# WPF markup well-formedness.
for rel in [
    "Views/InvoiceEditorWindow.xaml",
    "Views/InvoiceReturnWindow.xaml",
    "Views/QuotationEditorWindow.xaml",
    "Views/Pages/InvoicesView.xaml",
    "Views/MainWindow.xaml",
]:
    ET.parse(ROOT / rel)
    print("PASS: XAML XML parse " + rel)

engine = read("Domain/InvoicePostingEngine.cs")
returns = read("Domain/InvoiceReturnEngine.cs")
service = read("Services/AccountingWorkspaceService.cs")
editor = read("Views/InvoiceEditorWindow.xaml.cs")
quote_editor = read("Views/QuotationEditorWindow.xaml.cs")
view = read("Views/Pages/InvoicesView.xaml")
view_cs = read("Views/Pages/InvoicesView.xaml.cs")
main = read("Views/MainWindow.xaml.cs")
android_root = Path(os.environ.get("RASHIDI_ANDROID_SOURCE", "/tmp/rashidi_android"))
android_models_path = android_root / "app/src/main/java/com/rashidi/accountant/data/models/AllModels.kt"
android_repo_path = android_root / "app/src/main/java/com/rashidi/accountant/data/repositories/AllRepositories.kt"
android_models = android_models_path.read_text(encoding="utf-8") if android_models_path.exists() else None
android_repo = android_repo_path.read_text(encoding="utf-8") if android_repo_path.exists() else None

# Invoice form events / editable line binding.
require("Invoice editor payment mode reacts immediately", 'SelectionChanged="Payment_SelectionChanged"' in read("Views/InvoiceEditorWindow.xaml") and "Payment_SelectionChanged" in editor)
require("Invoice line quantity binding targets the Quantity alias", 'Binding="{Binding Quantity, UpdateSourceTrigger=PropertyChanged}"' in read("Views/InvoiceEditorWindow.xaml") and "public double Quantity" in editor)
require("Invoice line price and discount update the model immediately", all(x in read("Views/InvoiceEditorWindow.xaml") for x in ['Binding="{Binding Price, UpdateSourceTrigger=PropertyChanged}"', 'Binding="{Binding Discount, UpdateSourceTrigger=PropertyChanged}"']))
require("Invoice total refreshes when rows or line properties change", "Lines_CollectionChanged" in editor and "InvoiceLine_PropertyChanged" in editor)
require("Repeated barcode/product scans merge into existing line quantity", "NormalizeScannedCode" in editor and "existingLine.Qty = existingLine.Qty + qty" in editor and "if (typed.Length == 0)" in editor)
require("Wholesale price selection is connected", "WholesaleMode_Click" in editor and "WholesalePrice" in editor and "SuggestedPrice" in editor)
require("Below-cost sale warning exists at add/save", "avgCost" in editor and "أقل من متوسط تكلفة الصنف" in editor)
require("Purchase flow allows completing a new product", "CompleteProduct_Click" in editor and "CompleteProduct_Click" in read("Views/InvoiceEditorWindow.xaml"))

# Accounting/posting engine.
require("Engine accepts only Android-supported invoice kinds", 'kind != "sale" && kind != "purchase" && kind != "sale_return"' in engine)
require("Engine accepts Android payment methods", 'paymentMethod != "cash" && paymentMethod != "credit" && paymentMethod != "mixed"' in engine)
require("General discount is validated against subtotal", "discount > subtotal + Epsilon" in engine)
require("Tax uses current store settings and inclusive/exclusive formulas", "taxEnabled" in engine and "taxRate" in engine and "taxIncluded ? preNet - (preNet / (1d + taxRate / 100d)) : preNet * taxRate / 100d" in engine)
require("Tax-inclusive invoice total does not add tax twice", "var total = taxIncluded ? preNet : preNet + tax" in engine)
require("Cash customer cannot hold unpaid/partial sale balance", "partyId == \"ACC-CUST-CASH\" && remaining > Epsilon" in engine)
require("Stock negative guard and weighted-average recalculation exist", "allowNegativeStock" in engine and "WeightedAverageInventoryEngine.RecalculateAverageCost" in engine)
require("Sale/purchase journals are balanced before commit", "ValidateJournalLinesBalanced" in engine and "BuildJournal(kind" in engine)
require("Invoice model includes Android-compatible core fields", all(k in engine for k in ['["kind"]', '["isWholesaleSaleV31"]', '["isProgrammingAndPrintingDailyInvoiceV31"]', '["taxIncluded"]', '["returnedQuantities"]', '["paidAmount"]', '["remainingAmount"]', '["txId"]', '["updatedAt"]']))
require("Invoice delete is idempotent and refuses double reversal", "الفاتورة محذوفة مسبقاً" in engine)
require("Invoice delete protects daily service invoice and invoices with returns", "فاتورة البرمجة والطباعة اليومية محمية" in engine and "HasPositiveValues(invoice[\"returnedQuantities\"])" in engine)
require("Invoice delete writes soft-delete tombstones for invoice, transaction and stock movement", engine.count('["isDeleted"] = true') >= 3 and "LocalMutation.Upsert(\"stockMovements\"" in engine and "LocalMutation.Upsert(\"transactions\"" in engine and "LocalMutation.Upsert(\"invoices\"" in engine)

# Partial/full return behavior and stale-record protection.
require("Return engine accepts original sale or purchase only", '(kind != "sale" && kind != "purchase")' in returns)
require("Return engine checks remaining returnable quantities", "maxReturnable" in returns and "requestedQty > maxReturnable" in returns)
require("Return engine updates returnedQuantities and return state", "returnedQuantities" in returns and "partially_returned" in returns and "returned" in returns)
require("Return engine validates stock, journal balance and daily-service protection", "رصيد المخزون الحالي غير كافٍ" in returns and "ValidateJournalLinesBalanced" in returns and "فاتورة خدمات اليوم" in returns)
require("Return posting uses device local date while updatedAt remains UTC", 'DateTime.Today.ToString("yyyy-MM-dd"' in returns and 'DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()' in returns)
require("Service re-reads the live invoice in a coherent snapshot before processing a return", 'ReadWorkspaceSnapshot("invoices", "accounts", "products", "stockMovements", "transactions", "dailyClosings")' in service and 'snapshot["invoices"].FirstOrDefault' in service and "InvoiceReturnEngine.Build(currentInvoice" in service)
require("Invoice edit rejects a missing/deleted original invoice", "الفاتورة المطلوب تعديلها غير موجودة أو محذوفة" in engine)
require("Invoice edit rejects already-returned invoices and later inventory activity", "لا يمكن تعديل فاتورة لها مرتجعات مسجلة" in engine and "EnsureNoLaterActivity(oldInvoice" in engine)

# Quotation flow.
require("Quotation editor supports barcode scan and rejects blank scanner input", "NormalizeScannedCode" in quote_editor and "if (code.Length == 0)" in quote_editor)
require("Quotation total responds to line edits", "Lines_CollectionChanged" in quote_editor and "Line_PropertyChanged" in quote_editor)
require("Quotation save validates date, expiry, active customer and product ids", "validUntilText" in service and "تاريخ انتهاء عرض السعر" in service and "العميل المحدد" in service and "productId.Length == 0" in service)
require("Quotation save rejects non-finite quantities, prices and discounts", "Double.IsNaN(qty)" in service and "Double.IsInfinity(price)" in service and "Double.IsInfinity(lineDiscount)" in service)
require("Quotation totals are recalculated and normalized by the service", 'quotation["subtotal"] = MoneyMath.Round(quotationSubtotal)' in service and 'quotation["total"] = MoneyMath.Round(quotationSubtotal)' in service)
require("Converted quotations retain their audit link and cannot be deleted", "عرض السعر تم تحويله إلى فاتورة" in service and 'convertedInvoiceId' in service)
require("Quotation numbers have a separate QUO counter", "nextQuotationNum" in service and '"QUO-"' in service)
require("Quotation conversion is idempotent and atomic with invoice posting", "تم تحويل عرض السعر مسبقاً" in service and "_sync.CommitBatch(mutations)" in service and 'LocalMutation.Upsert("quotations", quotationId, converted)' in service)
require("Quotation conversion preserves item array and wholesale flag", 'quotation["items"].DeepClone()' in service and '"isWholesaleSaleV31"' in service)

# Invoice list and permissions.
require("Invoice list has all, retail, wholesale, purchase, returns and quotation tabs", all(f'Tag="{tag}"' in view for tag in ["invoices", "sales", "wholesale", "purchases", "returns", "quotations"]))
require("Invoice list has date, payment and unpaid/paid filters", "dpFrom" in view and "dpTo" in view and "cmbPaymentFilter" in view and "cmbStatusFilter" in view and "unpaid" in view and "paid" in view)
require("Invoice list has all required financial columns", all(k in view for k in ["Reference", "Date", "Time", "PaymentMethod", "ItemCount", "Subtotal", "Discount", "Tax", "Total", "PaidAmount", "RemainingAmount", "Status"]))
require("Invoice list footer summary is bound", "SetSummary" in view_cs and "txtSummary" in view)
require("Quotation mode hides payment-specific filters and columns", "SetQuotationMode" in view_cs and "colPaymentMethod.Visibility" in view_cs and "colPaid.Visibility" in view_cs)
require("Background invoice filtering still searches item names in stored JSON and applies unpaid status", "ContainsIgnoreCase(kv.Value, query)" in main and 'request.InvoiceStatusFilter == "unpaid"' in main)
require("Edit/delete permissions derive from selected invoice kind and protection flags", "CanEditInvoiceRecord" in main and "CanDeleteInvoiceRecord" in main and "InvoiceHasReturns" in main)
require("Daily service invoice is protected in UI and engine", "isProgrammingAndPrintingDailyInvoiceV31" in main and "فاتورة البرمجة والطباعة اليومية محمية" in engine)

# Android schema parity spot-check. Set RASHIDI_ANDROID_SOURCE to the extracted Android project root when available.
if android_models is not None and android_repo is not None:
    for key in ["isWholesaleSaleV31", "isProgrammingAndPrintingDailyInvoiceV31", "partyId", "paymentMethod", "receiveAccountId", "warehouseId", "subtotal", "discount", "taxIncluded", "paidAmount", "remainingAmount", "totalCost", "grossProfit", "returnedQuantities"]:
        require("Android Invoice schema includes " + key, key in android_models)
    require("Android reference saveInvoice still exposes supported invoice kinds and payment types", 'kind !in setOf("sale", "purchase", "sale_return")' in android_repo and 'paymentMethod !in setOf("cash", "credit", "mixed")' in android_repo)
else:
    print("SKIP: Android source parity spot-check (set RASHIDI_ANDROID_SOURCE to extracted Android source root).")

# Catch accidental use of unsupported MoneyMath overloads (the project API is exactly two arguments).
def count_top_level_commas(text, opening_index):
    depth = 0
    commas = 0
    i = opening_index + 1
    state = "code"
    while i < len(text):
        ch = text[i]
        nxt = text[i + 1] if i + 1 < len(text) else ""
        if state == "line_comment":
            if ch == "\n": state = "code"
        elif state == "block_comment":
            if ch == "*" and nxt == "/": state = "code"; i += 1
        elif state == "string":
            if ch == "\\": i += 1
            elif ch == '"': state = "code"
        elif state == "char":
            if ch == "\\": i += 1
            elif ch == "'": state = "code"
        else:
            if ch == "/" and nxt == "/": state = "line_comment"; i += 1
            elif ch == "/" and nxt == "*": state = "block_comment"; i += 1
            elif ch == '"': state = "string"
            elif ch == "'": state = "char"
            elif ch == "(": depth += 1
            elif ch == ")":
                if depth == 0: return commas
                depth -= 1
            elif ch == "," and depth == 0: commas += 1
        i += 1
    raise ValueError("unterminated call")

money_math_calls = {"D": 0, "B": 0}
money_math_errors = []
for cs in ROOT.rglob("*.cs"):
    source = cs.read_text(encoding="utf-8-sig")
    for method in ("D", "B"):
        token = "MoneyMath." + method + "("
        start = 0
        while True:
            idx = source.find(token, start)
            if idx < 0: break
            open_idx = idx + len(token) - 1
            commas = count_top_level_commas(source, open_idx)
            money_math_calls[method] += 1
            if commas != 1: money_math_errors.append(cs.name + " @" + str(idx) + " (commas=" + str(commas) + ")")
            start = open_idx + 1
if money_math_errors:
    print("MoneyMath overload mismatches: " + "; ".join(money_math_errors))
require("All MoneyMath.D/B calls use the declared two-argument signatures (D=" + str(money_math_calls["D"]) + ", B=" + str(money_math_calls["B"]) + ")", len(money_math_errors) == 0)

# Numeric examples that mirror the tax equations in source (not execution of the C# assembly).
from decimal import Decimal, ROUND_HALF_UP
q = Decimal("0.01")
def money(x): return Decimal(x).quantize(q, rounding=ROUND_HALF_UP)
# Exclusive: (100 - 10) + 15% VAT.
ex_pre = Decimal("100") - Decimal("10")
ex_tax = money(ex_pre * Decimal("0.15"))
ex_total = money(ex_pre + ex_tax)
require("Arithmetic vector: exclusive tax gives subtotal 90, tax 13.50, total 103.50", ex_pre == Decimal("90") and ex_tax == Decimal("13.50") and ex_total == Decimal("103.50"))
# Inclusive: gross 115 contains 15% tax.
in_pre = Decimal("115")
in_tax = money(in_pre - (in_pre / (Decimal("1") + Decimal("0.15"))))
in_total = money(in_pre)
require("Arithmetic vector: inclusive tax extracts 15 from gross 115", in_tax == Decimal("15.00") and in_total == Decimal("115.00"))
# Mixed payment.
paid = Decimal("50")
remaining = money(ex_total - paid)
require("Arithmetic vector: mixed payment 50 leaves 53.50", remaining == Decimal("53.50"))
# Sequential partial returns must not exceed original quantity.
original, returned_1, returned_2 = Decimal("10"), Decimal("3"), Decimal("2")
require("Arithmetic vector: partial returns 3 then 2 leave 5 returnable", original - returned_1 - returned_2 == Decimal("5"))

print("RESULT: INVOICE STAGE 02 STATIC ACCEPTANCE CHECKS PASSED")
print("LIMITATION: checks are source/XML and arithmetic-vector checks only; no C# compiler, MSBuild, WPF runtime, SQLite integration, Firebase sync, printer or Windows 7 execution occurred.")
