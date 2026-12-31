#!/usr/bin/env python3
"""Source-level regression checks for Firebase runtime config and the obsolete date modal."""
from pathlib import Path
import json, sys
ROOT = Path(__file__).resolve().parents[1]
passed, failed = 0, []
def check(name, condition):
    global passed
    if condition:
        passed += 1
        print("PASS:", name)
    else:
        failed.append(name)
        print("FAIL:", name)

firebase = json.loads((ROOT / "Configuration/firebase.json").read_text(encoding="utf-8-sig"))
google = json.loads((ROOT / "Configuration/source-google-services.json").read_text(encoding="utf-8-sig"))
config_cs = (ROOT / "Infrastructure/FirebaseConfig.cs").read_text(encoding="utf-8-sig")
csproj = (ROOT / "Rashidi.Accountant.Windows.csproj").read_text(encoding="utf-8-sig")
workflow = (ROOT / ".github/workflows/build-windows.yml").read_text(encoding="utf-8-sig")
app = (ROOT / "App.xaml.cs").read_text(encoding="utf-8-sig")
auth = (ROOT / "Views/AuthWindow.xaml.cs").read_text(encoding="utf-8-sig")
project = google.get("project_info", {}).get("project_id")
database = google.get("project_info", {}).get("firebase_url", "").rstrip("/")
key = google.get("client", [{}])[0].get("api_key", [{}])[0].get("current_key")

check("Android and Windows Firebase project IDs match", project == firebase.get("projectId"))
check("Android and Windows Realtime Database URLs match", database == firebase.get("databaseUrl", "").rstrip("/"))
check("Supplied Google Services file contains a client API key", bool(key and key.startswith("AIza")))
check("FirebaseConfig resolves bundled source-google-services", "source-google-services.json" in config_cs and "ReadApiKeyFromGoogleServices" in config_cs)
check("FirebaseConfig keeps environment override support", "RASHIDI_FIREBASE_API_KEY" in config_cs)
check("FirebaseConfig keeps per-machine override support", "firebase.local.json" in config_cs)
check("FirebaseConfig fails closed on different Firebase project", "مشروع Firebase مختلف" in config_cs)
check("FirebaseConfig checks database URL mismatch", "لا يطابق firebase.json" in config_cs)
check("Google Services config is copied beside executable", "Configuration\\source-google-services.json" in csproj and "CopyToOutputDirectory>PreserveNewest" in csproj)
check("CI verifies Firebase files are present after build", "Validate bundled Firebase client configuration" in workflow)
check("CI verifies Firebase project ID parity", "Firebase projectId mismatch" in workflow)
check("CI verifies Firebase Realtime Database parity", "Firebase database URL mismatch" in workflow)
check("startup no longer invokes date warning modal", "WarnIfDeviceDateIsWrong();" not in app)
check("date warning method removed", "private static void WarnIfDeviceDateIsWrong" not in app)
check("authentication still initializes Firebase clients", "FirebaseConfig.Load()" in auth and "new FirebaseAuthClient(_config)" in auth and "new FirebaseRestClient(_config)" in auth)
check("Firebase configuration error identifies the required bundled files", "Configuration/firebase.json" in auth and "Configuration/source-google-services.json" in auth)
check("obsolete local-only Firebase warning text is no longer shown", "اضبط متغير البيئة RASHIDI_FIREBASE_API_KEY أو أنشئ الملف Configuration/firebase.local.json" not in auth)

print("Summary: %d/%d passed" % (passed, passed + len(failed)))
if failed:
    sys.exit(1)
