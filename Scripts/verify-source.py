#!/usr/bin/env python3
"""Cross-platform structural checks for the legacy explicit-file WPF project.
This is not a C# compiler and does not replace MSBuild or runtime tests.
"""
from __future__ import annotations
import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MSBUILD_NS = {"m": "http://schemas.microsoft.com/developer/msbuild/2003"}
XAML_NS = "http://schemas.microsoft.com/winfx/2006/xaml"
EVENT_ATTRS = {
    "Click", "Loaded", "Closing", "PreviewKeyDown", "SelectionChanged",
    "TextChanged", "MouseDoubleClick", "KeyDown", "PreviewKeyUp", "KeyUp",
    "Checked", "Unchecked", "LostFocus", "GotFocus", "PreviewTextInput",
    "DropDownClosed", "ContentRendered", "PasswordChanged", "ValueChanged",
}

def fail(message: str) -> None:
    print("FAIL:", message, file=sys.stderr)
    raise SystemExit(1)

def normalized(p: Path) -> str:
    return p.as_posix()

required = [
    ".github/workflows/build-windows.yml", "Rashidi.Accountant.Windows.sln",
    "Rashidi.Accountant.Windows.csproj", "App.xaml", "App.xaml.cs",
    "Views", "Domain", "Infrastructure", "Installer", "Scripts/verify-source.ps1",
]
for name in required:
    if not (ROOT / name).exists():
        fail(f"missing root item: {name}")

try:
    project = ET.parse(ROOT / "Rashidi.Accountant.Windows.csproj").getroot()
except Exception as exc:
    fail(f"invalid csproj XML: {exc}")

properties = {}
for node in project.findall(".//m:PropertyGroup", MSBUILD_NS):
    for key in ("TargetFrameworkVersion", "LangVersion", "PlatformTarget", "Prefer32Bit", "Platforms"):
        el = node.find("m:" + key, MSBUILD_NS)
        if el is not None and el.text:
            properties[key] = el.text.strip()
expected = {"TargetFrameworkVersion": "v4.8", "LangVersion": "7.3", "PlatformTarget": "x86", "Prefer32Bit": "false", "Platforms": "x86"}
for key, value in expected.items():
    if properties.get(key) != value:
        fail(f"{key} must be {value!r}, found {properties.get(key)!r}")

registered = {"Compile": set(), "Page": set(), "ApplicationDefinition": set()}
for kind in registered:
    for node in project.findall(".//m:" + kind, MSBUILD_NS):
        include = node.attrib.get("Include", "").replace("\\", "/")
        if include:
            registered[kind].add(include)
actual_cs = {normalized(p.relative_to(ROOT)) for p in ROOT.rglob("*.cs") if not set(p.parts) & {"bin", "obj", "packages", "artifacts", ".git"}}
actual_xaml = {normalized(p.relative_to(ROOT)) for p in ROOT.rglob("*.xaml") if not set(p.parts) & {"bin", "obj", "packages", "artifacts", ".git"}}
if actual_cs != registered["Compile"]:
    fail(f"csproj Compile mismatch; missing={sorted(actual_cs-registered['Compile'])}, stale={sorted(registered['Compile']-actual_cs)}")
if (actual_xaml - {"App.xaml"}) != registered["Page"]:
    fail(f"csproj Page mismatch; missing={sorted((actual_xaml-{ 'App.xaml'})-registered['Page'])}, stale={sorted(registered['Page']-(actual_xaml-{ 'App.xaml'}))}")
if registered["ApplicationDefinition"] != {"App.xaml"}:
    fail("App.xaml must be the only ApplicationDefinition")

xaml_count = 0
for xaml_path in ROOT.rglob("*.xaml"):
    if set(xaml_path.parts) & {"bin", "obj", "packages", "artifacts", ".git"}:
        continue
    try:
        doc = ET.parse(xaml_path).getroot()
    except Exception as exc:
        fail(f"invalid XAML {xaml_path.relative_to(ROOT)}: {exc}")
    xaml_count += 1
    class_name = doc.attrib.get("{" + XAML_NS + "}Class")
    if class_name and xaml_path.name != "App.xaml":
        code_path = Path(str(xaml_path) + ".cs")
        if not code_path.exists():
            fail(f"missing code-behind: {code_path.relative_to(ROOT)}")
        code = code_path.read_text(encoding="utf-8-sig", errors="replace")
        for element in doc.iter():
            for attr, handler in element.attrib.items():
                if attr in EVENT_ATTRS and re.search(r"\b" + re.escape(handler) + r"\s*\(", code) is None:
                    fail(f"missing handler {handler} in {code_path.relative_to(ROOT)}")

# Lightweight C# delimiter/lexical sanity check. This catches truncation and unbalanced
# blocks, but is intentionally not presented as a C# 7.3 compiler.
def check_csharp_delimiters(path: Path) -> None:
    source = path.read_text(encoding="utf-8-sig", errors="replace")
    stack = []
    pairs = {")": "(", "]": "[", "}": "{"}
    state = "code"
    i = 0
    while i < len(source):
        ch = source[i]
        nxt = source[i + 1] if i + 1 < len(source) else ""
        if state == "code":
            if ch == "/" and nxt == "/": state = "line"; i += 2; continue
            if ch == "/" and nxt == "*": state = "block"; i += 2; continue
            if ch == "@" and nxt == '"': state = "verbatim"; i += 2; continue
            if ch == "$" and nxt == "@" and i + 2 < len(source) and source[i + 2] == '"': state = "verbatim"; i += 3; continue
            if ch == "@" and nxt == "$" and i + 2 < len(source) and source[i + 2] == '"': state = "verbatim"; i += 3; continue
            if ch == "$" and nxt == '"': state = "string"; i += 2; continue
            if ch == '"': state = "string"; i += 1; continue
            if ch == "'": state = "char"; i += 1; continue
            if ch in "([{": stack.append((ch, i))
            elif ch in ")]}":
                if not stack or stack[-1][0] != pairs[ch]:
                    fail(f"unbalanced delimiter in {path.relative_to(ROOT)} at offset {i}")
                stack.pop()
            i += 1
        elif state == "line":
            if ch == "\n": state = "code"
            i += 1
        elif state == "block":
            if ch == "*" and nxt == "/": state = "code"; i += 2
            else: i += 1
        elif state == "string":
            if ch == "\\": i += 2
            elif ch == '"': state = "code"; i += 1
            else: i += 1
        elif state == "verbatim":
            if ch == '"' and nxt == '"': i += 2
            elif ch == '"': state = "code"; i += 1
            else: i += 1
        elif state == "char":
            if ch == "\\": i += 2
            elif ch == "'": state = "code"; i += 1
            else: i += 1
    if state in {"string", "verbatim", "char", "block"} or stack:
        fail(f"unterminated lexical construct or block in {path.relative_to(ROOT)}")

for source_file in ROOT.rglob("*.cs"):
    if not set(source_file.parts) & {"bin", "obj", "packages", "artifacts", ".git"}:
        check_csharp_delimiters(source_file)

# Check that the copied Firebase config is byte-for-byte equivalent on the key fields.
try:
    firebase = json.loads((ROOT / "Configuration/firebase.json").read_text(encoding="utf-8-sig"))
    android = json.loads((ROOT / "Configuration/source-google-services.json").read_text(encoding="utf-8-sig"))
    project_info = android["project_info"]
    android_api = android["client"][0]["api_key"][0]["current_key"]
except Exception as exc:
    fail(f"invalid Firebase config/reference JSON: {exc}")
if firebase.get("projectId") != project_info.get("project_id"):
    fail("Firebase Project ID does not match google-services.json")
if firebase.get("databaseUrl", "").rstrip("/") != project_info.get("firebase_url", "").rstrip("/"):
    fail("Firebase databaseUrl does not match google-services.json")
if firebase.get("apiKey") != android_api:
    fail("Firebase apiKey does not match google-services.json")

paths = (ROOT / "Infrastructure/FirebasePaths.cs").read_text(encoding="utf-8-sig")
for token in [
    "rashidi_cloud_", "rashidi_user_directory", "invitation_codes", "rashidi_deleted_rooms_guard",
    "deleted_items", "kicked_devices", "accounts", "products", "warehouses", "invoices",
    "transactions", "stockMovements", "stockAdjustments", "dailyJournalEntries",
    "dailyRepaymentSchedules", "dailyClosings", "serviceOrders", "printingCopyRecordsV31",
    "quotations", "users", "devices", "auditLogs",
]:
    if token not in paths:
        fail(f"Firebase path missing: {token}")

app_cs = (ROOT / "App.xaml.cs").read_text(encoding="utf-8-sig")
tls = app_cs.find("SecurityProtocol =")
startup = app_cs.find("base.OnStartup")
if tls < 0 or startup < 0 or tls > startup or "Tls12" not in app_cs or "Tls11" not in app_cs or "SecurityProtocolType.Tls" not in app_cs:
    fail("TLS must be enabled before base.OnStartup")

session_cs = (ROOT / "Services/SessionService.cs").read_text(encoding="utf-8-sig")
for token in ["invitationCodeUsed", "used_by_uid", "is_used", "GetWithEtagAsync", "PutIfMatchAsync", "ReleaseInvitationClaimAsync"]:
    if token not in session_cs:
        fail(f"owner invitation invariant missing: {token}")

workflow = (ROOT / ".github/workflows/build-windows.yml").read_text(encoding="utf-8-sig")
for token in ["main", "master", "workflow_dispatch", "contents: write", "continue-on-error: true", "retention-days: 1", "gh release create", "gh release upload", "Rashidi-Accountant-Setup-x86.exe", "Rashidi-Accountant-Portable-x86.zip"]:
    if token not in workflow:
        fail(f"workflow requirement missing: {token}")

print(f"PASS: {len(actual_cs)} C# files, {xaml_count} XAML files, explicit csproj coverage, event handlers, C# delimiter sanity, Firebase config/paths and workflow structure.")
print("NOTE: structural verification only; not a C# compiler, MSBuild, Inno Setup, Firebase Rules, UI, accounting-equivalence or device-memory test.")
