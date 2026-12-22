#!/usr/bin/env python3
"""Regression guards for Windows-only phone reset disclosures and statistics date sync."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

def check(condition, message):
    if not condition:
        raise SystemExit("FAIL: " + message)
    print("PASS: " + message)

main = read("Views/MainWindow.xaml.cs")
stats = read("Views/Pages/StatisticsView.xaml.cs")
phone = read("Services/PhoneProgrammingService.cs")
phone_window = read("Views/PhoneProgrammingWindow.xaml.cs")
phone_xaml = read("Views/PhoneProgrammingWindow.xaml")
guide = read("Docs/PHONE_PROGRAMMING_GUIDE_AR.md")
qa = read("Docs/PHONE_PROGRAMMING_QA_AR.md")

stats_handler = main.split("var stats = page as StatisticsView;", 1)[1].split("var accountsView =", 1)[0]
check("SetWorkspaceDateRange(from, to);" in stats_handler and "LoadStatisticsAsync()" in stats_handler,
      "statistics page date changes update the shared workspace date range and reload statistics")
filter_handler = main.split("private void Filter_DateChanged", 1)[1].split("private static bool ContainsIgnoreCase", 1)[0]
check("activeStatistics.SetDateRange(" in filter_handler and "LoadStatisticsAsync()" in filter_handler,
      "shared date controls refresh the active statistics page without recursive date events")
check("_settingDates = true;" in stats and "_settingDates = false;" in stats and "if (_settingDates || !_accessAllowed) return;" in stats,
      "statistics date synchronization suppresses programmatic SelectionChanged recursion")

check("dismiss-keyguard" not in phone,
      "ADB workflow no longer claims to dismiss the keyguard with an unchecked command")
check("لا تُرسل أوامر لتجاوز شاشة القفل" in phone or "لم تُرسل أوامر لتجاوز شاشة القفل" in phone,
      "phone lock report explicitly states that no lock-screen bypass is attempted")

targets = {
    "phone service": phone,
    "phone window code": phone_window,
    "phone window XAML": phone_xaml,
    "phone guide": guide,
    "phone QA": qa,
}
for name, content in targets.items():
    check("حماية FRP" in content or "FRP" in content,
          name + " discloses factory-reset protection")
    check("حساب Google السابق" in content,
          name + " warns that Android may require the previously linked Google account")

for name, content in targets.items():
    bad = ("تزيل الرمز وحساب Google", "تزيل الحساب والرمز", "تزيل كل البيانات وتزيل الرمز وحساب Google",
           "تمسح كل البيانات وتزيل الرمز وحساب Google", "حساب Google نهائياً")
    check(not any(token in content for token in bad),
          name + " contains no unsupported claim that factory reset removes FRP/Google account")

check("FactoryResetFastbootAsync" in phone and 'erase " + target' in phone and "إعادة ضبط المصنع" in phone_window,
      "Fastboot factory reset remains serial-bound and erases user data; only its safety disclosure changed")
check(not (ROOT / "Configuration/source-google-services.json").exists(),
      "Windows source excludes the unused Android google-services configuration")
print("RESULT: WINDOWS FRP AND STATISTICS DATE-SYNC REGRESSION CHECKS PASSED.")
print("LIMITATION: static source checks; Windows compilation and live-device behavior are validated separately by CI/manual testing.")
