#!/usr/bin/env python3
"""Stage 20 regression checks for Android-parity account statements and readable PDFs."""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
account = (ROOT / "Views/AccountDetailWindow.xaml.cs").read_text(encoding="utf-8-sig")
pdf = (ROOT / "Services/PdfExportService.cs").read_text(encoding="utf-8-sig")
preview = (ROOT / "Views/PdfDocumentPreviewWindow.cs").read_text(encoding="utf-8-sig")
engines = (ROOT / "Domain/AccountingEngines.cs").read_text(encoding="utf-8-sig")
workflow = (ROOT / ".github/workflows/build-windows.yml").read_text(encoding="utf-8-sig")
project = (ROOT / "Rashidi.Accountant.Windows.csproj").read_text(encoding="utf-8-sig")
passed = 0
failed = 0

def check(name, condition):
    global passed, failed
    if condition:
        passed += 1
        print("PASS: " + name)
    else:
        failed += 1
        print("FAIL: " + name)

# Source of truth: Android orders by normalized date, raw time, then timestamp.
order = re.search(r"\.OrderBy\(TransactionSortKey\)(.*?)\.ToList\(\);", account, re.S)
check("Ledger sorts by normalized date, then raw time, then stored timestamp",
      order is not None and ".ThenBy(TransactionTimeSortKey, StringComparer.Ordinal)" in order.group(1)
      and ".ThenBy(TransactionTimestampSortKey)" in order.group(1))
check("Sort key uses normalized ISO date only (never raw timestamp/millisecond mixing)",
      "ServiceDailyInvoiceEngine.NormalizeDate(dateText)" in account
      and 'DateTime.TryParseExact(normalizedDate, "yyyy-MM-dd"' in account
      and "date.Date.Ticks : DateTime.MinValue.Ticks" in account)
check("Time tie-breaker preserves the Android raw time string", "return tx == null || tx[\"time\"] == null ? String.Empty : tx[\"time\"].ToString();" in account)
check("Timestamp is only the third tie-breaker and is not rescaled", "return tx == null || tx[\"timestamp\"] == null ? 0L : (long)MoneyMath.Safe(tx[\"timestamp\"]);" in account)

# Ledger math and opening entry behaviour.
check("Explicit opening transaction seeds the account ledger at zero before sorted rows",
      "var explicitOpening = transactions.Any(tx => IsOpeningForAccount(tx, id));" in account
      and "var running = explicitOpening ? 0d : MoneyMath.D(accountSnapshot, \"openingBalance\");" in account)
check("Account line deltas use the complete transaction context and custom debit-party categories",
      "IsInvertedDebitPartyTransactionForSnapshot(tx, accountsById, storeSnapshot)" in account
      and "IsDebitPartyAccountForSnapshot(accountSnapshot, storeSnapshot)" in account
      and "ComputeSignedLineDelta(" in account and "store[\"customAccountCategories\"]" in account)
check("Ledger balances and totals use decimal-backed addition like Android MoneyMath.add",
      "public static double Add(double left, double right)" in engines
      and "MoneyMath.Add(running, delta)" in account
      and "MoneyMath.Add(lahuTotal, lahuVal)" in account
      and "MoneyMath.Add(alayhTotal, alayhVal)" in account)
check("Period closing balance is computed independently of visible/search-filtered rows",
      "PeriodClosingBalance = running" in account and "var endingBalance = result.PeriodClosingBalance;" in account)
check("Carried-forward opening row is inserted before real movements and included in totals once",
      account.index('resultRows.Add(new LedgerRow\n                {\n                    Id = "__opening__"') < account.index("resultRows.AddRange(visibleRows);")
      and "MoneyMath.Add(lahuTotal, openingLahu)" in account
      and "MoneyMath.Add(alayhTotal, openingAlayh)" in account)

# One immutable dataset for preview and exported PDF, with phone-style formatting.
check("PDF omits only Windows UI previous-balance row, preserving real opening entry",
      'row.Id != "__previous__"' in account and 'row.Id != "__opening__"' not in account)
check("PDF dates are normalized to date-only ISO values",
      "Date = StatementDisplayDate(row.Date)" in account
      and 'clean.Substring(0, 10)' in account)
check("Amounts use store-configured decimal precision and configured currency suffix",
      'MoneyMath.D(store, "decimals")' in account
      and 'ToString("N" + decimals.ToString(CultureInfo.InvariantCulture)' in account
      and 'amount + " " + (String.IsNullOrWhiteSpace(currency) ? "ر.ي" : currency.Trim())' in account)
check("Statement columns match Android bank/wallet vs party headers",
      'isBankWallet ? "لـه (-)" : "لـه (+)"' in account
      and 'isBankWallet ? "عليـه (+)" : "عليـه (-)"' in account)
check("Account statement keeps Android page conventions in exported PDF",
      'safeTitle.StartsWith("كشف حساب:", StringComparison.Ordinal)' in pdf
      and "DrawStatementContinuation(dc, pageNumber + 1, pageCount)" in pdf
      and "if (pageNumber < pageCount)" in pdf
      and "if (isAccountStatement)" in pdf
      and '"— يتبع في الصفحة رقم —"' in pdf)
check("Account statement uses its Android date label and suppresses generic footer",
      '(isAccountStatement ? "التاريخ: " : "تاريخ الإصدار: ")' in pdf
      and "DrawFooter(dc, userName, pageNumber, pageCount, totalRows, generatedAt)" in pdf
      and "else\n                    {\n                        DrawFooter" in pdf)
check("Account statement final page has Android seal and accountant signature labels",
      '"الختم والاعتماد: ............................"' in pdf
      and '"توقيع المحاسب / الإدارة: ............................"' in pdf
      and "DrawSignaturePanel(dc, summaryY + summaryHeight + 5.0, isAccountStatement)" in pdf)
check("Preview applies the same statement-only date, continuation and signature conventions",
      "var isAccountStatement = safeTitle.StartsWith(\"كشف حساب:\", StringComparison.Ordinal);" in preview
      and "var pageNote = isAccountStatement ? continuation" in preview
      and "if (!isAccountStatement)" in preview
      and "AddSummaryAndSignatures(document, finalSummary, showSignatures, contentWidth, isAccountStatement)" in preview
      and '"توقيع المحاسب / الإدارة: ............................"' in preview
      and '"الختم والاعتماد: ............................"' in preview)
check("Statement footer includes opening balance, Lahu/Alayh totals and final balance status",
      "رصيد بداية النطاق:" in account and "إجمالي له:" in account
      and "إجمالي عليه:" in account and "FormatRemainingBalanceForStatement" in account)
check("Same exact rows, headers and summary feed preview and export",
      "PdfDocumentPreviewWindow.ShowPreview" in account
      and "previewRows" in account and "PdfExportService.ExportAccountStatement" in account
      and "periodText, statementSummary, currency, userName, pdfRows, store" in account)
check("The Android-aligned statement exporter still uses the shared common report engine",
      "public static void ExportAccountStatement" in pdf
      and "ExportGridReport(filePath" in pdf)

# Preview logo fallback and global report legibility.
check("Preview logo follows saved logo, bundled brand image, then visible fallback chain",
      "ResolveLogoForPreview" in pdf and "LoadBundledLogo()" in pdf
      and "CreateFallbackLogo()" in pdf)
check("Every preview page uses the exporter's logo resolver rather than data-URL-only decoding",
      "PdfExportService.ResolveLogoForPreview(storeSettings)" in preview)
check("Bundled Rashidi logo is included as a WPF resource",
      "Assets\\rashidi_logo.png" in project and (ROOT / "Assets/rashidi_logo.png").is_file())
check("Shared PDF renderer uses larger body/header type for all report families",
      "count >= 13 ? 10.5 : count >= 9 ? 11.6 : 13.0" in pdf
      and "count >= 13 ? 10.8 : count >= 9 ? 11.8 : 13.5" in pdf)
check("Preview typography matches the shared renderer and does not exceed fixed table row height",
      "count >= 13 ? 10.5 : count >= 9 ? 11.6 : 13.0" in preview
      and "count >= 13 ? 10.8 : count >= 9 ? 11.8 : 13.5" in preview
      and "var textHeight = header ? 28.3 : 27.2" in preview
      and "LineHeight = fontSize + 0.5" in preview
      and "Height = textHeight" in preview and "MaxHeight = textHeight" in preview)

# CI must run this check before NuGet restore and compilation.
known_start = workflow.find("'verify-stage20-statement-pdf-parity.py'")
restore = workflow.find("- name: Restore NuGet packages")
check("Stage 20 statement-PDF regression verifier is mandatory in the pre-build CI sweep",
      known_start >= 0 and restore >= 0 and known_start < restore)
try:
    ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj")
    check("Legacy .NET Framework project remains valid XML", True)
except Exception:
    check("Legacy .NET Framework project remains valid XML", False)

print("RESULT: %d passed, %d failed" % (passed, failed))
print("LIMITATION: static checks only; Windows MSBuild/WPF runtime and live PDF raster comparison must run in Windows CI.")
raise SystemExit(1 if failed else 0)
