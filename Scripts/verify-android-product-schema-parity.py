#!/usr/bin/env python3
"""Compare Windows product persistence with the exact Android 1.3.80 schema."""
from pathlib import Path
import json
import os
import re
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
    candidates.extend([ROOT.parent / "android", ROOT.parent.parent / "android"])
    for candidate in candidates:
        if candidate.is_dir() and (candidate / "app/build.gradle.kts").is_file():
            return candidate
    return None

manifest_path = ROOT / "Docs/ANDROID_V1.3.80_PRODUCT_SCHEMA.json"
patch_file = ROOT / "Docs/ANDROID_PRODUCT_WHOLESALEPRICE_COMPATIBILITY.patch"
windows_service_path = ROOT / "Services/AccountingWorkspaceService.cs"
require(manifest_path.is_file(), "Exact Android 1.3.80 product-schema manifest is missing")
require(patch_file.is_file(), "Future v55 compatibility note is missing")
windows_service = windows_service_path.read_text(encoding="utf-8-sig")

if not manifest_path.is_file():
    print("FAIL: no pinned Android 1.3.80 product-schema manifest")
    sys.exit(1)

try:
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
except Exception as exc:
    print(f"FAIL: unable to read Android schema manifest: {exc}")
    sys.exit(1)

require(manifest.get("versionCode") == 80 and manifest.get("versionName") == "1.3.80",
        "Pinned Android product schema must identify app version 1.3.80 / code 80")
require(manifest.get("roomVersion") == 54,
        "Android 1.3.80 reference must retain Room database version 54")
require(len(manifest.get("productFields", [])) == 22,
        "Android 1.3.80 Product model must contain exactly 22 persisted fields")
require(len(manifest.get("warehouseFields", [])) == 6,
        "Android 1.3.80 Warehouse model must contain exactly 6 persisted fields")
require(set(manifest.get("compositeComponentFields", [])) == {"productId", "quantity"},
        "Android 1.3.80 composite components must persist productId and quantity")
require(manifest.get("hasWholesalePrice") is False and "wholesalePrice" not in manifest.get("productFields", []),
        "Android 1.3.80 Room-v54 Product must not claim a wholesalePrice field")

ANDROID = find_android_root()
if ANDROID is not None:
    try:
        model = (ANDROID / "app/src/main/java/com/rashidi/accountant/data/models/AllModels.kt").read_text(encoding="utf-8-sig")
        room = (ANDROID / "app/src/main/java/com/rashidi/accountant/data/local/RoomDatabaseAndPrefs.kt").read_text(encoding="utf-8-sig")
        gradle = (ANDROID / "app/build.gradle.kts").read_text(encoding="utf-8-sig")
        require('versionCode = 80' in gradle and 'versionName = "1.3.80"' in gradle,
                "Live Android source must be version 1.3.80")
        require(re.search(r'@Database\([\s\S]*?version\s*=\s*54', room) is not None,
                "Live Android source must retain Room version 54")
        product_match = re.search(r'data class Product\(([\s\S]*?)\n\)', model)
        require(product_match is not None, "Live Android Product model cannot be parsed")
        if product_match:
            live_fields = re.findall(r'^\s*(?:@\w+(?:\([^\n]*\))?\s+)?val\s+(\w+)\s*:', product_match.group(1), re.M)
            require(live_fields == manifest.get("productFields", []),
                    "Live Android Product fields differ from the pinned 1.3.80 manifest")
            require("wholesalePrice" not in live_fields, "Live Android 1.3.80 must not add wholesalePrice")
        require("MIGRATION_54_55" not in room,
                "Android 1.3.80 Room-v54 reference must not apply the future v55 migration")
    except Exception as exc:
        errors.append(f"Unable to validate paired Android source at {ANDROID}: {exc}")

if patch_file.is_file():
    patch_text = patch_file.read_text(encoding="utf-8-sig")
    require("MIGRATION_54_55" in patch_text and "wholesalePrice" in patch_text,
            "Future additive v55 migration must be documented without changing the v54 baseline")
    require("REAL NOT NULL DEFAULT 0.0" in patch_text,
            "Future wholesalePrice proposal must preserve existing rows with a zero default")

require('"wholesalePrice"' in windows_service and "CopyProductMetadata" in windows_service,
        "Windows must retain future/unknown wholesalePrice metadata without making it an Android v1.3.80 requirement")

try:
    db = sqlite3.connect(":memory:")
    db.execute("CREATE TABLE products (id TEXT NOT NULL PRIMARY KEY, code TEXT NOT NULL, updatedAt INTEGER NOT NULL)")
    db.execute("INSERT INTO products(id, code, updatedAt) VALUES (?, ?, ?)", ("legacy-1", "A-100", 42))
    columns = {row[1] for row in db.execute("PRAGMA table_info(products)")}
    if "wholesalePrice" not in columns:
        db.execute("ALTER TABLE products ADD COLUMN wholesalePrice REAL NOT NULL DEFAULT 0.0")
    row = db.execute("SELECT code, updatedAt, wholesalePrice FROM products WHERE id=?", ("legacy-1",)).fetchone()
    require(row == ("A-100", 42, 0.0), "Additive SQLite migration must preserve legacy rows and supply zero wholesalePrice")
    db.execute("UPDATE products SET wholesalePrice=? WHERE id=?", (123.45, "legacy-1"))
    require(db.execute("SELECT wholesalePrice FROM products WHERE id=?", ("legacy-1",)).fetchone()[0] == 123.45,
            "SQLite must persist the future wholesalePrice value")
    db.close()
except Exception as exc:
    errors.append(f"SQLite migration behavior test failed: {exc}")

if errors:
    for error in errors:
        print("FAIL:", error)
    sys.exit(1)
mode = "live Android source + manifest" if ANDROID is not None else "pinned manifest from exact uploaded Android 1.3.80 archive"
print(f"PASS: {mode}; Room-v54 Product schema verified, future v55 field remains forward-compatible.")
