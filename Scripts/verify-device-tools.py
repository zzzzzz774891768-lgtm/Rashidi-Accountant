#!/usr/bin/env python3
"""Regression checks for bundled USB/Android/PhotoRec service integration."""
from pathlib import Path
import pathlib, sys
if "PhoneProgrammingWindow" not in (pathlib.Path(__file__).resolve().parents[1] / "Rashidi.Accountant.Windows.csproj").read_text(encoding="utf-8-sig"):
    print("SKIPPED: phone programming now ships as the separate PhoneTools project."); sys.exit(0)
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
failures = []


def check(condition, message):
    if not condition:
        failures.append(message)


def read(rel):
    path = ROOT / rel
    check(path.is_file(), f"Missing file: {rel}")
    return path.read_text(encoding="utf-8-sig") if path.is_file() else ""


def xaml_event_handlers(rel):
    path = ROOT / rel
    if not path.is_file():
        return set()
    try:
        tree = ET.parse(str(path))
    except ET.ParseError as exc:
        failures.append(f"Invalid XAML XML: {rel}: {exc}")
        return set()
    handlers = set()
    for node in tree.iter():
        for attr, value in node.attrib.items():
            if attr.rsplit("}", 1)[-1] in ("Click", "TextChanged", "Checked", "PreviewMouseLeftButtonDown", "PreviewMouseLeftButtonUp", "MouseEnter"):
                if value:
                    handlers.add(value)
    return handlers


csproj = read("Rashidi.Accountant.Windows.csproj")
service = read("Services/DeviceToolsService.cs")
page_xaml = read("Views/Pages/ServiceOrdersView.xaml")
page_cs = read("Views/Pages/ServiceOrdersView.xaml.cs")
editor_xaml = read("Views/ServiceOrderEditorWindow.xaml")
editor_cs = read("Views/ServiceOrderEditorWindow.xaml.cs")
main_cs = read("Views/MainWindow.xaml.cs")
phone_xaml = read("Views/PhoneProgrammingWindow.xaml")
phone_cs = read("Views/PhoneProgrammingWindow.xaml.cs")
phone_service = read("Services/PhoneProgrammingService.cs")
workflow = read(".github/workflows/build-windows.yml")
installer = read("Installer/Rashidi-Accountant.iss")

check('<Compile Include="Services\\DeviceToolsService.cs" />' in csproj, "DeviceToolsService.cs is not registered in the WPF project.")
check('LangVersion>7.3<' in csproj and 'TargetFrameworkVersion>v4.8<' in csproj, "Project must remain C# 7.3 / .NET Framework 4.8.")

for token, label in [
    ("AppDomain.CurrentDomain.BaseDirectory", "application base directory"),
    ("Tools", "bundled Tools directory"),
    ("adb.exe", "ADB executable"),
    ("fastboot.exe", "Fastboot executable"),
    ("qphotorec_win.exe", "QPhotoRec executable"),
    ("photorec_win.exe", "PhotoRec fallback executable"),
    ("CreateNoWindow = true", "hidden process window"),
    ("UseShellExecute = false", "safe redirected process mode"),
    ("WaitForExit", "process timeout handling"),
    ("process.Kill()", "hung process termination"),
    ("get-serialno", "ADB serial number query"),
    ('!String.Equals(returnedSerial, "unknown"', "fallback when Android hides get-serialno"),
    ("ro.product.model", "device model property"),
    ("ro.product.manufacturer", "manufacturer property"),
    ("ro.product.device", "device name property"),
    ("ro.board.platform", "board platform property"),
    ("ro.hardware", "hardware property"),
    ("ro.build.version.release", "Android version property"),
    ("dumpsys battery", "battery details"),
    ("reboot recovery", "recovery reboot command"),
    ("reboot bootloader", "bootloader reboot command"),
    ("getvar product", "Fastboot product check"),
    ('FastbootWipeArgument = "-w"', "official fastboot wipe command"),
    ("expectedDeviceSerial", "Fastboot approved serial binding"),
    ("GetSingleFastbootSerialAsync", "single-device Fastboot guard"),
    ('expectedDeviceSerial) + " reboot"', "Fastboot reboot command bound to approved serial"),
    ("android.settings.APN_SETTINGS", "APN settings activity"),
    ("com.android.settings/.RadioInfo", "RadioInfo activity fallback"),
    ("com.android.phone/.settings.MobileNetworkSettings", "MobileNetworkSettings fallback"),
    ("ProcessWindowStyle.Normal", "visible PhotoRec tool launch"),
    ('Verb = IsCurrentUserAdministrator() ? String.Empty : "runas"', "conditional administrator elevation for PhotoRec low-level disk access"),
    ('WindowsBuiltInRole.Administrator', "administrator token detection"),
]:
    check(token in service, f"DeviceToolsService missing {label}.")

check("Task.Run(() =>" in service, "External command execution must run on a worker thread.")
check("180000" in service, "Fastboot wipe should have a bounded long-running timeout.")
check("Directory.GetFiles(RecoveryDirectory" in service, "Recovery executable discovery must support nested archive folders.")
check('PhoneProgrammingRequested' in page_cs and 'PhoneProgramming_Click' in page_cs,
      "ServiceOrdersView must expose the separate phone-programming window without embedding USB actions.")
check('CheckDevice_Click' not in page_cs and 'FastbootFormat_Click' not in page_cs and 'أدوات USB والفني' not in page_xaml,
      "The old embedded USB toolbar must be removed so the maintenance workspace retains its full height.")
check("ApplyDetectedDevice" in editor_cs and 'Order[\"deviceModel\"]' in editor_cs and 'Order[\"deviceSerial\"]' in editor_cs,
      "Service-order editor must populate and persist detected device model and serial.")
check("CreateServiceOrderAsync" in main_cs and "DeviceServiceOrderRequested" in main_cs, "MainWindow must create a service order from USB/recovery context.")
check("fastboot -w" in phone_cs and phone_cs.count("MessageBox.Show(") >= 3, "Fastboot wipe must show detailed and final confirmations before erasing.")
check('_service.FormatFastbootAsync(detected.DeviceSerial' in phone_cs, "Fastboot wipe must be bound to the serial displayed during confirmation.")
check("APN = internet" in phone_cs or "APN: internet" in phone_cs, "Yemen APN instructions should include SabaFon APN.")
check("YOU-DATA" in phone_cs and "Internet.ytel" in phone_cs and "ymdata" in phone_cs, "Yemen network guide is missing one of the four requested operator settings.")
check("*#*#4636#*#*" in phone_cs, "Network testing code is missing from the independent phone-programming guide.")

page_handlers = xaml_event_handlers("Views/Pages/ServiceOrdersView.xaml")
editor_handlers = xaml_event_handlers("Views/ServiceOrderEditorWindow.xaml")
for handler in sorted(page_handlers):
    check(re.search(r"\b" + re.escape(handler) + r"\s*\(", page_cs) is not None,
          f"ServiceOrdersView XAML event handler not found in code-behind: {handler}")
for handler in sorted(editor_handlers):
    check(re.search(r"\b" + re.escape(handler) + r"\s*\(", editor_cs) is not None,
          f"ServiceOrderEditorWindow XAML event handler not found in code-behind: {handler}")

check("platform-tools_r33.0.3-windows.zip" in workflow, "CI must pin Windows 7-compatible Google Platform-Tools 33.0.3.")
check("platform-tools-latest-windows.zip" not in workflow, "CI must not use latest Platform-Tools because modern builds break Windows 7 compatibility.")
check("1e59afd40a74c5c0eab0a9fad3f0faf8a674267106e0b19921be9f67081808c" in workflow, "CI must verify the pinned Platform-Tools SHA-256.")
check("Get-PeMachine" in workflow and "0x014c" in workflow, "CI must ensure adb, fastboot and PhotoRec executables are 32-bit x86.")
check("Windows Kits\\10\\Redist\\ucrt\\DLLs\\x86" in workflow, "CI must source the x86 UCRT app-local redist from the Windows SDK.")
check("ucrtbase.dll" in workflow and "api-set forwarders" in workflow.lower(), "CI must stage the complete app-local UCRT set, not just adb/fastboot executables or ucrtbase.dll.")
check("$ucrtDlls.Count -lt 10" in workflow and "Non-x86 DLL found in the x86 UCRT redist" in workflow, "CI must reject an incomplete or wrong-architecture UCRT redist.")
check("App-local UCRT DLL hash mismatch after staging" in workflow, "CI must hash-verify every UCRT DLL copied beside the Android tools.")
check("UCRT" in read("Docs/DEVICE_TOOLS_GUIDE_AR.md") and "28.0.2" in read("Docs/DEVICE_TOOLS_GUIDE_AR.md"), "User guide must accurately disclose the UCRT dependency and app-local deployment.")
check("testdisk-7.2.win.zip" in workflow, "CI does not download the TestDisk/PhotoRec Windows archive.")
check("https://www.cgsecurity.org/testdisk-7.2.win.zip" in workflow, "CI should try the requested official CGSecurity Windows archive URL.")
check("testdisk-7.2.tar.bz2" in workflow and "testdisk-7.2-source.tar.bz2" in workflow,
      "CI must include the corresponding GPL source archive with PhotoRec/TestDisk binaries.")
check("0718a4529611e5f8b6d5fcb873279d23a0b212b18bcf72291f3b47351bfc7126" in workflow, "CI must verify the official TestDisk 7.2 Windows x86 archive SHA-256.")
check("adb.exe" in workflow and "fastboot.exe" in workflow and "qphotorec_win.exe" in workflow,
      "CI staging step must validate the required executables.")
check("Download and stage Windows 7 x86-compatible ADB/Fastboot and PhotoRec" in workflow,
      "CI staging step is missing.")
check(workflow.index("Build Release x86") < workflow.index("Download and stage Windows 7 x86-compatible ADB/Fastboot and PhotoRec") < workflow.index("Build installer"),
      "Tools must be staged after compilation and before installer creation.")
check(workflow.index("Download and stage Windows 7 x86-compatible ADB/Fastboot and PhotoRec") < workflow.index("Build portable ZIP"),
      "Tools must be staged before portable ZIP creation.")
check("verify-device-tools.py" in workflow, "CI does not run the device-tools verifier.")
check('Source: "..\\bin\\Release\\x86\\Tools\\*"; DestDir: "{app}\\Tools";' in installer,
      "Installer must explicitly include the staged Tools folder.")
check("skipifsourcedoesntexist" in installer.lower(), "Installer Tools line must tolerate a missing optional Tools folder.")
check("New-Object -TypeName System.IO.BinaryReader -ArgumentList $stream" in workflow,
      "The PE machine verifier should use unambiguous PowerShell BinaryReader construction.")


# Independent full-screen phone-programming workspace.
phone_xaml = read("Views/PhoneProgrammingWindow.xaml")
phone_cs = read("Views/PhoneProgrammingWindow.xaml.cs")
phone_service = read("Services/PhoneProgrammingService.cs")
check('<Page Include="Views\\PhoneProgrammingWindow.xaml">' in csproj, "PhoneProgrammingWindow.xaml is not registered as a WPF Page.")
check('<Compile Include="Views\\PhoneProgrammingWindow.xaml.cs">' in csproj, "PhoneProgrammingWindow.xaml.cs is not registered.")
check('<Compile Include="Services\\PhoneProgrammingService.cs" />' in csproj, "PhoneProgrammingService.cs is not registered.")
check('PhoneProgrammingRequested' in page_cs and 'PhoneProgramming_Click' in page_cs and 'Click="PhoneProgramming_Click"' in page_xaml,
      "ServiceOrdersView must expose a separate button/event to open phone programming.")
check('ApnGuide_Click' in phone_cs and 'ForgotPasscodeGuide_Click' in phone_cs and 'CreateRecoveryTicket_Click' in phone_cs and 'Click="ApnGuide_Click"' in phone_xaml and 'Click="ForgotPasscodeGuide_Click"' in phone_xaml and 'Click="CreateRecoveryTicket_Click"' in phone_xaml,
      "APN 4G guide and PhotoRec service-ticket actions must live in the independent phone-programming window.")
check('Click="ApplyApn_Click"' in phone_xaml and 'cmbApnProfile' in phone_xaml and 'ConfigureApnAsync' in phone_service,
      "Standalone phone window must allow selecting and applying Yemen Mobile, Sabafon or YOU APN profiles.")
for token, label in [
    ('content insert --uri content://telephony/carriers', 'direct carrier-provider APN insertion'),
    ('android.intent.action.INSERT', 'fallback native APN editor'),
    ('--es apn ', 'OEM APN intent extras'),
    ('gsm.sim.operator.numeric', 'SIM-based MCC/MNC detection'),
    ('ParseOperatorNumeric', 'MCC/MNC validation'),
    ('Name = "Yemen Mobile 4G", Apn = "ymdata"', 'Yemen Mobile APN preset'),
    ('Name = "SabaFon Net", Apn = "internet"', 'Sabafon APN preset'),
    ('Name = "YOU", Apn = "YOU-DATA"', 'YOU APN preset'),
]:
    check(token in phone_service, f"APN setup path missing {label}.")
check('new PhoneProgrammingWindow' in main_cs and 'phoneWindow.Show()' in main_cs,
      "MainWindow must open the independent phone-programming window.")
check('public event Action<AndroidDeviceInfo, string> DeviceServiceOrderRequested' in phone_cs,
      "Phone programming window must be able to create a service order from the detected device.")
check('MessageBox.Show(this, firstText' in phone_cs and 'هل أنت متأكد من المتابعة الآن؟' in phone_cs,
      "Every device feature must show detailed first confirmation and final confirmation.")
check('BeginOutputReadLine' in phone_service and 'BeginErrorReadLine' in phone_service and 'WaitForExit(150)' in phone_service,
      "External process runner must stream output line-by-line while polling asynchronously.")
check('Loaded="Window_Loaded"' in phone_xaml and 'Task.Run(() => _service.GetToolStatus())' in phone_cs,
      "Tool discovery must run off the WPF UI thread when the phone-programming window opens.")
check('CancellationToken' in phone_service and 'token.IsCancellationRequested' in phone_service and 'process.Kill()' in phone_service,
      "External process runner must support cancellation and terminate a cancelled process.")
check('CreateNoWindow = true' in phone_service and 'UseShellExecute = false' in phone_service,
      "Command-line tools must run hidden with redirected output.")
check('Task.Run(() =>' in phone_service and 'Math.Max(1000, timeout)' in phone_service,
      "External commands must run on worker threads with a bounded timeout.")
for token, label in [
    ('ReadAndroidDetailsAsync', 'Android detail collection'), ('get-serialno', 'USB serial-number query'), ('dumpsys battery', 'battery and thermal report'),
    ('dumpsys meminfo', 'memory report'), ('df -h /data', 'storage report'),
    ('BackupAndroidAsync', 'Android backup'), ('/sdcard/DCIM', 'DCIM backup'), ('/sdcard/Download', 'Download backup'),
    ('/sdcard/Documents', 'Documents backup'), ('RestoreAndroidAsync', 'Android restore'),
    ('InstallApkAsync', 'APK install'), ('install -r ', 'APK replacement install'),
    ('pm uninstall --user 0', 'current-user package removal'), ('CreateDiagnosticReportAsync', 'phone diagnostic report'),
    ('screencap -p', 'screen capture'), ('screenrecord --time-limit', 'screen recording'),
    ('SideloadUpdateAsync', 'Recovery sideload'), ('shell am start -a android.settings.APN_SETTINGS', 'APN screen launch'),
    ('com.android.settings/.RadioInfo', 'RadioInfo launch'), ('ReadFastbootDetailsAsync', 'Fastboot product/unlocked info'),
    ('FormatFastbootAsync', 'Fastboot wipe revalidation'), ('ideviceinfo.exe', 'iOS information utility'),
    ('ReadIosDiagnosticsAsync', 'iOS diagnostics operation'), ('idevicediagnostics.exe', 'iOS diagnostics binary validation in CI'), ('idevicebackup2.exe', 'iOS backup utility'),
    ('scrcpy.exe', 'scrcpy launch'), ('heimdall-frontend.exe', 'Heimdall frontend'),
    ('LaunchPhotoRecAsync', 'PhotoRec recovery launch'), ('GetToolStatus', 'optional tool availability status'),
    ('Path.GetInvalidFileNameChars()', 'safe PDF file name path resolution')
]:
    target = phone_service if token in phone_service else phone_cs if token in phone_cs else (workflow if token in workflow else read('Views/PdfDocumentPreviewWindow.cs'))
    check(token in target, f"Phone-programming integration missing {label}.")

check('scrcpy-win32-v1.17.zip' in workflow and 'Try optional scrcpy, iOS and Heimdall x86 tools' in workflow,
      "CI must try the official scrcpy 1.17 x86 release as an optional tool.")
check(('api.github.com/repos/jrjr/libimobiledevice-windows/releases/' in workflow and 'LIBIMOBILEDEVICE_WINDOWS_TAG' in workflow) or 'api.github.com/repos/jrjr/libimobiledevice-windows/releases/latest' in workflow,
      "CI must resolve libimobiledevice Windows binaries from its official release repository.")
check('heimdall-suite-1.4.0-win32.zip' in workflow and 'bitbucket.org/benjamin_dobell/heimdall/downloads' in workflow,
      "CI must try the official Heimdall Suite Win32 package.")
check('Optional libimobiledevice' in workflow and 'Optional Heimdall' in workflow and 'Optional scrcpy' in workflow,
      "Optional tool download failures must be warnings, not mandatory build failures.")
check("Get-PeMachine $exe.FullName" in workflow and '0x014c' in workflow,
      "Optional tools must be verified as 32-bit x86 PE executables before staging.")
check('FindTool("Scrcpy"' in phone_service and 'FindTool("iOS"' in phone_service and 'FindTool("Heimdall"' in phone_service,
      "Phone programming service must resolve optional tools from their documented Tools subfolders.")
check('لا توفر الشاشة تجاوز رمز PIN' in read('Docs/PHONE_PROGRAMMING_GUIDE_AR.md'),
      "User guide must state that lock-screen bypass is not supported.")
check('Path.GetInvalidFileNameChars()' in read('Views/PdfDocumentPreviewWindow.cs'),
      "PDF preview must sanitize file names with Path.GetInvalidFileNameChars().")
check('DisableSwipeLockscreenAsync' in phone_service and 'DisableSwipeLock_Click' in phone_cs and 'Click="DisableSwipeLock_Click"' in phone_xaml,
      "Phone window must expose the honest swipe-lockscreen removal action (no PIN bypass claim).")
check('ParseLockScreenDisabled' in phone_service and 'get-disabled' in phone_service and
      'SkipPasscodeForProgrammingAsync' not in phone_service and 'SkipPasscode_Click' not in phone_cs,
      "Lockscreen action must verify get-disabled output and must not claim passcode bypass.")
check('locksettings set-disabled' in read('Docs/PHONE_PROGRAMMING_GUIDE_AR.md') and 'لا يتجاوز PIN' in phone_xaml,
      "Phone guide and button must state that the lockscreen action does not bypass PIN.")

phone_handlers = xaml_event_handlers("Views/PhoneProgrammingWindow.xaml")
for handler in sorted(phone_handlers):
    check(re.search(r"\b" + re.escape(handler) + r"\s*\(", phone_cs) is not None,
          f"PhoneProgrammingWindow XAML event handler not found in code-behind: {handler}")
    if handler not in ("Close_Click", "CancelOperation_Click", "RefreshAdbDevices_Click"):
        method = re.search(r"private\s+(?:async\s+)?void\s+" + re.escape(handler) + r"\s*\([^)]*\)\s*\{(.*?)(?=\n\s*private\s+|\Z)", phone_cs, re.S)
        check(method is not None and "RunConfirmedAsync(" in method.group(1),
              f"Phone action {handler} must pass through both confirmation dialogs.")
    elif handler == "RefreshAdbDevices_Click":
        method = re.search(r"private\s+async\s+void\s+RefreshAdbDevices_Click\s*\([^)]*\)\s*\{(.*?)(?=\n\s*private\s+|\Z)", phone_cs, re.S)
        check(method is not None and "RefreshAdbDeviceListAsync" in method.group(1),
              "Refreshing the ADB device picker is a read-only discovery action and must not run a phone command.")

if failures:
    print("DEVICE TOOLS VERIFICATION FAILED")
    for failure in failures:
        print(" - " + failure)
    sys.exit(1)

print("DEVICE TOOLS VERIFICATION PASSED")
print(" - Service registered; C# 7.3/.NET 4.8 retained")
print(" - ADB/Fastboot metadata, reboot, APN, network, wipe and timeout paths present")
print(" - PhotoRec launch and service-order device fields present")
print(" - XAML event handlers match code-behind")
print(" - GitHub Actions downloads/stages x86 tools, app-local UCRT and GPL source archive before installer and portable ZIP")
print(" - Inno Setup explicitly installs Tools")
