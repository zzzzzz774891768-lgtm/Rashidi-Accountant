#!/usr/bin/env python3
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PASS = 0
FAIL = 0

def check(label, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print("PASS:", label)
    else:
        FAIL += 1
        print("FAIL:", label)

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

engine = read("Domain/StockAdjustmentEngine.cs")
main = read("Views/MainWindow.xaml.cs")
xaml = read("Views/MainWindow.xaml")
search = read("Views/GlobalSearchWindow.cs")
accounts = read("Views/Pages/AccountsView.xaml.cs")
csproj = ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj").getroot()

check("Batch stock adjustment numeric helper resolves through MoneyMath.D", "private static double D(JObject o, string key) { return MoneyMath.D(o, key); }" in engine)
check("All batch D(item, field) calls are covered by the helper", bool(re.search(r'private static double D\(JObject o, string key\)', engine)) and len(re.findall(r'(?<![A-Za-z0-9_.])D\(item,', engine)) == 9)
check("Search window is explicitly compiled by the legacy csproj", any((n.attrib.get("Include") or "").replace("/", "\\").lower() == r"views\globalsearchwindow.cs" for n in csproj.findall(".//{http://schemas.microsoft.com/developer/msbuild/2003}Compile")))
check("Global search button event is wired in MainWindow.xaml", 'Click="GlobalSearch_Click"' in xaml)
check("Global search reads accounts/products/invoices from one workspace snapshot", 'ReadWorkspaceSnapshot("accounts", "products", "invoices")' in main)
check("Account search filters inactive, deleted and archived account records", 'CanSearchGlobalAccount' in main and 'MoneyMath.B(account, "isDeleted")' in main and 'MoneyMath.B(account, "isArchived")' in main)
check("Product search excludes deleted and archived products", 'snapshot.Collections["products"].Where(p => p != null && !MoneyMath.B(p, "isDeleted") && !MoneyMath.B(p, "isArchived"))' in main)
check("Invoice search excludes deleted, archived and annual-closed invoices", 'MoneyMath.B(invoice, "isDeleted")' in main and 'MoneyMath.B(invoice, "isArchived")' in main and 'annualClosingId' in main)
check("Search index includes account name/phone/code", 'name, phone, code' in search)
check("Search index includes product name/code/barcode", 'name, code, barcode' in search)
check("Search index includes invoice number, notes, party and item names", 'number, Text(invoice, "id"), notes, party, itemNames' in search)
check("Arabic and Persian digits normalize to English before search", "\\u0660" in search and "\\u06F0" in search)
check("Search is debounced and filtering runs off the UI thread", 'TimeSpan.FromMilliseconds(220)' in search and 'Task.Run(() => FilterIndex(query))' in search)
check("Search result lists are bounded for low-memory devices", 'result.Accounts <= 15' in search and 'result.Products <= 30' in search and 'result.Invoices <= 15' in search)
check("Product search results do not expose purchase costs", 'purchasePrice' not in search and 'avgCost' not in search and 'lastPurchasePrice' not in search)
check("Account result preserves statement-detail permission restriction", 'HasPermission("view_statements")' in main and 'SetSearchText((string)hit.Record["name"]' in main)
check("Account selection opens detail only through existing guarded method", 'OpenAccountDetail(hit.Record)' in main)
check("Product result navigates to existing product list and search", 'Navigate("products")' in main and 'productPage.SetSearchText' in main)
check("Invoice result opens editor only when existing edit guard allows it", 'if (CanEditInvoiceRecord(invoice))' in main and 'new InvoiceEditorWindow(_workspace, kind, invoice' in main)
check("Read-only invoice result routes to permitted existing invoice list", 'Navigate(target)' in main and 'txtSearch.Text = First(invoice, "number", "id")' in main)
check("Accounts screen can accept the chosen search term", 'public void SetSearchText(string value)' in accounts and 'AccountSearchRequested?.Invoke(txtAccountSearch.Text)' in accounts)
check("Account search navigation forces the all-accounts list instead of category tiles", 'SetSelectedCategory("all", "جميع الحسابات", false, true)' in accounts)
check("Typing invalidates pending asynchronous results before the debounce tick", '_searchVersion++;' in search[search.find('private void Query_TextChanged'):search.find('private void Window_PreviewKeyDown')])
check("Composite product results show available component quantity using the existing engine", 'CompositeProductEngine.AvailableQuantity(product, products, "ALL")' in search and 'المتاح من مكونات الصنف:' in search)

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
raise SystemExit(1 if FAIL else 0)
