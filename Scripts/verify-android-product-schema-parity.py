#!/usr/bin/env python3
"""Cross-check Android Product schema persistence against the Windows Product payload contract."""
from pathlib import Path
import os
import sqlite3
import sys

ROOT = Path(__file__).resolve().parents[1]
errors = []

def require(condition, message):
    if not condition:
        errors.append(message)

def find_android_root():
    candidates = []
    env_path = os.environ.get("RASHIDI_ANDROID_SOURCE", "").strip()
    if env_path:
        candidates.append(Path(env_path))
    candidates.extend([
        ROOT.parent / "android",
        ROOT.parent.parent / "android",
    ])
    for cand in candidates:
        if cand.is_dir() and (cand / "app/build.gradle.kts").is_file():
            return cand
    return None

windows_service = (ROOT / "Services/AccountingWorkspaceService.cs").read_text(encoding="utf-8-sig")
patch_file = ROOT / "Docs/ANDROID_PRODUCT_WHOLESALEPRICE_COMPATIBILITY.patch"
require(patch_file.is_file(), "Future v55 compatibility patch document must exist: Docs/ANDROID_PRODUCT_WHOLESALEPRICE_COMPATIBILITY.patch")

ANDROID = find_android_root()
if ANDROID is None:
    print("FAIL: Android 1.3.80 paired source not found. Set RASHIDI_ANDROID_SOURCE or place it at ../android. Silent SKIP is disabled.")
    sys.exit(1)

try:
    model = (ANDROID / "app/src/main/java/com/rashidi/accountant/data/models/AllModels.kt").read_text(encoding="utf-8-sig")
    room = (ANDROID / "app/src/main/java/com/rashidi/accountant/data/local/RoomDatabaseAndPrefs.kt").read_text(encoding="utf-8-sig")
    migrations = (ANDROID / "app/build.gradle.kts").read_text(encoding="utf-8-sig")
except Exception as exc:
    print(f"FAIL: unable to read paired Android source at {ANDROID}: {exc}")
    sys.exit(1)

require('versionCode = 80' in migrations and 'versionName = "1.3.80"' in migrations, "Android reference must remain version 1.3.80")

has_v55 = "version = 55" in room and "MIGRATION_54_55" in room
if has_v55:
    require("wholesalePrice: Double = 0.0" in model, "Android v55 Product model must declare backward-compatible wholesalePrice")
    require('ColumnInfo(defaultValue = "0.0") val wholesalePrice' in model, "Android v55 Room column must have a non-null zero default")
    require('addColumnIfMissing(db, "products", "wholesalePrice"' in room, "Android v55 migration must add wholesalePrice idempotently")
    mode = "v55 applied"
else:
    require("version = 54" in room, "Android 1.3.80 Room schema version must be 54 (or 55 with MIGRATION_54_55)")
    patch_text = patch_file.read_text(encoding="utf-8-sig")
    require("MIGRATION_54_55" in patch_text and "wholesalePrice" in patch_text, "wholesalePrice must be documented as future v55 extension in ANDROID_PRODUCT_WHOLESALEPRICE_COMPATIBILITY.patch")
    mode = "v54 baseline (wholesalePrice documented as future additive v55 extension)"

require('"wholesalePrice"' in windows_service and 'CopyProductMetadata' in windows_service, "Windows must retain wholesalePrice in product metadata")

# Exercise the exact additive SQLite migration shape against a legacy v54 table.
try:
    db = sqlite3.connect(":memory:")
    db.execute("CREATE TABLE products (id TEXT NOT NULL PRIMARY KEY, code TEXT NOT NULL, updatedAt INTEGER NOT NULL)")
    db.execute("INSERT INTO products(id, code, updatedAt) VALUES (?, ?, ?)", ("legacy-1", "A-100", 42))
    columns = {row[1] for row in db.execute("PRAGMA table_info(products)")}
    if "wholesalePrice" not in columns:
        db.execute("ALTER TABLE products ADD COLUMN wholesalePrice REAL NOT NULL DEFAULT 0.0")
    row = db.execute("SELECT code, updatedAt, wholesalePrice FROM products WHERE id=?", ("legacy-1",)).fetchone()
    require(row == ("A-100", 42, 0.0), "SQLite additive migration must preserve legacy rows and supply zero wholesalePrice")
    db.execute("UPDATE products SET wholesalePrice=? WHERE id=?", (123.45, "legacy-1"))
    require(db.execute("SELECT wholesalePrice FROM products WHERE id=?", ("legacy-1",)).fetchone()[0] == 123.45, "SQLite must persist the new wholesalePrice value")
    db.close()
except Exception as exc:
    errors.append(f"SQLite migration behavior test failed: {exc}")

if errors:
    for error in errors:
        print("FAIL:", error)
    sys.exit(1)
print(f"PASS: Android 1.3.80 ({mode}) matches Windows wholesalePrice payload contract; additive SQLite migration preserved legacy rows.")
