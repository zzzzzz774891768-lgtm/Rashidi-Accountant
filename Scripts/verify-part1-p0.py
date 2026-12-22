#!/usr/bin/env python3
"""Focused static + SQLite regression checks for the four P0 repairs.

This is not a C# compiler or a WPF/Firebase integration test. It verifies the
source invariants and exercises the SQLite ordering/rollback rules in isolation.
"""
from pathlib import Path
import sqlite3

ROOT = Path(__file__).resolve().parents[1]


def read(rel: str) -> str:
    return (ROOT / rel).read_text(encoding="utf-8-sig")


def check(condition: bool, message: str) -> None:
    if not condition:
        raise SystemExit("FAIL: " + message)
    print("PASS: " + message)


# P0-1: Never access WPF controls from the background Task.Run delegate.
party = read("Views/PartyVoucherWindow.xaml.cs")
check("var selectedDateText = dpDate.SelectedDate.Value.ToString" in party,
      "party voucher captures the selected date on the UI thread")
check("var notesText = (txtNotes.Text ?? String.Empty).Trim();" in party,
      "party voucher captures the notes text on the UI thread")
task_start = party.index("var tx = await System.Threading.Tasks.Task.Run")
task_end = party.index("if (_existingTransaction != null)", task_start)
task_body = party[task_start:task_end]
check("dpDate.SelectedDate" not in task_body and "txtNotes.Text" not in task_body,
      "party voucher background delegate contains no WPF control reads")

# P0-2: Hard deleting an archived invoice must not run stock reversal again.
workspace = read("Services/AccountingWorkspaceService.cs")
method_start = workspace.index("private void HardDeleteArchivedEntityCore")
method_end = workspace.index("public void DeleteDailyJournalEntry", method_start)
hard_delete = workspace[method_start:method_end]
for required in (
    "if (!canManageTrashArchive)",
    "if (!canManageEntity && !isOwner)",
    '!MoneyMath.B(invoice, "isArchived")',
    'id.StartsWith("INV-PRG-DAILY-", StringComparison.Ordinal)',
    '!String.IsNullOrWhiteSpace((string)invoice["paymentTxId"])',
    'EnsureMutationDateAllowed(invoiceDate, "الحذف النهائي للفاتورة", storeSnapshot)',
    "closings.Any(",
    'LocalMutation.Delete("invoices", id)',
    'LocalMutation.Delete("transactions", linkedTransactionId)',
    'LocalMutation.Delete("stockMovements", movementId)',
    "BuildDailyClosingRefreshMutationsAfterBatch(invoiceDate, mutations, now, archiveSnapshot, storeSnapshot)",
):
    check(required in hard_delete, "archived invoice hard-delete invariant: " + required)
check("InvoicePostingEngine.BuildDelete(invoiceForDelete" not in hard_delete and
      'invoiceForDelete["isArchived"] = false' not in hard_delete,
      "archived invoice hard delete does not re-run stock/cost reversal")

# P0-3: Only the oldest outstanding operation for each entity can be selected.
local_store = read("Infrastructure/LocalStore.cs")
get_pending_start = local_store.index("public List<PendingOperation> GetPending(int maxCount)")
get_pending_end = local_store.index("public List<PendingOperation> GetAllUnquarantinedPending()", get_pending_start)
get_pending = local_store[get_pending_start:get_pending_end]
check("AND NOT EXISTS (SELECT 1 FROM sync_outbox earlier " in get_pending and
      "earlier.collection = sync_outbox.collection" in get_pending and
      "earlier.node_id = sync_outbox.node_id" in get_pending and
      "earlier.seq < sync_outbox.seq" in get_pending,
      "GetPending enforces per-entity FIFO head-of-line blocking")

# Execute the exact query shape against SQLite with delayed seq=1 / due seq=2.
db = sqlite3.connect(":memory:")
db.execute("CREATE TABLE sync_outbox(seq INTEGER PRIMARY KEY, collection TEXT, node_id TEXT, operation TEXT, raw_json TEXT, created_at INTEGER, room_wipe_epoch INTEGER, retry_count INTEGER, last_error TEXT, next_retry_at INTEGER)")
db.execute("CREATE TABLE sync_quarantine(orig_seq INTEGER, collection TEXT, node_id TEXT)")
db.execute("CREATE TABLE cloud_nodes(collection TEXT, node_id TEXT, raw_json TEXT, updated_at INTEGER, PRIMARY KEY(collection,node_id))")
now = 1_800_000_000_000
db.executemany("INSERT INTO sync_outbox VALUES(?,?,?,?,?,?,?,?,?,?)", [
    (1, "accounts", "A1", "UPSERT", '{"balance":100}', 1, 0, 1, "temporary", now + 60_000),
    (2, "accounts", "A1", "UPSERT", '{"balance":200}', 2, 0, 0, "", None),
    (3, "products", "P1", "UPSERT", "{}", 3, 0, 0, "", None),
])
db.commit()
query = (
    "SELECT seq,collection,node_id,operation,raw_json,created_at,room_wipe_epoch,retry_count,last_error "
    "FROM sync_outbox WHERE (next_retry_at IS NULL OR next_retry_at <= ?) "
    "AND NOT EXISTS (SELECT 1 FROM sync_outbox earlier "
    "WHERE earlier.collection = sync_outbox.collection "
    "AND earlier.node_id = sync_outbox.node_id "
    "AND earlier.seq < sync_outbox.seq) ORDER BY seq LIMIT ?"
)
check([r[0] for r in db.execute(query, (now, 300))] == [3],
      "delayed older operation blocks later operation for the same entity")
db.execute("UPDATE sync_outbox SET next_retry_at=? WHERE seq=1", (now,))
db.commit()
check([r[0] for r in db.execute(query, (now, 300))] == [1, 3],
      "once due, older operation is selected before its successor")
db.execute("DELETE FROM sync_outbox WHERE seq=1")
db.commit()
check([r[0] for r in db.execute(query, (now, 300))] == [2, 3],
      "successor becomes eligible only after predecessor is removed")

# P0-4: rejected local writes remain in the local cache and cannot be overwritten
# or pruned by a partial/older remote pull while their quarantine record exists.
quarantine_start = local_store.index("public void MovePendingToQuarantine")
quarantine_end = local_store.index("public int GetQuarantinedCount()", quarantine_start)
quarantine = local_store[quarantine_start:quarantine_end]
check('INSERT INTO sync_quarantine(orig_seq,collection,node_id,operation,raw_json,created_at,quarantined_at,retry_count,last_error,room_wipe_epoch)' in quarantine and '"@we", item.RoomWipeEpoch' in quarantine,
      "failed write is retained with its original room wipe epoch in the quarantine ledger")
check("DELETE FROM sync_outbox WHERE seq=@s" in quarantine and
      "DELETE FROM cloud_nodes" not in quarantine and "UPDATE cloud_nodes SET updated_at=0" not in quarantine,
      "quarantine removes retryable outbox entry but never deletes/invalidates committed local cache")
apply_start = local_store.index("public void ApplyRemoteNodes")
apply_end = local_store.index("public void ApplyRemoteTombstones", apply_start)
apply_remote = local_store[apply_start:apply_end]
check('quarantined.CommandText = "SELECT COUNT(*) FROM sync_quarantine WHERE collection=@c AND node_id=@i AND room_wipe_epoch=@e"' in apply_remote and
      'quarantined.Parameters.AddWithValue("@e", currentEpoch)' in apply_remote and
      "if (Convert.ToInt32(quarantined.ExecuteScalar()) > 0) continue;" in apply_remote,
      "remote snapshot cannot overwrite an entity with unresolved quarantine in the current room epoch")
check("NOT EXISTS (SELECT 1 FROM sync_quarantine q WHERE q.collection=cloud_nodes.collection AND q.node_id=cloud_nodes.node_id AND q.room_wipe_epoch=@e)" in apply_remote,
      "remote prune cannot delete locally quarantined records")

# Isolate the SQLite preservation behavior represented by LocalStore.
db.execute("INSERT INTO sync_outbox VALUES(10,'invoices','INV-1','UPSERT','{}',1,0,5,'bad',NULL)")
db.execute("INSERT INTO cloud_nodes VALUES('invoices','INV-1','{\"updatedAt\":9999999999999}',9999999999999)")
db.commit()
db.execute("BEGIN")
db.execute("INSERT INTO sync_quarantine VALUES(10,'invoices','INV-1')")
db.execute("DELETE FROM sync_outbox WHERE seq=10")
db.commit()
check(db.execute("SELECT updated_at FROM cloud_nodes WHERE collection='invoices' AND node_id='INV-1'").fetchone()[0] == 9999999999999,
      "quarantining the failed write preserves its committed local record")

incoming_updated_at = 1000
remote = ("invoices", "INV-1", '{"updatedAt":1000}', incoming_updated_at)
quarantined = db.execute("SELECT COUNT(*) FROM sync_quarantine WHERE collection=? AND node_id=?", remote[:2]).fetchone()[0]
if quarantined == 0:
    db.execute("INSERT OR REPLACE INTO cloud_nodes VALUES(?,?,?,?)", remote)
check(db.execute("SELECT updated_at FROM cloud_nodes WHERE collection='invoices' AND node_id='INV-1'").fetchone()[0] == 9999999999999,
      "older trusted cloud snapshot cannot overwrite the local quarantined value")
can_prune = db.execute("SELECT COUNT(*) FROM sync_quarantine WHERE collection='invoices' AND node_id='INV-1'").fetchone()[0] == 0
if can_prune:
    db.execute("DELETE FROM cloud_nodes WHERE collection='invoices' AND node_id='INV-1'")
check(db.execute("SELECT COUNT(*) FROM cloud_nodes WHERE collection='invoices' AND node_id='INV-1'").fetchone()[0] == 1,
      "partial remote collection does not prune quarantined local record")

print("RESULT: PART-1 P0 REGRESSION CHECKS PASSED.")
print("LIMITATION: SQLite logic is simulated and C# source is statically checked; this script does not compile WPF or contact Firebase.")
