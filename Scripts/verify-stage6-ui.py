#!/usr/bin/env python3
"""Static acceptance checks for stage 6 UI polish, account navigation and product deletion.
This is source/XML QA only; it is not a C# compiler or a WPF runtime test.
"""
from pathlib import Path
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
NS = {"x": "http://schemas.microsoft.com/winfx/2006/xaml"}

def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8-sig", errors="replace")

def require(condition: bool, message: str) -> None:
    if not condition:
        raise SystemExit("FAIL: " + message)
    print("PASS: " + message)

# Every XAML file is well-formed XML and project style resources are defined.
for relative in ["App.xaml", "Views/MainWindow.xaml", "Views/Pages/AccountsView.xaml", "Views/Pages/ProductsView.xaml"]:
    ET.parse(ROOT / relative)
    print("PASS: XAML parses: " + relative)
app = read("App.xaml")
for token in [
    '<Style TargetType="Button" BasedOn="{StaticResource AppButtonStyle}"',
    '<Style TargetType="TextBox" BasedOn="{StaticResource AppTextBoxStyle}"',
    '<Style TargetType="ComboBox" BasedOn="{StaticResource AppComboBoxStyle}"',
    '<Style TargetType="DataGridCell" BasedOn="{StaticResource AppDataGridCellStyle}"',
    '<Style TargetType="DataGridColumnHeader" BasedOn="{StaticResource AppDataGridHeaderStyle}"',
]:
    require(token in app, "Global design system contains " + token)
require("BasedOn=\"{StaticResource {x:Type Button}}\"" not in read("Views/Pages/AccountsView.xaml"),
        "AccountsView does not self-reference its implicit Button style")
require("BasedOn=\"{StaticResource {x:Type Button}}\"" not in read("Views/Pages/ProductsView.xaml"),
        "ProductsView inherits the shared polished application button template")

# Account rows have three intentional routes into the statement: row action, Enter, and double-click.
accounts_xaml = read("Views/Pages/AccountsView.xaml")
accounts_cs = read("Views/Pages/AccountsView.xaml.cs")
main_cs = read("Views/MainWindow.xaml.cs")
require('Click="OpenRow_Click"' in accounts_xaml and 'x:Name="btnOpenAccount"' in accounts_xaml,
        "Each account row and selected-account toolbar expose an explicit open-statement action")
require('PreviewMouseLeftButtonUp="GridRecords_PreviewMouseLeftButtonUp"' in accounts_xaml and "FindVisualParent<DataGridRow>(source)" in accounts_cs and "AccountOpenRequested?.Invoke(account)" in accounts_cs,
        "A single click on any account row opens its statement, while row buttons are excluded from duplicate invocation")
require('PreviewKeyDown="GridRecords_PreviewKeyDown"' in accounts_xaml and "GridRecords_PreviewKeyDown" in accounts_cs,
        "Enter key opens the selected account statement")
require("AccountOpenRequested" in accounts_cs and "OpenRow_Click" in accounts_cs and "OpenSelected_Click" in accounts_cs,
        "AccountsView raises a typed account-open event from both buttons")
require("accounts.AccountOpenRequested" in main_cs and "OpenAccountRow" in main_cs and "OpenAccountDetail(account)" in main_cs,
        "MainWindow routes the selected account row to AccountDetailWindow")
require('_section == "accounts"' in main_cs and "DataGrid_DoubleClick" in main_cs,
        "Double-click on an account goes to its ledger, not the generic editor")
require("PreviewMouseRightButtonDown=\"GridRecords_PreviewMouseRightButtonDown\"" in accounts_xaml and "row.IsSelected = true" in accounts_cs,
        "Right-click selects the row before displaying its account context menu")
require('x:Name="btnBackToCategories"' in accounts_xaml and "categorySection.Visibility = _listMode" in accounts_cs and "overviewCards.Visibility = _listMode" in accounts_cs,
        "Selecting an account category opens a focused account-list page with a back-to-categories action")

# Product deletion/archive is explicit, permission-gated, reversible and synchronized.
products_xaml = read("Views/Pages/ProductsView.xaml")
products_cs = read("Views/Pages/ProductsView.xaml.cs")
workspace = read("Services/AccountingWorkspaceService.cs")
require('x:Name="btnArchiveSelected"' in products_xaml and 'Click="Archive_Click"' in products_xaml and
        'x:Name="btnDeleteProduct"' in products_xaml and 'Click="Delete_Click"' in products_xaml,
        "Product page exposes separate delete and archive actions")
require("ArchiveProductRequested" in products_cs and "DeleteProductRequested" in products_cs and "RestoreProductRequested" in products_cs,
        "Product delete/archive/restore buttons raise separate real events")
require("ArchiveSelectedProductAsync()" in main_cs and 'RequireSensitiveActionPin("أرشفة الصنف")' in main_cs and
        "DeleteSelectedProductAsync()" in main_cs and 'RequireSensitiveActionPin("حذف الصنف")' in main_cs,
        "MainWindow applies separate permission/PIN checks before product delete and archive")
require("_workspace.ArchiveProductAsync(row.Id)" in main_cs and "_workspace.DeleteUnusedProductAsync(row.Id)" in main_cs and "_workspace.RestoreProductAsync(row.Id)" in main_cs,
        "Product page routes deletion, archive and restore to dedicated workspace operations")
for token in ['product["isDeleted"] = true', 'product["isArchived"] = false', 'LocalMutation.Upsert("products"']:
    require(token in workspace, "Product deletion creates a synchronized soft-delete tombstone: " + token)
require('product["isArchived"] = true' in workspace and 'product["isDeleted"] = false' in workspace,
        "Products with stock or references are archived instead of losing historical data")
require('product.Remove("deletedAt")' in workspace and 'product.Remove("archivedAt")' in workspace,
        "Restoring a product removes stale delete/archive timestamps")
require("_productsArchivedMode" in main_cs and "productInArchive" in main_cs,
        "Archive view separates active products from archived/deleted products")
require("DeleteUnusedProduct" in workspace and "referencedByInvoice" in workspace and "usedByComposite" in workspace and "hasMovements" in workspace,
        "Delete is rejected for products with stock, invoice history, movement history or composite usage")

# Single owner of the grid double-click route prevents two product editors opening at once.
require('MouseDoubleClick="Grid_MouseDoubleClick"' not in products_xaml,
        "ProductsView does not double-wire the MainWindow grid double-click event")

# Exact user-reported build fixes stay guarded in source verification and packaging paths.
ps = read("Scripts/verify-source.ps1")
workflow = read(".github/workflows/build-windows.yml")
installer = read("Installer/Rashidi-Accountant.iss")
require("$accountsXamlPath" in ps and "$accountsCodePath" in ps and "$accountsSource" in ps,
        "PowerShell verifier explicitly reads AccountsView.xaml and AccountsView.xaml.cs")
require("StockAdjustmentEngine\\.Build" in ps and "$workspaceText" in ps,
        "PowerShell verifier checks StockAdjustmentEngine.Build in AccountingWorkspaceService.cs")
require("Newtonsoft.Json.Formatting.None" in workspace,
        "AccountingWorkspaceService fully qualifies Newtonsoft.Json.Formatting.None")
require(r".\bin\Release\x86\Rashidi.Accountant.Windows.exe" in workflow and r".\bin\Release\x86\*" in workflow,
        "GitHub Actions consistently uses bin\\Release\\x86 output")
require(r"..\bin\Release\x86\*" in installer,
        "Inno Setup packages from bin\\Release\\x86 output")
require("verify-source.ps1" in workflow and "verify-source.py" in workflow and "verify-stage6-ui.py" in workflow,
        "GitHub Actions runs source and stage-6 regression checks before build")

print("RESULT: STAGE 6 STATIC UI/ACCOUNTS/PRODUCT-LIFECYCLE CHECKS PASSED.")
print("LIMITATION: These checks do not compile C#, launch WPF or validate live SQLite/Firebase behavior.")
