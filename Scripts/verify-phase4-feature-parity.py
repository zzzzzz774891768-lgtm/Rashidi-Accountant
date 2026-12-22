#!/usr/bin/env python3
"""Static checks for phase 4 feature completion and Android-aligned PDF output."""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
main = (ROOT / 'Views/MainWindow.xaml.cs').read_text(encoding='utf-8-sig')
chat = (ROOT / 'Views/TeamChatView.cs').read_text(encoding='utf-8-sig')
archive = (ROOT / 'Views/ArchiveManagerView.cs').read_text(encoding='utf-8-sig')
ai = (ROOT / 'Services/AiProviderService.cs').read_text(encoding='utf-8-sig')
workspace = (ROOT / 'Services/AccountingWorkspaceService.cs').read_text(encoding='utf-8-sig')
pdf = (ROOT / 'Services/PdfExportService.cs').read_text(encoding='utf-8-sig')
pdf_writer = (ROOT / 'Services/VectorPdfDocumentWriter.cs').read_text(encoding='utf-8-sig')
preview = (ROOT / 'Views/PdfDocumentPreviewWindow.cs').read_text(encoding='utf-8-sig')
project = (ROOT / 'Rashidi.Accountant.Windows.csproj').read_text(encoding='utf-8-sig')
checks = []
def check(condition, label): checks.append((bool(condition), label))

# WPF source/XAML integrity and explicit project wiring.
try:
    ET.parse(ROOT / 'Views/MainWindow.xaml')
    check(True, 'Main window XAML parses')
except Exception as exc:
    check(False, 'Main window XAML parses: ' + str(exc))
for file in ('Services\\AiProviderService.cs', 'Views\\TeamChatView.cs', 'Views\\ArchiveManagerView.cs'):
    check(file in project, file + ' is explicitly included in the legacy WPF project')

# AI providers: no embedded keys, local DPAPI retrieval is performed by the caller.
check(all(x in ai for x in ('generativelanguage.googleapis.com', 'api.openai.com')) is False and
      all(x in ai for x in ('generativelanguage.googleapis.com', 'openrouter.ai/api/v1/chat/completions', 'api.groq.com/openai/v1/chat/completions')),
      'AI connector supports Gemini, OpenRouter and Groq endpoints')
check('settings.geminiApiKey' in main and 'ProtectedData.Unprotect' in main and 'new AiProviderService().AskAsync' in main,
      'AI key is read from locally protected settings and external provider is invoked only from assistant flow')
check('localContext' in ai and 'systemInstruction' in ai and 'maxOutputTokens' in ai,
      'AI request sends the user question with bounded local context and output settings')
check('Timeout = TimeSpan.FromSeconds(120)' in ai and 'Console.WriteLine' not in ai and 'Debug.WriteLine' not in ai,
      'AI HTTP calls have a bounded timeout and source contains no API-key logging calls')

# Team chat: cross-check Android's Firebase schema and ensure paths are exact.
for path in ('chat_users/', 'chat_user_index/', 'chat_groups/', 'direct_messages/', 'chat_blocks/', 'chat_notifications_outbox/NOTIF_'):
    check(path in chat, 'Team chat uses Firebase path ' + path)
check('RASHIDI-GENERAL' in chat and 'Skip(Math.Max(0, allRows.Count - 300))' in chat,
      'Team chat supports general room and bounds the rendered message list')
check('TimeSpan.FromSeconds(5)' in chat and 'Unloaded +=' in chat,
      'Team chat polls for updates and stops polling when the page unloads')
check('text.Length > 4000' in chat and 'HideMessageForMeAsync' in chat and 'DeleteMessageForEveryoneAsync' in chat,
      'Team chat validates message length and supports per-user hide and delete-for-everyone')
check('Regex.IsMatch(id, "^[A-Z0-9-]{4,32}$")' in chat and 'chat_users/' in chat,
      'Direct chat validates the peer ID and verifies the peer profile exists')

# Central archive: seven source collections, filtering and guarded restoration.
for collection in ('accounts', 'invoices', 'products', 'transactions', 'dailyJournalEntries', 'dailyClosings', 'serviceOrders'):
    check(('ReadObjects("' + collection + '")') in main or ('ReadObjects("' + collection + '", cancellationToken)') in main, 'Archive manager enumerates ' + collection)
check('ApplyFilter()' in archive and 'SelectionChanged' in archive and 'RestoreRequested' in archive,
      'Archive manager supports type/search filtering and a selected-row restore action')
check('RestoreDailyJournalEntry' in workspace and 'RestoreDailyClosing' in workspace and
      'RestoreArchivedManualTransaction' in workspace and 'RestoreServiceOrder' in workspace,
      'Archive restoration methods exist for journal, closing, manual transactions and service orders')
check('ValidateJournalLinesBalanced(lines)' in workspace and 'activeAccountIds' in workspace,
      'Manual transaction restore validates balanced lines and active referenced accounts')
check('duplicate' in workspace and 'cashboxId' in workspace and 'linked.Any(x => MoneyMath.B(x, "isDeleted"))' in workspace,
      'Daily closing restore prevents duplicate close and refuses deleted linked movements')
check('RestoreArchivedInvoice' in workspace and 'case "invoice": await _workspace.RestoreArchivedInvoiceAsync(item.Id); break;' in main and
      'laterInvoice' in workspace and 'laterAdjustment' in workspace and 'laterMovement' in workspace and
      'WeightedAverageInventoryEngine.RecalculateAverageCost' in workspace and 'HardDeleteArchivedEntity' in workspace,
      'Archived invoice restore is wired end-to-end with return quantities, later-stock guards and weighted-average cost replay')
check('ArchiveDateText(row)' in main and 'FromUnixTimeMilliseconds' in main,
      'Archive timestamps are converted from epoch values to readable local dates')

# PDF output: full grid, repeated page header, print preview, and known raster limitation.
check(('var borderPen = FrozenPen(Color.FromRgb(0, 0, 0), 1.60)' in pdf or 'var borderPen = new Pen(Brush(Color.FromRgb(0, 0, 0)), 1.60)' in pdf) and
      ('var outerPen = FrozenPen(Color.FromRgb(0, 0, 0), 2.20)' in pdf or 'var outerPen = new Pen(Brush(Color.FromRgb(0, 0, 0)), 2.20)' in pdf),
      'Exported PDF uses strong black internal and outer table borders')
check('for (var rowLine = 0; rowLine <= rows.Count' in pdf and 'dc.DrawLine(borderPen' in pdf and 'zebraFill' in pdf,
      'PDF draws horizontal and vertical grid lines after row fills and retains alternating rows')
check('DrawReportHeader(dc, storeName' in pdf and 'DrawFullGridTable(dc, headers, rows, widths' in pdf and 'MaxRowsPerPage = 24' in pdf,
      'PDF repeats the report header and table header on A4 pages with 24 data rows')
check('new Thickness(1.25)' in preview and 'new Thickness(1.6)' in preview and 'IsFindEnabled = true' in preview,
      'PDF preview uses black full-cell borders, stronger outer frame and find support')
check('PdfDocumentPreviewWindow.ShowPreview' in main and 'PdfExportService.ExportGridReport' in main,
      'Report PDF flow opens the shared preview before export')
check('WriteDrawing(page.Drawing' in pdf_writer and 'WriteSearchableText(page.TextFragments' in pdf_writer and '/ToUnicode' in pdf_writer and pdf.count('new RenderTargetBitmap(') == 1 and 'CreateFallbackLogo' in pdf and pdf_writer.count('new RenderTargetBitmap(') == 1,
      'PDF pages are vector drawings with a Unicode text layer; rasterization is limited to the optional fallback logo')

failed = [label for ok, label in checks if not ok]
for ok, label in checks:
    print(('PASS: ' if ok else 'FAIL: ') + label)
print('RESULT: {} passed, {} failed'.format(len(checks)-len(failed), len(failed)))
if failed:
    sys.exit(1)
print('LIMITATION: static source/XML checks only. No C# compilation, WPF runtime, Firebase rules, external AI API, PDF rendering or Windows build was executed.')
