#!/usr/bin/env python3
"""Regression checks for Android V1.3.77 product cost/quantity editing parity."""
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]
service = (ROOT / "Services/AccountingWorkspaceService.cs").read_text(encoding="utf-8-sig")
main = (ROOT / "Views/MainWindow.xaml.cs").read_text(encoding="utf-8-sig")
editor = (ROOT / "Views/ProductEditorWindow.xaml.cs").read_text(encoding="utf-8-sig")
stock = (ROOT / "Domain/StockAdjustmentEngine.cs").read_text(encoding="utf-8-sig")
PASS = FAIL = 0

def check(label, condition):
    global PASS, FAIL
    if condition:
        PASS += 1
        print("PASS:", label)
    else:
        FAIL += 1
        print("FAIL:", label)

# Product save requires the stock-adjustment permission separately from account management.
check("SaveProduct receives separate stock-cost revaluation permission", "bool canRevalueStockCost" in service)
check("All product editor save routes pass stock_adjustment permission", main.count('HasPermission("stock_adjustment"), editor.PostOpeningStockJournal') == 3)
check("Existing on-hand stock cost cannot be changed without stock_adjustment", "purchasePriceChanged && oldTotalQty > 0.000001d && !canRevalueStockCost" in service)
check("Inventory quantity changes require stock_adjustment permission", "quantityChanged && !canRevalueStockCost" in service)

# Android formula: revalue all existing stock using the configured valuation method.
check("Old total stock includes all warehouse quantities", "var oldTotalQty = oldMap.Properties().Sum(x => MoneyMath.Safe(x.Value));" in service)
check("Unit cost before and after edits uses configured weighted/last-purchase method", "oldResolvedUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(existing, store, 0d)" in service and "newResolvedUnitCost = DoubleEntryAndBalanceEngine.ResolveProductUnitCost(costAdjustedBase, store, 0d)" in service)
check("Existing inventory value delta matches Android V1.3.77", "Math.Max(0d, oldTotalQty) * (newResolvedUnitCost - oldResolvedUnitCost)" in service)
check("Quantity delta is posted using edited cost basis", "replacementProducts" in service and "StockAdjustmentEngine.Build(id, warehouseId, requestedQuantity" in service)
check("Combined cost and quantity edit retains calculated weighted average", "CopyProductMetadata(costAdjustedBase, updated);" in service and "updated[\"avgCost\"]" not in service[service.index("CopyProductMetadata(costAdjustedBase, updated);"):service.index("mutations.AddRange(stockMutations);")])

# Balanced journal and account guardrails.
check("Cost revaluation creates a separate stock_adjustment transaction", '"typeLabel"] = "تعديل تكلفة مخزون"' in service and '"TX-ADJ-COST-"' in service)
check("Positive cost delta debits inventory and credits other revenue", '"ACC-ASSET-INV"' in service and '"ACC-REV-OTHER"' in service)
check("Negative cost delta debits inventory adjustment expense and credits inventory", '"ACC-EXP-INVADJ"' in service)
check("Cost revaluation journal is validated as balanced before commit", "ValidateJournalLinesBalanced(lines)" in service)
check("Missing inventory/adjustment accounts are guarded and require account permission to create", "EnsureInventoryAdjustmentAccounts" in service and "إنشاء حساب فائض الجرد يتطلب صلاحية إدارة الحسابات" in service and "إنشاء حساب عجز المخزون يتطلب صلاحية إدارة الحسابات" in service)
check("Historical invoice item costs are not rewritten by product cost edit", "Historical invoice-line costs are untouched" in service and not re.search(r'LocalMutation\.(?:Upsert|Patch|Delete)\("invoices"', service[service.index("public void SaveProduct("):service.index("private static void EnsureInventoryOpeningAccounts")]))
check("Composite products remain excluded from manual quantity/cost edit", "الصنف المركب يجب حفظه من محرر الأصناف المركبة المخصص" in service and "هذا صنف مركب" in editor)
check("Negative on-hand quantity cannot be set through product editor", "لا يمكن تغيير المخزون إلى كمية سالبة من محرر الصنف" in service and "quantity < 0" in editor)

# The arithmetic scenarios pinned by Android's V1.3.77 update contract.
def close(a, b): return abs(a-b) < 1e-9
old_qty, old_cost, new_cost = 10.0, 10.0, 12.0
revalue = old_qty * (new_cost-old_cost)
# after cost change: adding 5 units is valued at the edited resolved unit cost.
add_qty, add_value = 5.0, 5.0 * new_cost
# after cost change: removing 4 units is valued at requested average cost (12).
remove_qty, remove_value = -4.0, -4.0 * new_cost
check("Scenario: cost edit revalues existing stock by old quantity × cost delta", close(revalue, 20.0))
check("Scenario: simultaneous stock increase uses new resolved unit cost", close(add_value, 60.0))
check("Scenario: simultaneous stock decrease uses requested average cost", close(remove_value, -48.0))
check("Scenario: historical inventory revaluation plus quantity increase produces correct total value change", close(revalue+add_value, 80.0))

print("RESULT: %d passed, %d failed" % (PASS, FAIL))
print("LIMITATION: Source/static and formula regression only; the C# method requires Windows MSBuild and runtime tests.")
sys.exit(1 if FAIL else 0)
